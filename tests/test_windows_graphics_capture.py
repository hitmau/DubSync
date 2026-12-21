from __future__ import annotations

import os
import sys
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.capture.runtime_capture import (
    LiveScreenFrameSource,
    live_capture_processing_settings,
    live_capture_regions,
)
from Dupsync.capture.windows_graphics_capture import WindowsGraphicsCaptureStream
from Dupsync.capture.windows_gpu_metrics import WindowsGpuUsageSampler


class _FakeFrame:
    def __init__(self, pixels: np.ndarray):
        self.frame_buffer = pixels
        self.conversion_count = 0
        self.crop_rect = None

    @property
    def width(self):
        return int(self.frame_buffer.shape[1])

    @property
    def height(self):
        return int(self.frame_buffer.shape[0])

    def crop(self, x, y, right, bottom):
        self.crop_rect = (x, y, right, bottom)
        self.frame_buffer = self.frame_buffer[y:bottom, x:right, :]
        return self

    def convert_to_bgr(self):
        self.conversion_count += 1
        if self.frame_buffer.ndim == 3 and self.frame_buffer.shape[2] == 4:
            self.frame_buffer = self.frame_buffer[:, :, :3]
        return self


class _PausingFrame(_FakeFrame):
    def __init__(self, pixels: np.ndarray, stream):
        super().__init__(pixels)
        self.stream = stream

    def convert_to_bgr(self):
        self.conversion_count += 1
        self.stream.set_paused(True)
        return self


class _FakeControl:
    def __init__(self):
        self.stopped = False

    def stop(self):
        self.stopped = True


class _FakeCapture:
    def __init__(self, *, pixels: np.ndarray, **_kwargs):
        self.handlers = {}
        self.control = _FakeControl()
        self.pixels = pixels
        self.kwargs = _kwargs

    def event(self, handler):
        self.handlers[handler.__name__] = handler
        return handler

    def start_free_threaded(self):
        self.handlers["on_frame_arrived"](_FakeFrame(self.pixels), self.control)
        return self.control


class _FakeStream:
    def __init__(self, _hwnd, fps, **_kwargs):
        self.fps = fps
        self.image = np.full((7, 11, 3), 91, dtype=np.uint8)
        self.paused = False
        self.stopped = False

    def start(self):
        pass

    def latest_frame(self, copy=True):
        return self.image.copy() if copy else self.image

    def latest_frame_state(self, copy=True):
        return self.latest_frame(copy=copy), 1

    def wait_for_frame(self, _timeout):
        return True

    def wait_for_generation(self, _after_generation, _timeout):
        return True

    def set_paused(self, value):
        self.paused = value

    def stop(self):
        self.stopped = True


class _FakeGenerationStream:
    def __init__(self, generations):
        self.generations = iter(generations)
        self.image = np.full((7, 11, 3), 45, dtype=np.uint8)

    def latest_frame_state(self, copy=False):
        return self.image, next(self.generations)

    def wait_for_generation(self, _after_generation, _timeout):
        return True

    def stop(self):
        pass


class _FakeTimedGenerationStream(_FakeGenerationStream):
    def __init__(self, generations, arrival_monotonic: float, arrival_wall_time: float):
        super().__init__(generations)
        self.arrival_monotonic = arrival_monotonic
        self.arrival_wall_time = arrival_wall_time

    def latest_frame_timed_state(self, copy=False):
        return self.image, next(self.generations), self.arrival_monotonic, self.arrival_wall_time


class _FakeChangingTimedStream:
    def __init__(self, frames):
        self.frames = frames
        self.index = 0
        self.stopped = False

    def latest_frame_timed_state(self, copy=False):
        return self.frames[self.index]

    def wait_for_generation(self, after_generation, timeout):
        for index in range(self.index + 1, len(self.frames)):
            if self.frames[index][1] > after_generation:
                self.index = index
                return True
        return False

    def stop(self):
        self.stopped = True


