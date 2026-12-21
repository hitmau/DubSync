from __future__ import annotations

import base64
import sqlite3
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import select

from Dupsync.database.models import (AudioTake, CaptureLink, DialogueLine, DialogueOccurrence,
                                     DubbingCharacter, DubbingProject, ReviewRecord, SessionRecord,
                                     VoiceProfile)
from Dupsync.database.store import DubSyncStore
from Dupsync.projects.context import reset_project_context, set_project_context
from Dupsync.projects.service import ProjectError, ProjectService


TINY_PNG = base64.b64encode(bytes.fromhex(
    "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489"
    "0000000b49444154789c636000020000050001a5f645400000000049454e44ae426082"
)).decode("ascii")


class ProjectHubTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="dubsync-projects-")
        self.root = Path(self.temp.name)
        self.store = DubSyncStore(self.root / "dubsync.sqlite3")
        self.service = ProjectService(self.store, self.root)

    def tearDown(self):
        self.store.engine.dispose()
        self.temp.cleanup()

    def create_project(self, **changes):
        body = {
            "name": "Aventura Nova", "game_title": "Aventura", "slug": "aventura-nova",
            "game_version": "1.0", "platform": "PC", "narrative_type": "branching",
            "original_language": "en", "capture_language": "pt-BR", "dub_language": "pt-BR",
        }
        body.update(changes)
        return self.service.create_project(body)

    def test_new_project_keeps_its_assets_and_capture_context_separate(self):
        project = self.create_project(cover_data=f"data:image/png;base64,{TINY_PNG}")
        project_root = self.root / "projects" / "aventura-nova"
        self.assertTrue((project_root / "project.json").is_file())
        self.assertTrue((project_root / "assets" / "cover.png").is_file())
        self.assertEqual(project["summary"]["dialogues"], 0)

        token = set_project_context(project["project_id"])
        try:
            self.store.create_session("12345678-1234-1234-1234-123456789012", "file",
                                      "game.mp4", 0, 30, "pt", {}, "complete")
            sessions = self.store.sessions()
            self.assertEqual([row["project_id"] for row in sessions], [project["project_id"]])
            self.assertEqual(self.store.events(), [])
        finally:
            reset_project_context(token)

        with self.store.Session() as db:
            session = db.scalar(select(SessionRecord).where(
                SessionRecord.session_id == "12345678-1234-1234-1234-123456789012"))
            self.assertEqual(session.project_id, project["project_id"])

    def test_archiving_is_blocked_during_project_capture_and_can_be_restored(self):
        project = self.create_project()
        token = set_project_context(project["project_id"])
        try:
            self.store.create_session("12345678-1234-1234-1234-123456789012", "file",
                                      "game.mp4", 0, 30, "pt", {}, "running")
        finally:
            reset_project_context(token)
        with self.assertRaises(ProjectError):
            self.service.set_status(project["project_id"], "archived")
        self.store.set_session_state("12345678-1234-1234-1234-123456789012", "complete")
        self.service.set_status(project["project_id"], "archived")
        self.assertEqual(self.service.get_project(project["project_id"])["status"], "archived")
        self.service.set_status(project["project_id"], "active")
        self.assertEqual(self.service.get_project(project["project_id"])["status"], "active")

    def test_project_catalog_starts_with_a_legacy_project(self):
        legacy = self.service.get_project("replaced")
        self.assertEqual(legacy["name"], "REPLACED")
        self.assertEqual(legacy["status"], "active")
        with self.assertRaises(Exception):
            self.create_project(slug="replaced")

    def test_project_progress_reports_current_stage_and_counts_discarded_dialogues_as_reviewed(self):
        project = self.create_project()
        token = set_project_context(project["project_id"])
        try:
            session_id = "12345678-1234-1234-1234-123456789012"
            self.store.create_session(session_id, "file", "game.mp4", 0, 120, "en", {}, "complete")
            first = self.store.add_manual_event(session_id, "First line", 1, 2)
            second = self.store.add_manual_event(session_id, "Second line", 3, 4)

            summary = self.service.get_project(project["project_id"])["summary"]
            self.assertEqual(summary["current_stage"], "review")
            self.assertEqual(summary["capture_progress_percent"], 100.0)
            self.assertEqual(summary["review_progress_percent"], 0.0)
            self.assertEqual(summary["progress_percent"], 33.3)

            self.store.bulk_accept([first["event_id"]])
            self.store.bulk_discard([second["event_id"]])
            summary = self.service.get_project(project["project_id"])["summary"]
            self.assertEqual(summary["resolved_dialogues"], 2)
            self.assertEqual(summary["review_progress_percent"], 100.0)
            self.assertEqual(summary["current_stage"], "dubbing")
            self.assertEqual(summary["progress_percent"], 66.7)
        finally:
            reset_project_context(token)

    def test_complete_game_catalog_reports_capture_translation_and_character_progress(self):
        project = self.create_project()
        project_id = project["project_id"]
        token = set_project_context(project_id)
        try:
            session_id = "22345678-1234-1234-1234-123456789012"
            self.store.create_session(session_id, "game", "TEXT/PT", 0, 10, "pt",
                                      {"catalog_only": True, "capture_complete": True}, "complete")
            self.store.add_manual_event(session_id, "Finalmente...", 1, 2)
        finally:
            reset_project_context(token)
        now = datetime.now(timezone.utc)
        with self.store.Session.begin() as db:
            db.add(DubbingCharacter(character_id="CHR_KAIN", project_id=project_id, name="Kain",
                                    display_name="Kain", aliases_json=[], notes="", name_verified=True,
                                    active=True, created_at=now, updated_at=now))
            for index, (character, dub) in enumerate((("CHR_KAIN", "Finalmente..."), (None, ""))):
                db.add(DialogueLine(line_id=f"LIN_{index}", project_id=project_id, character_id=character,
                                    source_language="en", dub_language="pt-BR", source_text="At last...",
                                    dub_text=dub, created_at=now, updated_at=now))

        summary = self.service.get_project(project_id)["summary"]
        self.assertEqual(summary["capture_progress_percent"], 100.0)
        self.assertEqual(summary["translation_progress_percent"], 50.0)
        self.assertEqual(summary["character_progress_percent"], 50.0)
        self.assertEqual(summary["voice_progress_percent"], 0.0)
        self.assertEqual(summary["integration_status"], "none")

    def test_video_sequence_progress_tracks_blocks_dialogues_and_confirmation(self):
        project = self.create_project()
        token = set_project_context(project["project_id"])
        try:
            video = self.store.create_project_video(
                project["project_id"], "file", "C:/videos/part-1.mp4", "file:c:/videos/part-1.mp4",
                "Part 1", duration_seconds=240, block_duration_seconds=120, status="ready")
            session_id = "32345678-1234-1234-1234-123456789012"
            self.store.create_session(
                session_id, "file", video["source_uri"], 0, 120, "en",
                {"path": video["source_uri"], "duration": 120, "video_duration": 240,
                 "block_duration_requested": 120, "block_index": 1}, "complete",
                project_video_id=video["project_video_id"])
            event = self.store.add_manual_event(session_id, "The first line", 2, 4, character="Hero")
            self.store.bulk_accept([event["event_id"]])

            result = self.service.project_video_progress(project["project_id"])
            self.assertEqual(result["summary"]["videos_total"], 1)
            self.assertEqual(result["summary"]["blocks_total"], 2)
            self.assertEqual(result["summary"]["blocks_completed"], 1)
            self.assertEqual(result["summary"]["confirmed_dialogues"], 1)
            self.assertEqual(result["summary"]["capture_percent"], 50.0)
            self.assertEqual(result["videos"][0]["project_video_id"], video["project_video_id"])
            self.assertEqual(result["videos"][0]["status"], "partially_captured")
            self.assertEqual(result["videos"][0]["blocks"][0]["confirmed_dialogues"], 1)
            self.assertEqual(result["videos"][0]["blocks"][0]["characters"], 1)
        finally:
            reset_project_context(token)

    def test_video_progress_explains_failed_youtube_download_and_reports_storage(self):
        project = self.create_project()
        video_path = self.root / "part-2.mp4"
        video_path.write_bytes(b"video-content")
        video = self.store.create_project_video(
            project["project_id"], "file", str(video_path), "file:part-2", "Part 2",
            duration_seconds=120, block_duration_seconds=120, status="ready")
        session_id = "52345678-1234-1234-1234-123456789012"
        token = set_project_context(project["project_id"])
        try:
            self.store.create_session(
                session_id, "youtube", "https://www.youtube.com/watch?v=abc12345678", 0, 120, "pt",
                {"path": str(video_path), "downloaded_path": str(video_path), "block_index": 1},
                "failed", project_video_id=video["project_video_id"])
            self.store.set_session_state(
                session_id, "failed",
                "DownloadError: ERROR: [youtube] abc12345678: Sign in to confirm you’re not a bot.")

            result = self.service.project_video_progress(project["project_id"])
        finally:
            reset_project_context(token)

        block = result["videos"][0]["blocks"][0]
        self.assertEqual(
            block["failure_reason"],
            "O YouTube exigiu autenticação para confirmar que a solicitação não é automatizada; "
            "o download sem autenticação foi recusado.")
        self.assertEqual(result["storage"]["videos_bytes"], len(b"video-content"))
        self.assertGreater(result["storage"]["disk_total_bytes"], 0)
        self.assertEqual(result["storage"]["project_root"], str(self.root / "projects" / "aventura-nova"))

    def test_delete_video_removes_only_its_capture_data_and_keeps_local_source(self):
        project = self.create_project()
        source = self.root / "original.mp4"
        source.write_bytes(b"user video")
        removed = self.store.create_project_video(
            project["project_id"], "file", str(source), "file:original", "Parte antiga")
        kept = self.store.create_project_video(
            project["project_id"], "file", str(source), "file:other", "Outra parte")
        token = set_project_context(project["project_id"])
        try:
            session_id = "62345678-1234-1234-1234-123456789012"
            self.store.create_session(session_id, "file", str(source), 0, 30, "pt", {},
                                      "complete", project_video_id=removed["project_video_id"])
            event = self.store.add_manual_event(session_id, "Legenda a excluir", 1, 2)
            next_session_id = "63345678-1234-1234-1234-123456789012"
            self.store.create_session(next_session_id, "file", str(source), 30, 30, "pt",
                                      {"previous_session_id": session_id}, "complete",
                                      project_video_id=removed["project_video_id"])
            next_event = self.store.add_manual_event(next_session_id, "Outra legenda", 31, 32)
            capture_dir = self.store.session_asset_dir(session_id)
            capture_dir.mkdir(parents=True)
            (capture_dir / "capture.log").write_text("generated", encoding="utf-8")
            result = self.store.delete_project_video_with_data(removed["project_video_id"], project["project_id"])
            self.assertEqual(result["deleted_sessions"], 2)
            self.assertEqual(result["deleted_events"], 2)
            self.assertIsNone(self.store.session(session_id))
            self.assertIsNone(self.store.session(next_session_id))
            self.assertIsNone(self.store.event(event["event_id"]))
            self.assertIsNone(self.store.event(next_event["event_id"]))
            self.assertIsNone(self.store.project_video(removed["project_video_id"], project["project_id"]))
            self.assertIsNotNone(self.store.project_video(kept["project_video_id"], project["project_id"]))
            self.assertTrue(source.is_file())
            self.assertFalse(capture_dir.exists())
        finally:
            reset_project_context(token)

    def test_delete_video_rejects_active_capture_without_changing_data(self):
        project = self.create_project()
        video = self.store.create_project_video(project["project_id"], "game", "game://test",
                                                "game:test", "Captura real 1")
        token = set_project_context(project["project_id"])
        try:
            session_id = "72345678-1234-1234-1234-123456789012"
            self.store.create_session(session_id, "game", "game://test", 0, 30, "pt", {},
                                      "running", project_video_id=video["project_video_id"])
            with self.assertRaises(ValueError):
                self.store.delete_project_video_with_data(video["project_video_id"], project["project_id"])
            self.assertIsNotNone(self.store.session(session_id))
            self.assertIsNotNone(self.store.project_video(video["project_video_id"], project["project_id"]))
        finally:
            reset_project_context(token)

    def test_project_storage_counts_generated_audio_files(self):
        project = self.create_project()
        audio_root = self.root / "dubbing" / "audio"
        audio_root.mkdir(parents=True)
        (audio_root / "master.wav").write_bytes(b"master-audio")
        (audio_root / "preview.mp3").write_bytes(b"preview")
        now = datetime.now(timezone.utc)
        with self.store.Session.begin() as db:
            character = DubbingCharacter(
                character_id="CHAR-storage", project_id=project["project_id"], name="Hero",
                display_name="Hero", aliases_json=[], notes="", name_verified=True, active=True,
                created_at=now, updated_at=now)
            db.add(character)
            db.flush()
            voice = VoiceProfile(
                voice_profile_id="VOICE-storage", character_id=character.character_id,
                language="pt-BR", name="Hero voice", created_at=now, updated_at=now)
            db.add(voice)
            db.flush()
            line = DialogueLine(
                line_id="LINE-storage", project_id=project["project_id"], source_language="en",
                dub_language="pt-BR", source_text="Hello", dub_text="Olá", direction="",
                emotion=None, emotion_intensity=.7, editorial_status="accepted",
                created_at=now, updated_at=now)
            db.add(line)
            db.flush()
            occurrence = DialogueOccurrence(
                occurrence_id="OCC-storage", line_id=line.line_id, scene_id=None, route_id=None,
                local_sequence=1, condition_json={}, target_duration_ms=1000,
                runtime_trigger_id=None, runtime_trigger_type=None, status="ready", created_at=now)
            db.add(occurrence)
            db.flush()
            db.add(AudioTake(
                take_id="TAKE-storage", line_id=line.line_id, occurrence_id=occurrence.occurrence_id,
                voice_profile_id=voice.voice_profile_id, text_used="Olá",
                audio_master_path="dubbing/audio/master.wav",
                audio_preview_path="dubbing/audio/preview.mp3", status="generated", version=1,
                created_at=now))

        result = self.service.project_video_progress(project["project_id"])
        self.assertEqual(result["storage"]["dubbing_bytes"], len(b"master-audio") + len(b"preview"))

    def test_v9_database_migration_adds_video_sequence_without_losing_dialogues(self):
        project = self.create_project()
        session_id = "42345678-1234-1234-1234-123456789012"
        token = set_project_context(project["project_id"])
        try:
            self.store.create_session(
                session_id, "file", "legacy-part.mp4", 0, 60, "en",
                {"path": "legacy-part.mp4", "duration": 60, "video_duration": 120,
                 "block_duration_requested": 60}, "complete")
            event = self.store.add_manual_event(session_id, "Keep this dialogue", 1, 2)
        finally:
            reset_project_context(token)

        database_path = self.root / "dubsync.sqlite3"
        self.store.engine.dispose()
        connection = sqlite3.connect(database_path)
        try:
            connection.execute("PRAGMA foreign_keys=OFF")
            connection.execute("DROP INDEX IF EXISTS ix_capture_sessions_project_video_id")
            connection.execute("""CREATE TABLE capture_sessions_v9 (
                session_id VARCHAR(36) NOT NULL, project_id VARCHAR(64) NOT NULL,
                source_type VARCHAR(24) NOT NULL, source_uri TEXT NOT NULL,
                source_start FLOAT NOT NULL, requested_duration FLOAT NOT NULL,
                language VARCHAR(16) NOT NULL, state VARCHAR(24) NOT NULL,
                config_json JSON NOT NULL, error TEXT, created_at DATETIME NOT NULL,
                completed_at DATETIME, PRIMARY KEY(session_id))""")
            columns = ("session_id,project_id,source_type,source_uri,source_start,requested_duration,"
                       "language,state,config_json,error,created_at,completed_at")
            connection.execute(
                f"INSERT INTO capture_sessions_v9 ({columns}) SELECT {columns} FROM capture_sessions")
            connection.execute("DROP TABLE capture_sessions")
            connection.execute("ALTER TABLE capture_sessions_v9 RENAME TO capture_sessions")
            connection.execute("DROP TABLE project_videos")
            connection.execute("DELETE FROM schema_migrations WHERE version >= 10")
            connection.execute("PRAGMA user_version=9")
            connection.commit()
        finally:
            connection.close()

        self.store = DubSyncStore(database_path)
        self.service = ProjectService(self.store, self.root)
        migrated_session = self.store.session(session_id)
        self.assertIsNotNone(migrated_session["project_video_id"])
        self.assertEqual(len(self.store.events(session_id)), 1)
        self.assertEqual(self.store.events(session_id)[0]["event_id"], event["event_id"])
        videos = self.store.project_videos(project["project_id"])
        self.assertEqual(len(videos), 1)
        self.assertEqual(videos[0]["sequence_number"], 1)

    def test_project_text_replacement_previews_and_updates_all_active_sessions(self):
        project = self.create_project()
        token = set_project_context(project["project_id"])
        try:
            first_session = "12345678-1234-1234-1234-123456789012"
            second_session = "22345678-1234-1234-1234-123456789012"
            self.store.create_session(first_session, "file", "game-a.mp4", 0, 30, "en", {}, "complete")
            self.store.create_session(second_session, "file", "game-b.mp4", 0, 30, "en", {}, "complete")
            first = self.store.add_manual_event(first_session, "The R.E.A.C.H. signal: R.E.A.C.H.", 1, 4)
            second = self.store.add_manual_event(second_session, "Ask R.E.A.C.H. for help.", 5, 7)
            discarded = self.store.add_manual_event(second_session, "Keep R.E.A.C.H. archived.", 8, 10)
            self.store.bulk_discard([discarded["event_id"]])

            now = datetime.now(timezone.utc)
            with self.store.Session.begin() as db:
                line = DialogueLine(
                    line_id="LINE-test-replace", project_id=project["project_id"],
                    source_language="en", dub_language="pt-BR", source_text=first["original_text"],
                    dub_text=first["original_text"], direction="", emotion=None,
                    emotion_intensity=.7, editorial_status="pending", created_at=now, updated_at=now,
                )
                occurrence = DialogueOccurrence(
                    occurrence_id="OCC-test-replace", line_id=line.line_id, scene_id=None,
                    route_id=None, local_sequence=1, condition_json={}, target_duration_ms=3000,
                    runtime_trigger_id=None, runtime_trigger_type=None, status="unmapped", created_at=now,
                )
                link = CaptureLink(
                    capture_link_id="CAP-test-replace", occurrence_id=occurrence.occurrence_id,
                    traversal_id=None, session_id=first_session, event_id=first["event_id"],
                    source_start_time=1, source_end_time=4, confidence=1, is_primary=True, created_at=now,
                )
                db.add_all([line, occurrence, link])

            preview = self.store.preview_project_text_replacement("R.E.A.C.H.", "Reach")
            self.assertEqual((preview["dialogues"], preview["occurrences"], preview["dubbing_lines"]), (2, 3, 1))
            result = self.store.replace_project_dialogue_text("R.E.A.C.H.", "Reach")
            self.assertEqual((result["dialogues"], result["occurrences"], result["dubbing_lines"]), (2, 3, 1))
            updated = self.store.event(first["event_id"])
            self.assertEqual(updated["corrected_text"], "The Reach signal: Reach")
            self.assertEqual(updated["original_text"], first["original_text"])
            self.assertEqual(updated["review_status"], "corrected")
            self.assertIsNone(self.store.event(discarded["event_id"])["corrected_text"])
            with self.store.Session() as db:
                saved_line = db.get(DialogueLine, line.line_id)
                actions = db.scalars(select(ReviewRecord.action).where(
                    ReviewRecord.event_id.in_((first["event_id"], second["event_id"])),
                    ReviewRecord.action == "bulk_replace",
                )).all()
                self.assertEqual(saved_line.dub_text, "The Reach signal: Reach")
                self.assertEqual(saved_line.source_text, first["original_text"])
                self.assertEqual(len(actions), 2)
        finally:
            reset_project_context(token)


if __name__ == "__main__":
    unittest.main()
