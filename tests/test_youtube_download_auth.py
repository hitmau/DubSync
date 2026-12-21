from __future__ import annotations

import sys
import tempfile
import threading
import types
import uuid
import unittest
from pathlib import Path
from unittest.mock import patch

from Dupsync.capture import youtube_download
from Dupsync.capture.session_manager import SessionManager
from Dupsync.database.store import DubSyncStore


class YoutubeDownloadAuthenticationTests(unittest.TestCase):
    def test_browser_auth_status_reports_locked_browser_without_cookie_data(self) -> None:
        from yt_dlp.utils import DownloadError

        with patch("yt_dlp.cookies.extract_cookies_from_browser",
                   side_effect=DownloadError("Could not copy Chrome cookie database")):
            status = youtube_download.browser_auth_status("chrome")

        self.assertEqual(status["status"], "locked")
        self.assertFalse(status["ready"])
        self.assertNotIn("cookie_value", str(status))

    def test_browser_auth_status_requires_youtube_login_cookies(self) -> None:
        unsigned = [types.SimpleNamespace(domain=".youtube.com", name="PREF", value="secret")]
        signed = unsigned + [types.SimpleNamespace(domain=".google.com", name="SAPISID", value="secret")]
        with patch("yt_dlp.cookies.extract_cookies_from_browser", return_value=unsigned):
            self.assertEqual(youtube_download.browser_auth_status("firefox")["status"], "signed_out")
        with patch("yt_dlp.cookies.extract_cookies_from_browser", return_value=signed):
            result = youtube_download.browser_auth_status("firefox")
        self.assertTrue(result["ready"])
        self.assertNotIn("secret", str(result))

    def test_browser_cookie_choice_maps_to_yt_dlp_parameter_without_exporting_cookies(self) -> None:
        self.assertEqual(youtube_download._cookies_from_browser(" Edge "), ("edge", None, None, None))
        self.assertIsNone(youtube_download._cookies_from_browser("none"))
        with self.assertRaises(ValueError):
            youtube_download._cookies_from_browser("unknown")

    def test_download_uses_browser_cookie_source_and_translates_bot_check(self) -> None:
        captured: dict = {}

        class FakeYoutubeDL:
            def __init__(self, options):
                captured.update(options)

            def __enter__(self):
                return self

            def __exit__(self, *_):
                return False

            def extract_info(self, *_args, **_kwargs):
                raise RuntimeError("ERROR: Sign in to confirm you're not a bot")

        fake_module = types.SimpleNamespace(YoutubeDL=FakeYoutubeDL)
        with tempfile.TemporaryDirectory() as temp, \
                patch.dict(sys.modules, {"yt_dlp": fake_module}), \
                patch.object(youtube_download, "ffmpeg_executable", return_value="ffmpeg"):
            with self.assertRaisesRegex(RuntimeError, "Entre na sua conta pelo Edge, Chrome ou Firefox"):
                youtube_download.download_best_video(
                    "https://www.youtube.com/watch?v=abcdEF12345", Path(temp), lambda _: None,
                    threading.Event(), "edge")

        self.assertEqual(captured["cookiesfrombrowser"], ("edge", None, None, None))
        self.assertNotIn("cookies", captured)
        self.assertNotIn("cookiefile", captured)

    def test_locked_browser_database_error_gives_safe_recovery_steps(self) -> None:
        class FakeYoutubeDL:
            def __init__(self, _options):
                pass

            def __enter__(self):
                return self

            def __exit__(self, *_):
                return False

            def extract_info(self, *_args, **_kwargs):
                raise RuntimeError("Could not copy Chrome cookie database. PermissionError: access denied")

        fake_module = types.SimpleNamespace(YoutubeDL=FakeYoutubeDL)
        with tempfile.TemporaryDirectory() as temp, \
                patch.dict(sys.modules, {"yt_dlp": fake_module}), \
                patch.object(youtube_download, "ffmpeg_executable", return_value="ffmpeg"):
            with self.assertRaises(RuntimeError) as caught:
                youtube_download.download_best_video(
                    "https://www.youtube.com/watch?v=abcdEF12345", Path(temp), lambda _: None,
                    threading.Event(), "chrome")

        self.assertIn("Feche completamente o Chrome", str(caught.exception))
        self.assertIn("use o Firefox", str(caught.exception))
        self.assertIn("Não exporte nem envie", str(caught.exception))

    def test_retrying_failed_download_persists_selected_browser_for_resume(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            store = DubSyncStore(Path(temp) / "retry.sqlite3")
            session_id = str(uuid.uuid4())
            url = "https://www.youtube.com/watch?v=abcdEF12345"
            store.create_session(session_id, "youtube", url, 0, 60, "pt", {
                "mode": "youtube_download", "url": url, "video_id": "abcdEF12345",
                "start": 0.0, "duration": 60.0,
            }, "failed")
            manager = SessionManager(store)
            with patch("Dupsync.capture.session_manager.browser_auth_status",
                       return_value={"status": "signed_out"}), \
                    patch.object(manager, "resume", return_value={"session_id": session_id,
                                                                   "state": "downloading"}) as resume:
                response = manager.prepare_youtube(url, 0, 60, "pt", cookies_from_browser="edge")

            self.assertEqual(response["session_id"], session_id)
            self.assertEqual(manager.jobs[session_id].source_config["cookies_from_browser"], "edge")
            self.assertEqual(store.session(session_id)["config_json"]["cookies_from_browser"], "edge")
            resume.assert_called_once_with(session_id)
            store.engine.dispose()

    def test_locked_chrome_is_rejected_before_creating_a_download_session(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            store = DubSyncStore(Path(temp) / "locked.sqlite3")
            manager = SessionManager(store)
            with patch("Dupsync.capture.session_manager.browser_auth_status",
                       return_value={"status": "locked", "message": "Chrome bloqueado"}):
                with self.assertRaisesRegex(ValueError, "Chrome bloqueado"):
                    manager.prepare_youtube("https://www.youtube.com/watch?v=abcdEF12345",
                                            0, 60, "pt", cookies_from_browser="chrome")
            self.assertEqual(store.sessions(limit=10), [])
            store.engine.dispose()


if __name__ == "__main__":
    unittest.main()
