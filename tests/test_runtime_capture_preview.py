from __future__ import annotations

import importlib
import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import cv2
import numpy as np
from fastapi.testclient import TestClient

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.capture.models import FramePacket
from Dupsync.capture.runtime_capture import LiveScreenFrameSource
from Dupsync.database.store import DubSyncStore
from Dupsync.projects.context import reset_project_context, set_project_context
from Dupsync.projects.service import ProjectService


class RuntimeCapturePreviewApiTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="dubsync-runtime-preview-")
        self.root = Path(self.temporary.name)
        self.store = DubSyncStore(self.root / "dubsync.sqlite3")
        service = ProjectService(self.store, self.root)
        self.project = service.create_project({
            "name": "Projeto de Prévia", "game_title": "Jogo", "slug": "preview-project",
            "original_language": "en", "capture_language": "en", "dub_language": "pt-BR",
        })
        self.other_project = service.create_project({
            "name": "Outro Projeto", "game_title": "Outro Jogo", "slug": "other-preview-project",
            "original_language": "en", "capture_language": "en", "dub_language": "pt-BR",
        })
        self.session_id = "c1234567-1234-1234-1234-123456789012"
        self._create_game_session(self.session_id, self.project["project_id"])
        self.app_main = importlib.import_module("Dupsync.app.main")
        self.regions = [{
            "x": 0.25, "y": 0.25, "width": 0.5, "height": 0.5,
            "name": "dialogue", "enabled": True,
        }]
        self.source = LiveScreenFrameSource(1234, self.regions)
        self.job = SimpleNamespace(source=self.source)

    def tearDown(self):
        self.store.engine.dispose()
        self.temporary.cleanup()

    def _create_game_session(self, session_id: str, project_id: str):
        token = set_project_context(project_id)
        try:
            self.store.create_session(session_id, "game", "game://1234/1234", 0, 0, "en", {}, "running")
        finally:
            reset_project_context(token)

    def _client(self, active_job=True):
        job = self.job if active_job else None
        manager = SimpleNamespace(get=lambda _session_id: job)
        client = TestClient(self.app_main.app)
        patchers = (
            patch.object(self.app_main, "store", self.store),
            patch.object(self.app_main, "runtime_capture", manager),
        )
        for patcher in patchers:
            patcher.start()
            self.addCleanup(patcher.stop)
        return client

    def _add_latest_frame(self, image: np.ndarray):
        packet = FramePacket(
            image=image, source_id="game-window-1234", segment_id="live", frame_id=1,
            source_time=1.0, captured_at=datetime.now(timezone.utc), monotonic_ns=1,
            timing_quality="live_capture", timing_error_ms=0,
        )
        with self.source._recent_lock:
            self.source._recent.append(packet)

    def test_preview_returns_png_cropped_to_active_dialogue_roi_only(self):
        frame = np.zeros((40, 60, 3), dtype=np.uint8)
        frame[:, :, 0] = np.arange(60, dtype=np.uint8)[None, :]
        frame[:, :, 1] = np.arange(40, dtype=np.uint8)[:, None]
        self._add_latest_frame(frame)

        response = self._client().get(
            f"/api/runtime-capture/{self.session_id}/preview",
            headers={"X-DubSync-Project": self.project["project_id"]},
        )

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["content-type"], "image/png")
        self.assertEqual(response.headers["cache-control"], "no-store")
        decoded = cv2.imdecode(np.frombuffer(response.content, dtype=np.uint8), cv2.IMREAD_COLOR)
        self.assertEqual(decoded.shape, (20, 30, 3))
        np.testing.assert_array_equal(decoded, frame[10:30, 15:45])

    def test_preview_returns_204_until_a_frame_has_been_captured(self):
        response = self._client().get(
            f"/api/runtime-capture/{self.session_id}/preview",
            headers={"X-DubSync-Project": self.project["project_id"]},
        )

        self.assertEqual(response.status_code, 204)
        self.assertEqual(response.content, b"")

    def test_preview_returns_204_when_only_roi_is_the_entire_game_frame(self):
        self.source.set_regions([{
            "x": 0, "y": 0, "width": 1, "height": 1, "name": "dialogue", "enabled": True,
        }])
        self._add_latest_frame(np.zeros((40, 60, 3), dtype=np.uint8))

        response = self._client().get(
            f"/api/runtime-capture/{self.session_id}/preview",
            headers={"X-DubSync-Project": self.project["project_id"]},
        )

        self.assertEqual(response.status_code, 204)

    def test_preview_returns_404_for_missing_or_other_project_session(self):
        self._create_game_session("d1234567-1234-1234-1234-123456789012",
                                  self.other_project["project_id"])
        client = self._client()
        headers = {"X-DubSync-Project": self.project["project_id"]}

        missing = client.get(
            "/api/runtime-capture/e1234567-1234-1234-1234-123456789012/preview",
            headers=headers,
        )
        foreign = client.get(
            "/api/runtime-capture/d1234567-1234-1234-1234-123456789012/preview",
            headers=headers,
        )

        self.assertEqual(missing.status_code, 404)
        self.assertEqual(foreign.status_code, 404)

    def test_pending_events_remain_available_after_runtime_job_is_gone(self):
        token = set_project_context(self.project["project_id"])
        try:
            event_id, _ = self.store.add_event(self.session_id, {
                "start_time": 1.25, "original_text": "Fala salva", "processed_text": "Fala salva",
                "normalized_text": "fala salva", "confidence": 0.95, "bbox": [1, 2, 30, 12],
                "ocr_observations": [
                    {"source_time": 1.25, "confidence": 0.91},
                    {"source_time": 1.50, "confidence": 0.95},
                ],
                "crop_path": "images/dialogue_crop.png",
                "best_frame_path": "images/dialogue_best.png",
                "assets": [
                    {"kind": "crop", "path": "images/dialogue_crop.png", "image_role": "text_crop"},
                    {"kind": "best", "path": "images/dialogue_best.png"},
                ],
                "text_phash": "1234abcd",
                "context_phash": "dcba4321",
            })
            self.store.finish_event(event_id, 2.75)
        finally:
            reset_project_context(token)

        response = self._client(active_job=False).get(
            f"/api/runtime-capture/{self.session_id}/pending",
            headers={"X-DubSync-Project": self.project["project_id"]},
        )

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json()["events"][0]["processed_text"], "Fala salva")
        event = response.json()["events"][0]
        self.assertEqual(event["ocr_confidence"], 0.95)
        self.assertEqual(event["ocr_observation_count"], 2)
        self.assertEqual(event["text_phash"], "1234abcd")
        self.assertEqual(event["context_phash"], "dcba4321")
        self.assertEqual(event["evidence_image_count"], 2)
        self.assertEqual(event["evidence_roles"], ["best", "best_frame", "crop", "text_crop"])

    def test_match_api_reports_backend_match_latency(self):
        token = set_project_context(self.project["project_id"])
        try:
            event_id, _ = self.store.add_event(self.session_id, {
                "start_time": 3.0, "original_text": "Fala para comparar",
                "processed_text": "Fala para comparar", "normalized_text": "fala para comparar",
                "confidence": 0.88, "bbox": [1, 2, 30, 12],
            })
        finally:
            reset_project_context(token)

        with patch.object(self.app_main, "store", self.store), patch.object(
            self.app_main, "_runtime_job_or_404",
            return_value=(object(), {"project_id": self.project["project_id"]}),
        ), patch.object(self.app_main, "_runtime_approved_take_playback_status",
                        return_value={"available": False, "reason": "no_approved_take"}):
            response = TestClient(self.app_main.app).get(
                f"/api/runtime-capture/{self.session_id}/match/{event_id}",
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(response.status_code, 200)
        self.assertGreaterEqual(response.json()["match_elapsed_ms"], 0)


if __name__ == "__main__":
    unittest.main()
