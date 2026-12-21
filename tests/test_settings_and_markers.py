from __future__ import annotations

import tempfile
import unittest
import os
from pathlib import Path
from unittest.mock import patch

from Dupsync.app import settings as app_settings
from Dupsync.database.store import DubSyncStore


class SettingsTests(unittest.TestCase):
    def test_settings_are_bounded_and_atomically_persisted(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "settings.json"
            with patch.object(app_settings, "SETTINGS_PATH", target):
                saved = app_settings.save_settings({
                    "detection": {"analysis_fps": 99, "stable_observations": 0},
                    "preprocess": {"mode": "unknown", "contrast": 12},
                    "ocr": {"strip_trailing_hud_artifacts": True},
                    "calibration": {"duration_seconds": 60, "sample_count": 20},
                    "review": {"show_split_preview": False, "permanent_discard": True},
                    "appearance": {"font_sizes": {"body": 99, "description": 8}},
                })
                loaded = app_settings.load_settings()
            self.assertEqual(saved["detection"]["analysis_fps"], 15)
            self.assertEqual(saved["detection"]["stable_observations"], 1)
            self.assertEqual(saved["detection"]["change_threshold"], 2.4)
            self.assertEqual(saved["preprocess"]["mode"], "balanced")
            self.assertEqual(saved["preprocess"]["contrast"], 2.5)
            self.assertEqual(saved["preprocess"]["clahe"], True)
            self.assertEqual(loaded["calibration"]["duration_seconds"], 30)
            self.assertEqual(loaded["calibration"]["sample_count"], 10)
            self.assertTrue(loaded["ocr"]["strip_trailing_hud_artifacts"])
            self.assertFalse(saved["review"]["show_split_preview"])
            self.assertFalse(loaded["review"]["show_split_preview"])
            self.assertTrue(saved["review"]["permanent_discard"])
            self.assertTrue(loaded["review"]["permanent_discard"])
            self.assertEqual(saved["appearance"]["font_sizes"]["body"], 48)
            self.assertEqual(saved["appearance"]["font_sizes"]["description"], 8)

    def test_font_roles_have_defaults_and_legacy_global_scale_is_ignored(self) -> None:
        clean = app_settings.sanitize_settings({"appearance": {"font_scale": 1.5}})
        self.assertEqual(clean["appearance"]["font_sizes"], app_settings.FONT_SIZE_DEFAULTS)
        self.assertNotIn("font_scale", clean["appearance"])

    def test_font_role_sizes_are_bounded_independently(self) -> None:
        clean = app_settings.sanitize_settings({"appearance": {
            "font_sizes": {"title": 60, "button": 4, "body": "not-a-number"},
        }})
        self.assertEqual(clean["appearance"]["font_sizes"]["title"], 48)
        self.assertEqual(clean["appearance"]["font_sizes"]["button"], 7)
        self.assertEqual(clean["appearance"]["font_sizes"]["body"], 7)

    def test_font_profiles_are_persisted_and_sanitized(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "settings.json"
            with patch.object(app_settings, "SETTINGS_PATH", target):
                saved = app_settings.save_settings({"appearance": {
                    "font_profile_id": "comfortable",
                    "font_profiles": [
                    {"id": "comfortable", "name": "  Confortável  ",
                     "font_sizes": {"title": 60, "body": 18}},
                    {"id": "comfortable", "name": "ID repetido", "font_sizes": {}},
                    {"id": "compact", "name": "confortável", "font_sizes": {}},
                    {"id": "id inválido", "name": "Inválido", "font_sizes": {}},
                ]}})
                loaded = app_settings.load_settings()
            profiles = loaded["appearance"]["font_profiles"]
            self.assertEqual(len(profiles), 1)
            self.assertEqual(profiles[0]["id"], "comfortable")
            self.assertEqual(profiles[0]["name"], "Confortável")
            self.assertEqual(profiles[0]["font_sizes"]["title"], 48)
            self.assertEqual(profiles[0]["font_sizes"]["body"], 18)
            self.assertEqual(saved["appearance"]["font_profiles"], profiles)
            self.assertEqual(loaded["appearance"]["font_profile_id"], "comfortable")

    def test_shortcut_preferences_are_shared_and_bounded(self) -> None:
        clean = app_settings.sanitize_settings({
            "shortcuts": {
                "bindings": {
                    "togglePlayback": {"code": "Space", "ctrl": False},
                    "unknownAction": {"code": "KeyQ"},
                    "seekForward": {"code": ""},
                },
                "steps": {"main": 9999, "fine": 0, "fast": 4.5},
            }
        })
        self.assertEqual(clean["shortcuts"]["bindings"], {
            "togglePlayback": {"code": "Space", "ctrl": False, "alt": False, "shift": False, "meta": False}
        })
        self.assertEqual(clean["shortcuts"]["steps"], {"main": 3600.0, "fine": 0.01, "fast": 4.5})

    def test_openai_key_is_saved_locally_and_only_masked_hint_is_returned(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / ".env.local"
            with patch.object(app_settings, "ENV_PATH", target), patch.dict(os.environ, {"OPENAI_API_KEY": ""}):
                app_settings.save_openai_api_key("sk-test-not-a-real-secret")
                self.assertEqual(app_settings.openai_api_key(), "sk-test-not-a-real-secret")
                public = app_settings.public_settings()
                self.assertTrue(public["openai"]["configured"])
                self.assertEqual(public["openai"]["key_hint"], "sk-test-...cret")
                self.assertNotIn("sk-test-not-a-real-secret", repr(public))
                app_settings.save_openai_api_key(None)
                self.assertIsNone(app_settings.openai_api_key())

    def test_openai_test_result_is_saved_and_returned_with_public_settings(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary)
            with patch.object(app_settings, "OPENAI_TEST_PATH", target / "openai_test_result.json"), \
                    patch.object(app_settings, "ENV_PATH", target / ".env.local"), \
                    patch.dict(os.environ, {"OPENAI_API_KEY": ""}):
                expected = app_settings.save_openai_test_result(
                    ok=False,
                    selected_model="gpt-example",
                    selected_model_available=False,
                    message="Modelo indisponível.",
                    tested_at="2026-10-17T15:04:05Z",
                )
                self.assertEqual(app_settings.load_openai_test_result(), expected)
                self.assertEqual(app_settings.public_settings()["openai"]["last_test"], expected)
                self.assertNotIn("key", repr(expected).lower())

    def test_openai_key_does_not_override_service_environment(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            with patch.object(app_settings, "ENV_PATH", Path(temporary) / ".env.local"), \
                    patch.dict(os.environ, {"OPENAI_API_KEY": "sk-service-environment"}):
                with self.assertRaises(ValueError):
                    app_settings.save_openai_api_key("sk-test-not-a-real-secret")


class TimelineMarkerTests(unittest.TestCase):
    def test_manual_audio_start_marker_is_persisted_and_deletable(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            store = DubSyncStore(Path(temporary) / "markers.sqlite3")
            session_id = "4a1df19e-4117-4fb0-88eb-bf248d2be13e"
            store.create_session(session_id, "file", "local.mp4", 20, 30, "en", {}, "complete")
            marker = store.add_marker(session_id, 24.125, "audio_start", "Início de áudio (futuro)")
            self.assertEqual(store.markers(session_id)[0]["source_time"], 24.125)
            self.assertEqual(store.markers(session_id)[0]["kind"], "audio_start")
            self.assertTrue(store.delete_marker(marker["marker_id"]))
            self.assertEqual(store.markers(session_id), [])
            store.engine.dispose()


class ManualEventTests(unittest.TestCase):
    def test_manual_dialogue_is_saved_as_a_distinct_non_ocr_event(self) -> None:
        with tempfile.TemporaryDirectory() as temporary:
            store = DubSyncStore(Path(temporary) / "manual.sqlite3")
            session_id = "99a73a68-6236-4f29-a115-a0fd4f730a20"
            store.create_session(session_id, "file", "local.mp4", 15, 30, "en", {}, "complete")

            first = store.add_manual_event(session_id, "The gate is open.", 21.25, 23.5, "Mara")
            second = store.add_manual_event(session_id, "The gate is open.", 21.25, 23.5)

            self.assertNotEqual(first["event_id"], second["event_id"])
            self.assertEqual(first["segment_id"], "manual")
            self.assertEqual(first["original_text"], "The gate is open.")
            self.assertEqual(first["normalized_text"], "the gate is open")
            self.assertEqual(first["ocr_observations_json"][0]["source"], "manual")
            self.assertEqual(first["timing_quality"], "manual")
            self.assertEqual(first["character"], "Mara")
            self.assertEqual(first["end_time"], 23.5)
            self.assertEqual(len(store.events(session_id)), 2)
            store.engine.dispose()


if __name__ == "__main__":
    unittest.main()
