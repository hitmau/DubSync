"""A live capture is an independently selectable project analysis."""

import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

from Dupsync.database.models import DubbingProject
from Dupsync.database.store import DubSyncStore
from Dupsync.projects.context import reset_project_context, set_project_context
from Dupsync.projects.service import ProjectService


class RealCaptureAnalysisTests(unittest.TestCase):
    def test_new_capture_creates_ordered_project_entry_and_links_session(self):
        with tempfile.TemporaryDirectory() as folder:
            store = DubSyncStore(Path(folder) / "test.sqlite3")
            now = datetime.now(timezone.utc)
            with store.Session.begin() as db:
                db.add(DubbingProject(
                    project_id="test-game", name="Test game", slug="test-game",
                    game_title="Test game", created_at=now, updated_at=now))
            token = set_project_context("test-game")
            try:
                first = store.create_session("session-1", "game", "monitor://1", 0, 0,
                                             "pt", {}, new_real_analysis=True)
                second = store.create_session("session-2", "game", "monitor://1", 0, 0,
                                              "pt", {}, new_real_analysis=True)
                videos = store.project_videos("test-game")
                self.assertEqual([row["title"].split(" - ")[0] for row in videos],
                                 ["Captura real 1", "Captura real 2"])
                self.assertEqual([row["project_video_id"] for row in videos], [first, second])
                self.assertEqual(store.session("session-1")["project_video_id"], first)
                self.assertEqual(store.session("session-2")["project_video_id"], second)
                self.assertNotEqual(videos[0]["source_key"], videos[1]["source_key"])
                self.assertIn("started_at", videos[0]["metadata_json"])
                progress = ProjectService(store, Path(folder)).project_video_progress("test-game")
                self.assertEqual([item["title"] for item in progress["videos"]],
                                 [row["title"] for row in videos])
                self.assertEqual(progress["videos"][0]["blocks"][0]["session_id"], "session-1")
                self.assertEqual(store.event_game_trigger_ids(["unlinked-event"]),
                                 {"unlinked-event": []})
            finally:
                reset_project_context(token)
                store.engine.dispose()

    def test_backfill_preserves_old_captions_and_ignores_empty_sessions(self):
        with tempfile.TemporaryDirectory() as folder:
            store = DubSyncStore(Path(folder) / "test.sqlite3")
            now = datetime.now(timezone.utc)
            with store.Session.begin() as db:
                db.add(DubbingProject(
                    project_id="test-game", name="Test game", slug="test-game",
                    game_title="Test game", created_at=now, updated_at=now))
            token = set_project_context("test-game")
            try:
                store.create_session("old-with-text", "game", "monitor://1", 0, 0, "pt", {})
                store.create_session("old-empty", "game", "monitor://1", 0, 0, "pt", {})
                event = store.add_manual_event("old-with-text", "Legenda antiga", 1, 2)
                self.assertEqual(store.backfill_real_capture_analyses(), 1)
                self.assertEqual(store.backfill_real_capture_analyses(), 0)
                self.assertIsNotNone(store.session("old-with-text")["project_video_id"])
                self.assertIsNone(store.session("old-empty")["project_video_id"])
                self.assertEqual(store.events("old-with-text")[0]["event_id"], event["event_id"])
            finally:
                reset_project_context(token)
                store.engine.dispose()


if __name__ == "__main__":
    unittest.main()
