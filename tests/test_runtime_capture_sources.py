from __future__ import annotations

import importlib
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from pydantic import ValidationError

from Dupsync.app.main import RuntimeCaptureStart
from Dupsync.capture.runtime_sources import resolve_runtime_capture_source


class RuntimeCaptureSourceTests(unittest.TestCase):
    def test_existing_clients_keep_window_source_as_default(self):
        request = RuntimeCaptureStart(hwnd=1234)

        self.assertEqual(request.source_kind, "window")

    def test_monitor_and_area_request_contracts_are_explicit(self):
        monitor = RuntimeCaptureStart(source_kind="monitor", monitor_index=2)
        area = RuntimeCaptureStart(source_kind="custom_area", monitor_index=2,
                                   area_rect={"x": 15, "y": 20, "width": 320, "height": 180})

        self.assertEqual(monitor.source_kind, "monitor")
        self.assertEqual(monitor.monitor_index, 2)
        self.assertEqual(area.source_kind, "custom_area")
        self.assertEqual(area.area_rect["width"], 320)

    def test_unknown_source_kind_is_rejected_instead_of_falling_back(self):
        for source_kind in ("screen", "desktop", "crop"):
            with self.subTest(source_kind=source_kind):
                with self.assertRaises(ValidationError):
                    RuntimeCaptureStart(hwnd=1234, source_kind=source_kind)

    def test_capabilities_advertise_wgc_display_sources_only_when_available(self):
        main = importlib.import_module("Dupsync.app.main")
        with patch.object(main, "os", SimpleNamespace(name="nt")), \
                patch.object(main, "windows_graphics_capture_available", return_value=True):
            capabilities = main.runtime_capture_capabilities()

        capabilities = capabilities["capture_sources"]
        self.assertTrue(capabilities["monitor"]["available"])
        self.assertIsNone(capabilities["monitor"]["reason"])
        self.assertTrue(capabilities["custom_area"]["available"])
        self.assertIsNone(capabilities["custom_area"]["reason"])

    def test_live_capture_can_start_while_video_manager_is_busy(self):
        main = importlib.import_module("Dupsync.app.main")
        previous_busy = main.manager.busy
        main.manager.busy = True
        try:
            with patch.object(main.os, "name", "nt"), \
                    patch.object(main, "current_project_id", return_value="project-1"), \
                    patch.object(main.runtime_capture, "start", return_value={
                        "session_id": "live-session", "state": "preparing",
                    }) as start:
                result = main.start_runtime_capture(
                    main.RuntimeCaptureStart(source_kind="monitor", monitor_index=1,
                                             native_overlay=True),
                    None,
                )

            self.assertEqual(result["session_id"], "live-session")
            start.assert_called_once()
            self.assertTrue(main.manager.busy, "Starting live capture must not release video analysis.")
        finally:
            main.manager.busy = previous_busy

    def test_live_capture_completion_does_not_release_video_busy_flag(self):
        main = importlib.import_module("Dupsync.app.main")
        previous_busy = main.manager.busy
        main.manager.busy = True
        try:
            main.runtime_capture._finished("live-session")

            self.assertTrue(main.manager.busy)
        finally:
            main.manager.busy = previous_busy

    def test_live_capture_checkpoint_can_resume_while_video_manager_is_busy(self):
        main = importlib.import_module("Dupsync.app.main")
        previous_busy = main.manager.busy
        main.manager.busy = True
        session = {
            "source_type": "game",
            "config_json": {"capture_source": {"kind": "monitor", "monitor_index": 1}},
        }
        try:
            with patch.object(main, "current_project_id", return_value="project-1"), \
                    patch.object(main.store, "session", return_value=session), \
                    patch.object(main.runtime_capture, "get", return_value=None), \
                    patch.object(main.runtime_capture, "resume_from_checkpoint",
                                 return_value={"state": "running"}) as resume:
                result = main.resume_runtime_capture(
                    "live-session",
                    main.RuntimeCaptureResume(source_kind="monitor", monitor_index=1),
                )

            self.assertEqual(result["state"], "running")
            resume.assert_called_once()
            self.assertTrue(main.manager.busy, "Resuming live capture must not release video analysis.")
        finally:
            main.manager.busy = previous_busy

    def test_custom_area_is_relative_to_monitor_and_mapped_to_physical_bounds(self):
        monitor = {"monitor_index": 2, "label": "Monitor 2 · 1920 × 1080",
                   "left": -1920, "top": 100, "width": 1920, "height": 1080}
        with patch("Dupsync.capture.runtime_sources.available_capture_monitors", return_value=[monitor]):
            source = resolve_runtime_capture_source(
                "custom_area", 2, {"x": 100, "y": 75, "width": 800, "height": 500})

        self.assertEqual(source["capture_rect"], {
            "left": -1820, "top": 175, "width": 800, "height": 500,
        })
        self.assertEqual(source["area_rect"]["x"], 100)

    def test_invalid_monitor_and_area_bounds_are_rejected_before_capture(self):
        monitor = {"monitor_index": 1, "label": "Monitor 1 · 640 × 480",
                   "left": 0, "top": 0, "width": 640, "height": 480}
        with patch("Dupsync.capture.runtime_sources.available_capture_monitors", return_value=[monitor]):
            with self.assertRaisesRegex(ValueError, "monitor selecionado"):
                resolve_runtime_capture_source("monitor", 3)
            with self.assertRaisesRegex(ValueError, "dentro do monitor"):
                resolve_runtime_capture_source("custom_area", 1,
                                               {"x": 600, "y": 20, "width": 100, "height": 100})
            with self.assertRaisesRegex(ValueError, "ao menos 80"):
                resolve_runtime_capture_source("custom_area", 1,
                                               {"x": 1, "y": 2, "width": 40, "height": 50})


if __name__ == "__main__":
    unittest.main()
