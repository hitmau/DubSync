from __future__ import annotations

import importlib
import os
import sys
import tempfile
import threading
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from fastapi.testclient import TestClient

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.capture.runtime_capture import LiveScreenFrameSource, RuntimeCaptureJob, RuntimeCaptureManager
from Dupsync.database.store import DubSyncStore
from Dupsync.projects.context import reset_project_context, set_project_context
from Dupsync.projects.service import ProjectService
from Dupsync.projects.storage import ProjectStorage


class RuntimeCaptureResumeTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="dubsync-runtime-resume-")
        self.root = Path(self.temporary.name)
        self.store = DubSyncStore(self.root / "dubsync.sqlite3")
        self.project = ProjectService(self.store, self.root).create_project({
            "name": "Projeto de Retomada", "game_title": "Jogo", "slug": "resume-project",
            "original_language": "en", "capture_language": "en", "dub_language": "pt-BR",
        })
        self.session_id = "c1234567-1234-1234-1234-123456789012"
        self.config = {
            "mode": "game_live", "hwnd": 111, "pid": 222,
            "process_name": "old-game.exe", "window_title": "Old window",
            "asset_root": f"projects/{self.project['slug']}/capture/sessions/{self.session_id}",
            "regions": [{"x": 0.1, "y": 0.7, "width": 0.8, "height": 0.15,
                         "name": "dialogue", "roi_id": "roi-dialogue", "enabled": True}],
            "processing_settings": {"detection": {"analysis_fps": 8}},
            "runtime_capture": {"fps": 8, "capture_fps": 8, "capture_backend": "legacy"},
            "runtime_checkpoint": {"version": 1, "source_time": 123.456,
                                    "frames_seen": 900, "frames_analyzed": 500,
                                    "ocr_calls": 30, "ocr_failures": 1, "events_created": 12},
        }
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id
        session_dir.mkdir(parents=True)
        token = set_project_context(self.project["project_id"])
        try:
            self.store.create_session(self.session_id, "game", "game://222/111", 0, 124,
                                      "en", dict(self.config), state="runtime_interrupted")
        finally:
            reset_project_context(token)

    def tearDown(self):
        self.store.engine.dispose()
        self.temporary.cleanup()

    def test_live_source_continues_from_saved_source_time_and_frame_number(self):
        source = LiveScreenFrameSource(111, [], source_time_offset=123.456, frame_offset=900)
        source._clock_started = 10.0

        self.assertAlmostEqual(source._source_time_at(12.25), 125.706)
        self.assertEqual(source.frames_read, 900)
        self.assertAlmostEqual(source.last_source_time, 123.456)

    def test_initial_loading_callback_keeps_resumed_timecode(self):
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id
        checkpoint = dict(self.config["runtime_checkpoint"])
        job = RuntimeCaptureJob(self.store, self.project["project_id"], self.session_id, 111,
                                self.config["regions"], "en", session_dir,
                                {**self.config["processing_settings"],
                                 "runtime_capture": self.config["runtime_capture"]},
                                resume_checkpoint=checkpoint)
        job.processor = SimpleNamespace(
            last_packet_time=checkpoint["source_time"], frame_count=checkpoint["frames_seen"],
            analysis_count=checkpoint["frames_analyzed"], ocr_calls=checkpoint["ocr_calls"],
            ocr_failures=checkpoint["ocr_failures"], events_created=checkpoint["events_created"], errors=[],
        )

        job._report({"stage": "loading_ocr"})

        self.assertEqual(job.progress["current_source_time"], 123.456)
        self.assertEqual(job.progress["frames_seen"], 900)
        self.assertEqual(job.progress["frames_analyzed"], 500)
        persisted = self.store.session(self.session_id)["config_json"]["runtime_checkpoint"]
        self.assertEqual(persisted["source_time"], 123.456)
        self.assertEqual(persisted["frames_seen"], 900)

    def test_checkpoint_persists_processed_cursor_and_counters_without_schema_changes(self):
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id
        token = set_project_context(self.project["project_id"])
        try:
            durable_event, _ = self.store.add_event(self.session_id, {
                "start_time": 128.0, "original_text": "Fala durável", "processed_text": "Fala durável",
                "normalized_text": "fala duravel", "confidence": 0.9,
                "bbox_json": [1, 2, 30, 12], "text_phash": "durable", "context_phash": "d",
                "frame_id": 910,
                "ocr_observations": [{"source_time": 130.5, "frame_id": 915}],
                "assets": [{"kind": "post_250", "source_time": 131.0, "frame_id": 920}],
            })
            self.store.finish_event(durable_event, 129.0)
        finally:
            reset_project_context(token)
        job = RuntimeCaptureJob(
            self.store, self.project["project_id"], self.session_id, 111, self.config["regions"], "en",
            session_dir, {**self.config["processing_settings"], "runtime_capture": self.config["runtime_capture"]},
        )
        job.processor = SimpleNamespace(
            last_packet_time=124.125, frame_count=905, analysis_count=502,
            ocr_calls=31, ocr_failures=2, events_created=13,
        )

        checkpoint = job._persist_checkpoint()
        persisted = self.store.session(self.session_id)["config_json"]["runtime_checkpoint"]

        self.assertEqual(checkpoint, persisted)
        self.assertEqual(checkpoint["version"], 1)
        self.assertEqual(checkpoint["source_time"], 131.0)
        self.assertEqual(checkpoint["frames_seen"], 920)
        self.assertEqual(checkpoint["frames_analyzed"], 502)
        self.assertEqual(checkpoint["events_created"], 13)
        self.assertGreaterEqual(self.store.session(self.session_id)["requested_duration"], 132.0)

    def test_resume_requires_explicit_current_window_and_truncates_only_open_event(self):
        token = set_project_context(self.project["project_id"])
        try:
            closed_event, _ = self.store.add_event(self.session_id, {
                "start_time": 110.0, "original_text": "Fala concluída", "processed_text": "Fala concluída",
                "normalized_text": "fala concluida", "confidence": 0.9,
                "bbox_json": [1, 2, 30, 12], "text_phash": "closed", "context_phash": "c",
            })
            self.store.finish_event(closed_event, 111.0)
            open_event, _ = self.store.add_event(self.session_id, {
                "start_time": 120.0, "original_text": "Fala preservada", "processed_text": "Fala preservada",
                "normalized_text": "fala preservada", "confidence": 0.9,
                "bbox_json": [1, 2, 30, 12], "text_phash": "open", "context_phash": "o",
                "region_id": "roi-dialogue",
                "frame_id": 905,
                "ocr_observations": [{"source_time": 126.0, "frame_id": 925}],
                "assets": [{"kind": "post_250", "source_time": 130.0, "frame_id": 930}],
            })
        finally:
            reset_project_context(token)

        manager = RuntimeCaptureManager(self.store, self.root, lambda: {}, ProjectStorage(self.root))
        window = {"hwnd": 555, "pid": os.getpid(), "title": "Rebound game window",
                  "left": 0, "top": 0, "width": 800, "height": 600}
        with patch("Dupsync.capture.runtime_capture.client_window", return_value=window), \
                patch("Dupsync.capture.runtime_capture.RuntimeCaptureJob.launch") as launch:
            result = manager.resume_from_checkpoint(self.session_id, self.project["project_id"], 555)

        self.assertEqual(result["state"], "preparing")
        self.assertEqual(result["resumed_from_source_time"], 130.0)
        self.assertEqual(result["window"]["hwnd"], 555)
        self.assertEqual(manager.get(self.session_id).source.hwnd, 555)
        self.assertAlmostEqual(manager.get(self.session_id).source.source_time_offset, 130.0)
        self.assertEqual(manager.get(self.session_id).source.frames_read, 930)
        launch.assert_called_once()

        events = {item["event_id"]: item for item in self.store.events(session_id=self.session_id)}
        self.assertEqual(events[open_event]["end_time"], 130.0)
        self.assertTrue(events[open_event]["truncated"])
        self.assertEqual(events[open_event]["original_text"], "Fala preservada")
        self.assertEqual(events[closed_event]["end_time"], 111.0)
        self.assertFalse(events[closed_event]["truncated"])

        session = self.store.session(self.session_id)
        self.assertEqual(session["state"], "preparing")
        self.assertEqual(session["config_json"]["hwnd"], 555)
        self.assertEqual(session["config_json"]["window_title"], "Rebound game window")
        self.assertIn("runtime_checkpoint", session["config_json"])
        self.assertEqual(session["config_json"]["runtime_checkpoint"]["interrupted_event_ids"], [open_event])

    def test_invalid_or_nonpaused_checkpoint_cannot_resume(self):
        token = set_project_context(self.project["project_id"])
        try:
            self.store.set_session_state(self.session_id, "complete")
        finally:
            reset_project_context(token)
        manager = RuntimeCaptureManager(self.store, self.root, lambda: {}, ProjectStorage(self.root))

        with self.assertRaises(ValueError):
            manager.resume_from_checkpoint(self.session_id, self.project["project_id"], 555)

    def test_resume_rejects_a_session_owned_by_another_project(self):
        manager = RuntimeCaptureManager(self.store, self.root, lambda: {}, ProjectStorage(self.root))

        with self.assertRaises(KeyError):
            manager.resume_from_checkpoint(self.session_id, "different-project", 555)

    def test_restart_status_exposes_resume_contract_without_live_job(self):
        main = importlib.import_module("Dupsync.app.main")
        from types import SimpleNamespace

        with patch.object(main, "store", self.store), \
                patch.object(main, "runtime_capture", SimpleNamespace(get=lambda _session_id: None)):
            response = TestClient(main.app).get(
                f"/api/runtime-capture/{self.session_id}/status",
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(response.status_code, 200)
        result = response.json()
        self.assertTrue(result["recoverable"])
        self.assertTrue(result["needs_window_rebind"])
        self.assertTrue(result["runtime_resume_available"])
        self.assertEqual(result["checkpoint"]["source_time"], 123.456)
        self.assertEqual(result["runtime_checkpoint"]["frames_analyzed"], 500)
        self.assertEqual(result["runtime_window"]["title"], "Old window")
        self.assertIsNone(result["window"])

    def test_session_list_exposes_top_level_checkpoint_fields_only_when_recoverable(self):
        from types import SimpleNamespace
        main = importlib.import_module("Dupsync.app.main")
        token = set_project_context(self.project["project_id"])
        try:
            self.store.create_session("d1234567-1234-1234-1234-123456789012", "game",
                                      "game://1/2", 0, 0, "en", {}, state="stopped")
            self.store.create_session("e1234567-1234-1234-1234-123456789012", "file",
                                      "local.mp4", 0, 10, "en", {}, state="complete")
        finally:
            reset_project_context(token)

        fake_session_manager = SimpleNamespace(status=lambda _session_id: None)
        fake_runtime_manager = SimpleNamespace(get=lambda _session_id: None)
        with patch.object(main, "store", self.store), \
                patch.object(main, "manager", fake_session_manager), \
                patch.object(main, "runtime_capture", fake_runtime_manager):
            response = TestClient(main.app).get(
                "/api/sessions", headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(response.status_code, 200)
        sessions = {item["session_id"]: item for item in response.json()["sessions"]}
        resumable = sessions[self.session_id]
        self.assertTrue(resumable["runtime_resume_available"])
        self.assertTrue(resumable["recoverable"])
        self.assertTrue(resumable["needs_window_rebind"])
        self.assertEqual(resumable["runtime_checkpoint"]["source_time"], 123.456)
        self.assertEqual(resumable["runtime_window"]["title"], "Old window")

        for session_id in ("d1234567-1234-1234-1234-123456789012",
                           "e1234567-1234-1234-1234-123456789012"):
            item = sessions[session_id]
            self.assertFalse(item["runtime_resume_available"])
            self.assertIsNone(item["runtime_checkpoint"])
            self.assertEqual(item["runtime_window"], {})

    def test_failed_pause_checkpoint_is_not_reported_as_recoverable(self):
        main = importlib.import_module("Dupsync.app.main")
        token = set_project_context(self.project["project_id"])
        try:
            self.store.set_session_state(self.session_id, "failed", "checkpoint save failed")
        finally:
            reset_project_context(token)

        with patch.object(main, "store", self.store), \
                patch.object(main, "runtime_capture", SimpleNamespace(get=lambda _session_id: None)):
            response = TestClient(main.app).get(
                f"/api/runtime-capture/{self.session_id}/status",
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(response.status_code, 200)
        result = response.json()
        self.assertEqual(result["state"], "failed")
        self.assertFalse(result["recoverable"])
        self.assertFalse(result["runtime_resume_available"])

    def test_worker_cannot_overwrite_checkpoint_failure_with_complete(self):
        with tempfile.TemporaryDirectory() as temporary:
            states = []

            class FakeStore:
                def set_session_state(self, session_id, state, error=None):
                    states.append((state, error))

                def extend_session_duration(self, *_args):
                    self.fail_if_duration_extended = True

            class FakeSource:
                def __init__(self):
                    self._stop = threading.Event()
                    self._stop.set()  # _finish_pause stopped the source after checkpoint failure.
                    self.last_source_time = 24.5
                    self.frames_read = 20
                    self.frames_dropped = 0
                    self._graphics_capture = None
                    self.paused = True

                def open(self):
                    pass

                def regions(self):
                    return []

                def close(self):
                    pass

            class FakeProcessor:
                errors = []

                def __init__(self, *_args, **_kwargs):
                    self.frame_count = 20
                    self.analysis_count = 12
                    self.ocr_calls = 4
                    self.ocr_failures = 0
                    self.events_created = 2

                def run(self, _source):
                    return {"stage": "complete", "current_source_time": 24.5}

            source = FakeSource()
            store = FakeStore()
            job = RuntimeCaptureJob(store, "project", "session-failed-pause", 1, [], "en",
                                    Path(temporary), {}, on_complete=None)
            job.source = source
            job.error = "Não foi possível salvar o ponto de retomada: OSError."

            with patch("Dupsync.capture.runtime_capture.DialogueProcessor", FakeProcessor), \
                    patch("Dupsync.capture.runtime_capture.OcrEngine", return_value=object()):
                job._run()

        self.assertEqual([state for state, _error in states], ["running", "failed"])
        self.assertEqual(states[-1][1], job.error)
        self.assertEqual(job.progress["stage"], "failed")

    def test_resume_initialization_failure_before_first_frame_keeps_checkpoint_retryable(self):
        checkpoint = dict(self.config["runtime_checkpoint"])
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id

        class FailingSource:
            def __init__(self):
                self._stop = threading.Event()
                self.frames_read = checkpoint["frames_seen"]
                self.last_source_time = checkpoint["source_time"]
                self.frames_dropped = 0
                self._graphics_capture = None
                self.paused = False

            def open(self):
                raise OSError("transient window initialization failure")

            def close(self):
                self._stop.set()

        token = set_project_context(self.project["project_id"])
        try:
            job = RuntimeCaptureJob(
                self.store, self.project["project_id"], self.session_id, 111, self.config["regions"], "en",
                session_dir, {**self.config["processing_settings"],
                              "runtime_capture": self.config["runtime_capture"]},
                resume_checkpoint=checkpoint,
            )
            job.source = FailingSource()
            job._run()
        finally:
            reset_project_context(token)

        persisted = self.store.session(self.session_id)
        self.assertEqual(persisted["state"], "runtime_interrupted")
        self.assertEqual(persisted["config_json"]["runtime_checkpoint"], checkpoint)
        self.assertEqual(job.progress["stage"], "paused")
        self.assertTrue(job._resume_initialization_failed)

        runtime_manager = RuntimeCaptureManager(self.store, self.root, lambda: {}, ProjectStorage(self.root))
        runtime_manager.jobs[self.session_id] = job
        main = importlib.import_module("Dupsync.app.main")
        fake_session_manager = SimpleNamespace(status=lambda _session_id: None)
        with patch.object(main, "store", self.store), \
                patch.object(main, "manager", fake_session_manager), \
                patch.object(main, "runtime_capture", runtime_manager):
            listed = TestClient(main.app).get(
                "/api/sessions", headers={"X-DubSync-Project": self.project["project_id"]},
            )
            status = TestClient(main.app).get(
                f"/api/runtime-capture/{self.session_id}/status",
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        session_item = next(item for item in listed.json()["sessions"]
                            if item["session_id"] == self.session_id)
        self.assertTrue(session_item["runtime_resume_available"])
        self.assertTrue(session_item["needs_window_rebind"])
        self.assertEqual(status.status_code, 200)
        self.assertTrue(status.json()["runtime_resume_available"])
        self.assertIn("tente novamente", status.json()["progress"]["activity_message"])

        window = {"hwnd": 555, "pid": os.getpid(), "title": "Retry window",
                  "left": 0, "top": 0, "width": 800, "height": 600}
        session_manager = SimpleNamespace(lock=threading.RLock(), busy=False, _mark_idle=lambda: None)
        with patch.object(main, "store", self.store), \
                patch.object(main, "manager", session_manager), \
                patch.object(main, "runtime_capture", runtime_manager), \
                patch.object(main, "client_window", return_value=window), \
                patch("Dupsync.capture.runtime_capture.client_window", return_value=window), \
                patch.object(main, "current_project_id", return_value=self.project["project_id"]), \
                patch.object(runtime_manager, "processes", return_value=[window]), \
                patch("Dupsync.capture.runtime_capture.RuntimeCaptureJob.launch") as launch:
            retried = TestClient(main.app).post(
                f"/api/runtime-capture/{self.session_id}/resume", json={"hwnd": 555},
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(retried.status_code, 200, retried.text)
        self.assertEqual(retried.json()["state"], "preparing")
        self.assertIsNot(runtime_manager.get(self.session_id), job)
        launch.assert_called_once()

    def test_resume_failure_after_consuming_a_new_frame_is_not_recoverable(self):
        checkpoint = dict(self.config["runtime_checkpoint"])
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id

        class Source:
            def __init__(self):
                self._stop = threading.Event()
                self.frames_read = checkpoint["frames_seen"]
                self.last_source_time = checkpoint["source_time"]
                self.frames_dropped = 0
                self._graphics_capture = None
                self.paused = False

            def open(self):
                pass

            def regions(self):
                return self.config_regions

            def close(self):
                self._stop.set()

        class FailingProcessor:
            errors = []

            def __init__(self, *_args, **_kwargs):
                pass

            def run(self, source):
                source.frames_read += 1
                source.last_source_time += 0.1
                raise RuntimeError("failure after accepting a new frame")

        source = Source()
        source.config_regions = self.config["regions"]
        token = set_project_context(self.project["project_id"])
        try:
            job = RuntimeCaptureJob(
                self.store, self.project["project_id"], self.session_id, 111, self.config["regions"], "en",
                session_dir, {**self.config["processing_settings"],
                              "runtime_capture": self.config["runtime_capture"]},
                resume_checkpoint=checkpoint,
            )
            job.source = source
            with patch("Dupsync.capture.runtime_capture.DialogueProcessor", FailingProcessor), \
                    patch("Dupsync.capture.runtime_capture.OcrEngine", return_value=object()):
                job._run()
        finally:
            reset_project_context(token)

        persisted = self.store.session(self.session_id)
        self.assertEqual(persisted["state"], "failed")
        self.assertEqual(persisted["config_json"]["runtime_checkpoint"], checkpoint)
        self.assertFalse(job._resume_initialization_failed)

    def test_resume_thread_start_failure_keeps_checkpoint_retryable(self):
        checkpoint = dict(self.config["runtime_checkpoint"])
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id
        token = set_project_context(self.project["project_id"])
        try:
            job = RuntimeCaptureJob(
                self.store, self.project["project_id"], self.session_id, 111, self.config["regions"], "en",
                session_dir, {**self.config["processing_settings"],
                              "runtime_capture": self.config["runtime_capture"]},
                resume_checkpoint=checkpoint,
            )
            with patch("threading.Thread.start", side_effect=RuntimeError("thread unavailable")):
                job.launch()
        finally:
            reset_project_context(token)

        persisted = self.store.session(self.session_id)
        self.assertEqual(persisted["state"], "runtime_interrupted")
        self.assertEqual(persisted["config_json"]["runtime_checkpoint"], checkpoint)
        self.assertTrue(job._resume_initialization_failed)
        self.assertEqual(job.progress["stage"], "paused")

    def test_pause_checkpoint_save_failure_cannot_be_reclassified_by_pre_frame_exception(self):
        checkpoint = dict(self.config["runtime_checkpoint"])
        session_dir = self.root / "projects" / self.project["slug"] / "capture" / "sessions" / self.session_id

        class FailingSource:
            def __init__(self):
                self._stop = threading.Event()
                self.frames_read = checkpoint["frames_seen"]
                self.last_source_time = checkpoint["source_time"]
                self.frames_dropped = 0
                self._graphics_capture = None
                self.paused = True

            def open(self):
                raise OSError("worker ended during the failed checkpoint save")

            def close(self):
                self._stop.set()

        token = set_project_context(self.project["project_id"])
        try:
            job = RuntimeCaptureJob(
                self.store, self.project["project_id"], self.session_id, 111, self.config["regions"], "en",
                session_dir, {**self.config["processing_settings"],
                              "runtime_capture": self.config["runtime_capture"]},
                resume_checkpoint=checkpoint,
            )
            job.source = FailingSource()
            job._pause_checkpoint_failed = True
            job.error = "Não foi possível salvar o ponto de retomada: OSError."
            job._run()
        finally:
            reset_project_context(token)

        persisted = self.store.session(self.session_id)
        self.assertEqual(persisted["state"], "failed")
        self.assertEqual(persisted["error"], job.error)
        self.assertFalse(job._resume_initialization_failed)
        self.assertEqual(job.progress["stage"], "failed")

    def test_session_manager_boot_recovery_preserves_valid_game_checkpoint(self):
        main = importlib.import_module("Dupsync.app.main")

        class RecoveryStore:
            def sessions(self, limit):
                return [
                    {"session_id": "paused-game", "source_type": "game", "state": "paused",
                     "config_json": {"runtime_checkpoint": {"version": 1, "source_time": 22.0}}},
                    {"session_id": "running-game-without-checkpoint", "source_type": "game", "state": "running",
                     "config_json": {}},
                    {"session_id": "failed-game-with-old-checkpoint", "source_type": "game", "state": "failed",
                     "config_json": {"runtime_checkpoint": {"version": 1, "source_time": 21.0}}},
                ]

            def set_session_state(self, session_id, state, error=None):
                changes.append((session_id, state, error))

        changes = []
        with patch.object(main, "store", RecoveryStore()):
            main._preserve_checkpointed_runtime_sessions()

        self.assertEqual(len(changes), 1)
        self.assertEqual(changes[0][0:2], ("paused-game", "runtime_interrupted"))
        self.assertIn("janela do jogo", changes[0][2])


if __name__ == "__main__":
    unittest.main()