class WindowsGraphicsCaptureTests(unittest.TestCase):
    def test_gpu_sampler_aggregates_only_target_process_and_caps_result(self):
        samples = [
            ("pid_42_luid_1_engtype_3d", 24.5),
            ("pid_42_luid_1_engtype_copy", 21.0),
            ("pid_420_luid_1_engtype_3d", 90.0),
        ]

        self.assertEqual(WindowsGpuUsageSampler.aggregate_usage(42, samples), 45.5)
        self.assertEqual(WindowsGpuUsageSampler.aggregate_usage(420, samples), 90.0)
        self.assertEqual(WindowsGpuUsageSampler.aggregate_usage(
            42, [("pid_42_luid_1_engtype_3d", 120.0)]), 100.0)
        self.assertEqual(WindowsGpuUsageSampler.aggregate_usage(42, [
            ("pid_42_luid_1_engtype_3d", "not-a-number"),
            ("pid_42_luid_1_engtype_copy", float("nan")),
            ("pid_42_luid_1_engtype_compute", -4),
        ]), 0.0)

    @unittest.skipUnless(sys.platform == "win32", "PDH está disponível apenas no Windows")
    def test_windows_pdh_gpu_counter_can_be_sampled_and_closed(self):
        sampler = WindowsGpuUsageSampler(os.getpid())
        try:
            value = sampler.read()
            self.assertTrue(value is None or 0 <= value <= 100)
        finally:
            sampler.close()

    def test_latest_frame_is_copied_from_native_buffer_and_stops_cleanly(self):
        pixels = np.full((7, 11, 3), 27, dtype=np.uint8)
        capture = _FakeCapture(pixels=pixels)
        stream = WindowsGraphicsCaptureStream(1234, 5, capture_type=lambda **kwargs: capture)

        stream.start(timeout=0.2)
        snapshot = stream.latest_frame()
        _same_frame, generation = stream.latest_frame_state()
        pixels[:] = 0

        self.assertEqual(snapshot.shape, (7, 11, 3))
        self.assertEqual(generation, 1)
        self.assertTrue(np.all(snapshot == 27))
        stream.stop()
        self.assertTrue(capture.control.stopped)

    def test_monitor_capture_uses_native_crop_before_copying_area_frame(self):
        pixels = np.arange(8 * 10 * 4, dtype=np.uint8).reshape(8, 10, 4)
        capture = _FakeCapture(pixels=pixels)
        capture_arguments = {}

        def capture_factory(**kwargs):
            capture_arguments.update(kwargs)
            return capture

        stream = WindowsGraphicsCaptureStream(
            None, 30, capture_type=capture_factory,
            monitor_index=2, crop_rect={"x": 3, "y": 2, "width": 4, "height": 3},
        )

        stream.start(timeout=0.2)
        snapshot = stream.latest_frame()

        self.assertEqual(capture_arguments["monitor_index"], 2)
        self.assertIsNone(capture_arguments["window_hwnd"])
        self.assertEqual(snapshot.shape, (3, 4, 3))
        self.assertTrue(np.array_equal(snapshot, pixels[2:5, 3:7, :3]))
        stream.stop()

    def test_stream_requires_exactly_one_wgc_target(self):
        with self.assertRaisesRegex(ValueError, "exatamente uma janela ou um monitor"):
            WindowsGraphicsCaptureStream(None)
        with self.assertRaisesRegex(ValueError, "exatamente uma janela ou um monitor"):
            WindowsGraphicsCaptureStream(1234, monitor_index=1)

    def test_native_frame_exposes_callback_arrival_timestamps(self):
        capture = _FakeCapture(pixels=np.full((7, 11, 3), 27, dtype=np.uint8))
        stream = WindowsGraphicsCaptureStream(1234, 60, capture_type=lambda **kwargs: capture)
        stream.start(timeout=0.2)
        image, generation, arrival_monotonic, arrival_wall = stream.latest_frame_timed_state()
        self.assertEqual(generation, 1)
        self.assertIsNotNone(image)
        self.assertGreater(arrival_monotonic, 0)
        self.assertGreater(arrival_wall, 0)
        stream.stop()

    def test_native_frame_arriving_during_pause_is_discarded(self):
        capture = _FakeCapture(pixels=np.full((7, 11, 3), 27, dtype=np.uint8))
        stream = WindowsGraphicsCaptureStream(1234, 60, capture_type=lambda **kwargs: capture)
        stream.start(timeout=0.2)
        time.sleep(0.02)

        in_flight = _PausingFrame(capture.pixels, stream)
        capture.handlers["on_frame_arrived"](in_flight, capture.control)

        self.assertEqual(in_flight.conversion_count, 1)
        self.assertEqual(stream.latest_frame_state()[1], 1)
        stream.stop()

    def test_live_source_counts_captured_frames_skipped_between_analysis_samples(self):
        source = LiveScreenFrameSource(
            1234, [], fps=20, capture_backend="windows_graphics_capture", capture_fps=60,
        )
        source._graphics_capture = _FakeGenerationStream([2, 7])
        source._client_area_frame = lambda image, _window=None: image
        window = {"left": 0, "top": 0, "width": 11, "height": 7}

        with patch("Dupsync.capture.runtime_capture.client_window", return_value=window):
            frames = source.iter_frames()
            next(frames)
            next(frames)
            frames.close()

        self.assertEqual(source.frames_dropped, 5)
        self.assertEqual(source.frames_read, 2)

    def test_live_source_uses_native_arrival_time_and_reports_nonzero_error_estimate(self):
        arrival_monotonic = time.monotonic() - 0.5
        arrival_wall = time.time() - 0.5
        source = LiveScreenFrameSource(
            1234, [], fps=20, capture_backend="windows_graphics_capture", capture_fps=60,
        )
        source._clock_started = arrival_monotonic - 5.0
        source._graphics_capture = _FakeTimedGenerationStream([1], arrival_monotonic, arrival_wall)
        source._client_area_frame = lambda image, _window=None: image
        window = {"left": 0, "top": 0, "width": 11, "height": 7}

        with patch("Dupsync.capture.runtime_capture.client_window", return_value=window):
            frames = source.iter_frames()
            packet = next(frames)
            frames.close()

        self.assertAlmostEqual(packet.source_time, 5.0, delta=0.02)
        self.assertAlmostEqual(packet.captured_at.timestamp(), arrival_wall, delta=0.02)
        self.assertEqual(packet.monotonic_ns, round(arrival_monotonic * 1_000_000_000))
        self.assertEqual(packet.timing_quality, "wgc_callback_arrival_estimate")
        self.assertGreaterEqual(packet.timing_error_ms, 1000 / 60)

    def test_resume_discards_native_frame_captured_before_resume(self):
        image = np.full((7, 11, 3), 29, dtype=np.uint8)
        now = time.monotonic()
        stream = _FakeChangingTimedStream([
            (image, 1, now - 2.0, time.time() - 2.0),
            (image, 2, now + 0.1, time.time() + 0.1),
        ])
        source = LiveScreenFrameSource(1234, [], capture_backend="windows_graphics_capture")
        source._clock_started = now - 4.0
        source._resume_after_monotonic = now
        source._graphics_capture = stream
        source._client_area_frame = lambda frame, _window=None: frame
        window = {"left": 0, "top": 0, "width": 11, "height": 7}

        with patch("Dupsync.capture.runtime_capture.client_window", return_value=window):
            frames = source.iter_frames()
            packet = next(frames)
            frames.close()

        self.assertEqual(packet.frame_id, 1)
        self.assertEqual(source._last_capture_generation, 2)
        self.assertEqual(source.frames_dropped, 1)

    def test_pause_acknowledgement_waits_for_inflight_frame_consumer(self):
        image = np.full((7, 11, 3), 29, dtype=np.uint8)
        source = LiveScreenFrameSource(1234, [], fps=60)
        source._clock_started = time.monotonic()
        frame_ready = threading.Event()
        finish_analysis = threading.Event()
        window = {"left": 0, "top": 0, "width": 20, "height": 20}

        class _FakeScreenContext:
            def __enter__(self): return self
            def __exit__(self, *_args): return False

        def consume_frames():
            frames = source.iter_frames()
            next(frames)
            frame_ready.set()
            finish_analysis.wait(timeout=2)
            try:
                next(frames)
            except StopIteration:
                pass

        with patch("Dupsync.capture.runtime_capture.mss.mss", return_value=_FakeScreenContext()), \
             patch("Dupsync.capture.runtime_capture.client_window", return_value=window):
            source.capture_current_frame = lambda _screen=None: image
            worker = threading.Thread(target=consume_frames)
            worker.start()
            self.assertTrue(frame_ready.wait(timeout=2))
            source.pause()
            self.assertFalse(source.wait_until_paused(timeout=0))
            finish_analysis.set()
            self.assertTrue(source.wait_until_paused(timeout=2))
            source.stop()
            worker.join(timeout=2)

        self.assertFalse(worker.is_alive())

    def test_pause_aware_timeline_maps_frames_across_pause_intervals(self):
        source = LiveScreenFrameSource(1234, [])
        source._clock_started = 100.0
        source._pause_intervals = [(103.0, None)]

        self.assertEqual(source._source_time_at(104.0), 3.0)

        source._pause_intervals[-1] = (103.0, 105.0)
        self.assertEqual(source._source_time_at(106.0), 4.0)

    def test_native_stream_reports_observed_copy_rate(self):
        pixels = np.full((7, 11, 3), 27, dtype=np.uint8)
        capture = _FakeCapture(pixels=pixels)
        stream = WindowsGraphicsCaptureStream(1234, 60, capture_type=lambda **kwargs: capture)

        stream.start(timeout=0.2)
        time.sleep(0.05)
        capture.handlers["on_frame_arrived"](_FakeFrame(pixels), capture.control)

        self.assertGreater(stream.observed_fps, 0)
        stream.stop()

    def test_paused_native_stream_skips_frame_copy_and_resumes_on_a_fresh_frame(self):
        pixels = np.full((7, 11, 3), 27, dtype=np.uint8)
        capture = _FakeCapture(pixels=pixels)
        stream = WindowsGraphicsCaptureStream(1234, 60, capture_type=lambda **kwargs: capture)
        stream.start(timeout=0.2)
        self.assertEqual(stream.latest_frame_state()[1], 1)

        stream.set_paused(True)
        paused_frame = _FakeFrame(pixels)
        capture.handlers["on_frame_arrived"](paused_frame, capture.control)
        self.assertEqual(paused_frame.conversion_count, 0)
        self.assertEqual(stream.latest_frame_state()[1], 1)

        stream.set_paused(False)
        resumed_frame = _FakeFrame(pixels)
        capture.handlers["on_frame_arrived"](resumed_frame, capture.control)
        self.assertEqual(resumed_frame.conversion_count, 1)
        self.assertEqual(stream.latest_frame_state()[1], 2)
        stream.stop()

    def test_capture_backend_is_explicit_and_keeps_legacy_default(self):
        legacy = LiveScreenFrameSource(10, [], fps=5)
        native = LiveScreenFrameSource(10, [], fps=5, capture_backend="windows_graphics_capture")

        self.assertEqual(legacy.capture_backend, "legacy")
        self.assertEqual(native.capture_backend, "windows_graphics_capture")
        with self.assertRaisesRegex(ValueError, "Backend de captura inválido"):
            LiveScreenFrameSource(10, [], capture_backend="unknown")

    def test_capture_and_analysis_rates_are_independent_and_backward_compatible(self):
        source = LiveScreenFrameSource(
            10, [], fps=10, capture_backend="windows_graphics_capture", capture_fps=30,
        )

        self.assertEqual(source.sample_fps, 10)
        self.assertEqual(source.capture_fps, 30)
        legacy = LiveScreenFrameSource(10, [], fps=5)
        self.assertEqual(legacy.sample_fps, legacy.capture_fps)

    def test_live_capture_disables_periodic_ocr_without_mutating_global_settings(self):
        settings = {"detection": {"periodic_ocr_seconds": 1.25, "analysis_fps": 8},
                    "ocr": {"min_confidence": 0.4}}

        live_settings = live_capture_processing_settings(settings, analysis_fps=10)

        self.assertEqual(live_settings["detection"]["periodic_ocr_seconds"], 0)
        self.assertEqual(live_settings["detection"]["analysis_fps"], 10)
        self.assertEqual(live_settings["ocr"]["min_confidence"], 0.4)
        self.assertEqual(settings["detection"]["periodic_ocr_seconds"], 1.25)
        self.assertEqual(settings["detection"]["analysis_fps"], 8)

    def test_live_capture_enables_prefix_character_detection_by_default(self):
        region = {"x": .1, "y": .6, "width": .8, "height": .3, "name": "dialogue"}

        enabled = live_capture_regions([region])[0]["character_detection"]
        disabled = live_capture_regions([{
            **region,
            "character_detection": {"enabled": False},
        }])[0]["character_detection"]

        self.assertTrue(enabled["enabled"])
        self.assertTrue(enabled["prefix_before_colon"])
        self.assertEqual(enabled["color_rules"], [])
        self.assertFalse(disabled["enabled"])
        self.assertTrue(disabled["prefix_before_colon"])

    @patch("Dupsync.capture.runtime_capture.os.name", "nt")
    @patch("Dupsync.capture.runtime_capture.client_window", return_value={
        "left": 0, "top": 0, "width": 11, "height": 7,
    })
    @patch("Dupsync.capture.runtime_capture.WindowsGraphicsCaptureStream", _FakeStream)
    @patch.object(LiveScreenFrameSource, "_client_area_frame", lambda self, image, window=None: image)
    def test_live_source_emits_native_frames_through_existing_packet_contract(self, _window):
        source = LiveScreenFrameSource(1234, [], fps=5, capture_backend="windows_graphics_capture")
        source.open()
        packet = next(source.iter_frames())

        self.assertEqual(packet.image.shape, (7, 11, 3))
        self.assertEqual(packet.source_id, "game-window-1234")
        self.assertEqual(packet.timing_quality, "live_capture")
        self.assertEqual(source._graphics_capture.fps, 5)
        source.close()

    @patch("Dupsync.capture.runtime_capture.os.name", "nt")
    @patch("Dupsync.capture.runtime_capture.client_window", return_value={
        "left": 0, "top": 0, "width": 11, "height": 7,
    })
    @patch("Dupsync.capture.runtime_capture.WindowsGraphicsCaptureStream", _FakeStream)
    def test_native_stream_receives_capture_rate_separate_from_analysis_rate(self, _window):
        source = LiveScreenFrameSource(
            1234, [], fps=10, capture_backend="windows_graphics_capture", capture_fps=30,
        )

        source.open()

        self.assertEqual(source._graphics_capture.fps, 30)
        self.assertEqual(source.sample_fps, 10)
        source.close()

    @patch("Dupsync.capture.windows_graphics_capture.importlib.import_module",
           side_effect=ModuleNotFoundError("windows_capture"))
    def test_missing_native_package_reports_setup_instructions(self, _import):
        stream = WindowsGraphicsCaptureStream(1234)

        with self.assertRaisesRegex(RuntimeError, "Execute setup.ps1"):
            stream.start(timeout=0.1)


if __name__ == "__main__":
    unittest.main()
