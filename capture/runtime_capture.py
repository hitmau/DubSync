from __future__ import annotations

import ctypes
import json
import os
import re
import threading
import time
import uuid
from copy import deepcopy
from collections import deque
from ctypes import wintypes
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable

import mss
import numpy as np
import psutil
import cv2

from ..capture.models import FramePacket
from ..capture.session_manager import validate_regions
from ..database.store import DubSyncStore
from ..detector.visual import Region
from ..events.processor import DialogueProcessor
from ..ocr.engine import OcrEngine
from ..projects.context import reset_project_context, set_project_context
from ..projects.storage import ProjectStorage
from .runtime_windows import capture_window_client, client_window, visible_game_windows
from .runtime_sources import available_capture_monitors, resolve_runtime_capture_source
from .windows_graphics_capture import (
    WindowsGraphicsCaptureStream,
    windows_graphics_capture_available,
)
from .windows_gpu_metrics import WindowsGpuUsageSampler


def live_capture_processing_settings(settings: dict, analysis_fps: float | None = None) -> dict:
    """Disable periodic OCR for the live sensor; OCR runs only after ROI changes."""
    result = deepcopy(settings or {})
    detection = result.setdefault("detection", {})
    detection["periodic_ocr_seconds"] = 0
    if analysis_fps is not None:
        detection["analysis_fps"] = max(1, min(20, int(analysis_fps)))
    return result


def live_capture_regions(regions: list[dict] | None) -> list[dict]:
    """Enable speaker extraction from ``Name: line`` on live-capture ROIs by default.

    The video workflow keeps its existing opt-in behavior. Explicit live-capture
    settings are preserved so a user can disable prefix parsing when needed.
    """
    prepared = []
    for item in regions or []:
        region = dict(item)
        detection = dict(region.get("character_detection") or {})
        detection.setdefault("enabled", True)
        detection.setdefault("prefix_before_colon", True)
        detection.setdefault("delimiter", ":")
        detection.setdefault("color_rules", [])
        region["character_detection"] = detection
        prepared.append(region)
    return validate_regions(prepared)


def reconcile_runtime_checkpoint(checkpoint: dict, events: list[dict]) -> dict:
    """Never place a resumed cursor before durable event rows or their frame assets."""
    result = dict(checkpoint or {})
    source_times = [float(result.get("source_time") or 0.0)]
    frame_ids = [int(result.get("frames_seen") or 0)]
    for event in events or []:
        for key in ("start_time", "end_time"):
            value = event.get(key)
            if isinstance(value, (int, float)):
                source_times.append(float(value))
        value = event.get("frame_id")
        if isinstance(value, (int, float)):
            frame_ids.append(int(value))
        for collection_key in ("assets_json", "ocr_observations_json"):
            for item in event.get(collection_key) or []:
                if not isinstance(item, dict):
                    continue
                value = item.get("source_time")
                if isinstance(value, (int, float)):
                    source_times.append(float(value))
                value = item.get("frame_id")
                if isinstance(value, (int, float)):
                    frame_ids.append(int(value))
                for asset in item.get("image_assets") or []:
                    if not isinstance(asset, dict):
                        continue
                    value = asset.get("source_time")
                    if isinstance(value, (int, float)):
                        source_times.append(float(value))
                    value = asset.get("frame_id")
                    if isinstance(value, (int, float)):
                        frame_ids.append(int(value))
    result["source_time"] = max(source_times, default=0.0)
    result["frames_seen"] = max(frame_ids, default=0)
    return result


class LiveScreenFrameSource:
    """Window or WGC monitor source. Pausing freezes the source clock."""

    def __init__(self, hwnd: int | None, regions: list[dict], fps: float = 5.0,
                 capture_backend: str = "legacy", capture_fps: float | None = None,
                 source_time_offset: float = 0.0, frame_offset: int = 0,
                 capture_source: dict | None = None):
        self.capture_source = dict(capture_source or {"kind": "window"})
        self.source_kind = str(self.capture_source.get("kind") or "window")
        self.hwnd = int(hwnd) if hwnd else None
        if self.source_kind == "window" and not self.hwnd:
            raise ValueError("A fonte Janela exige um HWND válido.")
        if self.source_kind != "window" and self.source_kind not in {"monitor", "custom_area"}:
            raise ValueError("Fonte de captura inválida.")
        self.monitor_index = int(self.capture_source["monitor_index"]) if self.source_kind != "window" else None
        self.capture_rect = dict(self.capture_source.get("capture_rect") or {}) if self.source_kind != "window" else None
        self.monitor_bounds = dict(self.capture_source.get("monitor_bounds") or {}) if self.source_kind != "window" else None
        self.frame_crop = dict(self.capture_source.get("area_rect") or {}) if self.source_kind == "custom_area" else None
        self.source_bounds = (dict(self.capture_rect) if self.capture_rect else None)
        self.source_id = (f"game-window-{self.hwnd}" if self.source_kind == "window"
                          else f"screen-{self.source_kind}-{self.monitor_index}")
        self.is_live = True
        self.sample_fps = max(1.0, min(20.0, float(fps)))
        # Keep the original single-rate behavior unless a client explicitly opts in.
        requested_capture_fps = max(1.0, min(60.0, float(capture_fps if capture_fps is not None else fps)))
        if capture_backend not in {"legacy", "windows_graphics_capture"}:
            raise ValueError("Backend de captura inválido.")
        self.capture_backend = capture_backend
        self.capture_fps = requested_capture_fps if capture_backend == "windows_graphics_capture" else self.sample_fps
        self.frames_read = max(0, int(frame_offset))
        self.frames_dropped = 0
        self._last_capture_generation = 0
        self.frames_in_range = 0
        self.source_time_offset = max(0.0, float(source_time_offset))
        self.last_source_time = self.source_time_offset
        self.paused = False
        self._regions = list(regions)
        self._regions_lock = threading.RLock()
        self._stop = threading.Event()
        self._resume = threading.Event()
        self._resume.set()
        self._clock_started = 0.0
        self._pause_started: float | None = None
        self._pause_intervals: list[tuple[float, float | None]] = []
        self._pause_acknowledged = threading.Event()
        self._resume_after_monotonic = 0.0
        self._clock_lock = threading.RLock()
        self._recent: deque[FramePacket] = deque(maxlen=48)
        self._recent_lock = threading.RLock()
        self._analysis_times: deque[float] = deque(maxlen=40)
        self._metrics_lock = threading.Lock()
        self._graphics_capture: WindowsGraphicsCaptureStream | None = None
        self._opened = False

    def open(self) -> None:
        if self._opened:
            return
        if os.name != "nt":
            raise RuntimeError("A Captura Real por janela do jogo está disponível no Windows.")
        if self.source_kind == "window":
            if not client_window(self.hwnd):
                raise RuntimeError("A janela do jogo não está disponível. Traga o jogo para frente e tente novamente.")
        else:
            if self.capture_backend != "windows_graphics_capture":
                raise RuntimeError("Monitor e Área personalizada exigem Windows Graphics Capture; não há fallback de cópia da tela inteira.")
            current_target = resolve_runtime_capture_source(
                self.source_kind, self.monitor_index, self.frame_crop)
            if current_target["capture_rect"] != self.capture_rect:
                raise RuntimeError("O monitor mudou de posição ou tamanho. Selecione novamente a fonte antes de iniciar.")
        self._clock_started = time.monotonic()
        if self.capture_backend == "windows_graphics_capture":
            self._graphics_capture = WindowsGraphicsCaptureStream(
                self.hwnd, self.capture_fps,
                monitor_index=self.monitor_index,
                crop_rect=self.frame_crop,
            )
            self._graphics_capture.start()
        self._opened = True

    def set_regions(self, regions: list[dict]) -> None:
        with self._regions_lock:
            self._regions = list(regions)

    def regions(self) -> list[dict]:
        with self._regions_lock:
            return [dict(item) for item in self._regions]

    def pause(self) -> None:
        with self._clock_lock:
            if self.paused:
                return
            self._pause_started = time.monotonic()
            self._pause_intervals.append((self._pause_started, None))
            self.paused = True
            self._pause_acknowledged.clear()
            self._resume.clear()
        if self._graphics_capture:
            self._graphics_capture.set_paused(True)

    def resume(self) -> None:
        with self._clock_lock:
            if not self.paused:
                return
            resumed_at = time.monotonic()
            if self._pause_started is not None:
                if self._pause_intervals and self._pause_intervals[-1][1] is None:
                    self._pause_intervals[-1] = (self._pause_intervals[-1][0], resumed_at)
            self._resume_after_monotonic = resumed_at
            self._pause_started = None
            self.paused = False
            self._pause_acknowledged.clear()
            self._resume.set()
        if self._graphics_capture:
            self._graphics_capture.set_paused(False)

    def stop(self) -> None:
        self._stop.set()
        self._resume.set()
        if self._graphics_capture:
            self._graphics_capture.stop()

    def wait_until_paused(self, timeout: float | None = None) -> bool:
        """Wait until the frame consumer has finished its in-flight analysis."""
        return self._pause_acknowledged.wait(timeout)

    def _source_time(self) -> float:
        return self._source_time_at(time.monotonic())

    def _source_time_at(self, monotonic_time: float) -> float:
        """Map an arrival timestamp onto the pause-aware runtime timeline."""
        with self._clock_lock:
            elapsed = max(0.0, float(monotonic_time) - self._clock_started)
            paused = 0.0
            for pause_start, pause_end in self._pause_intervals:
                interval_end = min(float(monotonic_time), pause_end if pause_end is not None
                                   else float(monotonic_time))
                paused += max(0.0, interval_end - max(pause_start, self._clock_started))
            return self.source_time_offset + max(0.0, elapsed - paused)

    def capture_current_frame(self, screen=None) -> np.ndarray:
        if self.capture_backend == "windows_graphics_capture":
            if not self._graphics_capture:
                raise RuntimeError("A captura nativa ainda não foi iniciada.")
            image = self._graphics_capture.latest_frame()
            if image is None:
                raise RuntimeError("O Windows ainda não forneceu um frame da janela do jogo.")
            return self._client_area_frame(image)
        if self.source_kind != "window":
            raise RuntimeError("Monitor e Área personalizada exigem Windows Graphics Capture.")
        image = capture_window_client(self.hwnd)
        if image is not None:
            return image
        window = client_window(self.hwnd)
        if not window:
            raise RuntimeError("A janela do jogo foi fechada ou deixou de ser capturável.")
        if screen is None:
            with mss.mss() as desktop:
                shot = desktop.grab({key: int(window[key]) for key in ("left", "top", "width", "height")})
        else:
            shot = screen.grab({key: int(window[key]) for key in ("left", "top", "width", "height")})
        return np.asarray(shot, dtype=np.uint8)[:, :, :3].copy()

    def _record_analysis_frame(self) -> None:
        with self._metrics_lock:
            now = time.monotonic()
            while self._analysis_times and now - self._analysis_times[0] > 2.0:
                self._analysis_times.popleft()
            self._analysis_times.append(now)

    @property
    def observed_analysis_fps(self) -> float:
        with self._metrics_lock:
            if len(self._analysis_times) < 2 or time.monotonic() - self._analysis_times[-1] > 2.0:
                return 0.0
            elapsed = self._analysis_times[-1] - self._analysis_times[0]
            return (len(self._analysis_times) - 1) / elapsed if elapsed > 0 else 0.0

    def iter_frames(self):
        if self.capture_backend == "windows_graphics_capture":
            yield from self._iter_windows_graphics_capture()
            return
        with mss.mss() as screen:
            deadline = time.monotonic()
            while not self._stop.is_set():
                if not self._resume.wait(timeout=0.25):
                    self._pause_acknowledged.set()
                    continue
                self._pause_acknowledged.clear()
                if self._stop.is_set():
                    break
                window = client_window(self.hwnd) if self.source_kind == "window" else self.source_bounds
                if not window:
                    raise RuntimeError("A fonte de captura não está mais disponível.")
                rect = {key: int(window[key]) for key in ("left", "top", "width", "height")}
                if rect["width"] < 16 or rect["height"] < 16:
                    time.sleep(0.1)
                    continue
                image = self.capture_current_frame(screen)
                if self.source_kind == "window" and (image.shape[1] != rect["width"] or image.shape[0] != rect["height"]):
                    image = cv2.resize(image, (rect["width"], rect["height"]))
                now = time.monotonic()
                source_time = self._source_time()
                packet = FramePacket(
                    image=image, source_id=self.source_id, segment_id="live",
                    frame_id=self.frames_read + 1, source_time=source_time,
                    captured_at=datetime.now(timezone.utc), monotonic_ns=time.monotonic_ns(),
                    timing_quality="live_capture", timing_error_ms=0.0,
                )
                self.frames_read += 1
                self.last_source_time = source_time
                with self._recent_lock:
                    self._recent.append(packet)
                self._record_analysis_frame()
                yield packet
                deadline = max(deadline + 1 / self.sample_fps, time.monotonic())
                self._stop.wait(max(0.0, deadline - time.monotonic()))

    def _iter_windows_graphics_capture(self):
        if not self._graphics_capture:
            raise RuntimeError("A captura nativa ainda não foi iniciada.")
        deadline = time.monotonic()
        while not self._stop.is_set():
            if not self._resume.wait(timeout=0.25):
                self._pause_acknowledged.set()
                continue
            self._pause_acknowledged.clear()
            if self._stop.is_set():
                break
            window = client_window(self.hwnd) if self.source_kind == "window" else self.source_bounds
            if not window:
                raise RuntimeError("A fonte de captura não está mais disponível.")
            has_arrival_clock = callable(getattr(self._graphics_capture, "latest_frame_timed_state", None))
            def latest_state():
                if has_arrival_clock:
                    return self._graphics_capture.latest_frame_timed_state(copy=False)
                image_value, generation_value = self._graphics_capture.latest_frame_state(copy=False)
                return image_value, generation_value, time.monotonic(), time.time()

            image, generation, arrival_monotonic, arrival_wall_time = latest_state()
            if image is None:
                if not self._graphics_capture.wait_for_frame(timeout=0.25):
                    continue
                image, generation, arrival_monotonic, arrival_wall_time = latest_state()
            if image is None:
                continue
            if (has_arrival_clock and generation > self._last_capture_generation and
                    self._resume_after_monotonic > 0 and arrival_monotonic <= self._resume_after_monotonic):
                # WGC retains its last image while paused; do not analyze that
                # pre-resume image as if it were a fresh game frame.
                self.frames_dropped += max(1, generation - self._last_capture_generation)
                self._last_capture_generation = max(self._last_capture_generation, generation)
                continue
            if generation <= self._last_capture_generation:
                if not self._graphics_capture.wait_for_generation(self._last_capture_generation, timeout=0.25):
                    continue
                image, generation, arrival_monotonic, arrival_wall_time = latest_state()
                if image is None or generation <= self._last_capture_generation:
                    continue
            self.frames_dropped += max(0, generation - self._last_capture_generation - 1)
            self._last_capture_generation = generation
            if self.source_kind == "window":
                image = self._client_area_frame(image, window)
            elif image.shape[:2] != (int(window["height"]), int(window["width"])):
                raise RuntimeError("O tamanho do frame WGC não corresponde à fonte selecionada.")
            source_time = self._source_time_at(arrival_monotonic)
            arrival_age_ms = max(0.0, (time.monotonic() - arrival_monotonic) * 1000.0)
            # The source API gives callback arrival, not the compositor's original
            # presentation timestamp. Include one capture interval and queue age
            # as a conservative estimate instead of claiming zero timing error.
            timing_error_ms = max(1000.0 / self.capture_fps, arrival_age_ms)
            packet = FramePacket(
                image=image, source_id=self.source_id, segment_id="live",
                frame_id=self.frames_read + 1, source_time=source_time,
                captured_at=datetime.fromtimestamp(arrival_wall_time, timezone.utc),
                monotonic_ns=round(arrival_monotonic * 1_000_000_000),
                timing_quality="wgc_callback_arrival_estimate" if has_arrival_clock else "live_capture",
                timing_error_ms=timing_error_ms,
            )
            self.frames_read += 1
            self.last_source_time = source_time
            with self._recent_lock:
                self._recent.append(packet)
            self._record_analysis_frame()
            yield packet
            deadline = max(deadline + 1 / self.sample_fps, time.monotonic())
            self._stop.wait(max(0.0, deadline - time.monotonic()))

    def _client_area_frame(self, image: np.ndarray, window: dict | None = None) -> np.ndarray:
        """Crop non-client borders only when the WGC frame matches the outer HWND bounds."""
        window = window or client_window(self.hwnd)
        if not window or os.name != "nt":
            return image
        rect = wintypes.RECT()
        try:
            if not ctypes.windll.user32.GetWindowRect(wintypes.HWND(self.hwnd), ctypes.byref(rect)):
                return image
        except (AttributeError, OSError, ctypes.ArgumentError):
            return image
        outer_width = int(rect.right - rect.left)
        outer_height = int(rect.bottom - rect.top)
        if outer_width <= 0 or outer_height <= 0:
            return image
        scale_x = image.shape[1] / outer_width
        scale_y = image.shape[0] / outer_height
        # A client-only frame can also differ in scale from the client pixel size.
        # Only crop when both axes agree that this is the complete outer window.
        if abs(scale_x - scale_y) > max(scale_x, scale_y) * 0.03:
            return image
        client_width = int(window["width"])
        client_height = int(window["height"])
        if image.shape[1] <= client_width or image.shape[0] <= client_height:
            return image
        x0 = round((int(window["left"]) - int(rect.left)) * scale_x)
        y0 = round((int(window["top"]) - int(rect.top)) * scale_y)
        width = round(client_width * scale_x)
        height = round(client_height * scale_y)
        x1, y1 = min(image.shape[1], x0 + width), min(image.shape[0], y0 + height)
        if x0 < 0 or y0 < 0 or x1 <= x0 or y1 <= y0:
            return image
        return image[y0:y1, x0:x1]

    def frame_near(self, source_time: float) -> FramePacket | None:
        with self._recent_lock:
            if not self._recent:
                return None
            return min(self._recent, key=lambda item: abs(item.source_time - float(source_time)))

    def latest_dialogue_roi(self) -> np.ndarray | None:
        """Return a copy of the latest captured frame cropped to an active dialogue ROI.

        The full frame stays internal to the capture pipeline. A full-window ROI is
        deliberately omitted so this preview endpoint can never expose the whole
        game window by accident.
        """
        with self._recent_lock:
            packet = self._recent[-1] if self._recent else None
        if packet is None or packet.image is None or packet.image.size == 0:
            return None

        height, width = packet.image.shape[:2]
        for index, config in enumerate(self.regions()):
            region = Region.from_dict(config, index, 0.0)
            if not region.active_at(packet.source_time):
                continue
            x0, y0, x1, y1 = region.bounds(packet.image, packet.source_time)
            if (x0, y0, x1, y1) == (0, 0, width, height):
                continue
            crop = packet.image[y0:y1, x0:x1]
            if crop.size:
                return crop.copy()
        return None

    def close(self) -> None:
        self.stop()
        with self._recent_lock:
            self._recent.clear()


class RuntimeCaptureJob:
    def __init__(self, store: DubSyncStore, project_id: str, session_id: str,
                 hwnd: int | None, regions: list[dict], language: str,
                 session_dir: Path, settings: dict, on_complete: Callable | None = None,
                 resume_checkpoint: dict | None = None, capture_source: dict | None = None):
        self.store = store
        self.project_id = project_id
        self.session_id = session_id
        self.hwnd = int(hwnd) if hwnd else None
        self.capture_source = dict(capture_source or {"kind": "window"})
        self.language = language
        self.session_dir = session_dir
        self.settings = settings
        self.resume_checkpoint = dict(resume_checkpoint or {})
        self.source = LiveScreenFrameSource(hwnd, regions,
                                            settings.get("runtime_capture", {}).get("fps", 5),
                                            settings.get("runtime_capture", {}).get("capture_backend", "legacy"),
                                            settings.get("runtime_capture", {}).get("capture_fps"),
                                            source_time_offset=float(self.resume_checkpoint.get("source_time") or 0.0),
                                            frame_offset=int(self.resume_checkpoint.get("frames_seen") or 0),
                                            capture_source=self.capture_source)
        self.processor: DialogueProcessor | None = None
        self.worker: threading.Thread | None = None
        self.progress: dict = {
            "stage": "preparing", "current_source_time": self.source.source_time_offset,
            "frames_seen": int(self.resume_checkpoint.get("frames_seen") or 0),
            "frames_analyzed": int(self.resume_checkpoint.get("frames_analyzed") or 0),
            "ocr_calls": int(self.resume_checkpoint.get("ocr_calls") or 0),
            "ocr_failures": int(self.resume_checkpoint.get("ocr_failures") or 0),
            "events_created": int(self.resume_checkpoint.get("events_created") or 0),
            "activity_message": ("Preparando a captura da janela do jogo." if self.source.source_kind == "window"
                                  else f"Preparando a captura de {self.capture_source.get('monitor_label', 'monitor')}..."),
        }
        self.error: str | None = None
        self._resume_initialization_failed = False
        self.on_complete = on_complete
        self._lock = threading.RLock()
        self._persistence_lock = threading.RLock()
        self._diagnostic_lock = threading.Lock()
        self._logged_processor_errors = 0
        self._started_monotonic: float | None = None
        self._roi_revision = 0
        self._pause_persisted = threading.Event()
        self._pause_checkpoint_failed = False
        self._next_duration_update = 0.0
        self._next_checkpoint_time = 0.0
        self._process = psutil.Process(os.getpid())
        self._process.cpu_percent(interval=None)
        self._gpu_sampler = (WindowsGpuUsageSampler(os.getpid())
                             if self.source.capture_backend == "windows_graphics_capture" else None)

    def _log_diagnostic(self, event: str, **details) -> None:
        """Append a small, content-free diagnostic record; failures never affect capture."""
        record = {
            "timestamp": datetime.now(timezone.utc).isoformat(),
            "session_id": self.session_id,
            "event": event,
            **details,
        }
        try:
            self.session_dir.mkdir(parents=True, exist_ok=True)
            with self._diagnostic_lock:
                with (self.session_dir / "runtime-diagnostics.jsonl").open("a", encoding="utf-8") as stream:
                    stream.write(json.dumps(record, ensure_ascii=False, separators=(",", ":")) + "\n")
        except Exception:
            # Diagnostics are best effort: a full disk or unwritable project must
            # never stop the live capture or alter its persisted event data.
            return

    def _log_processor_errors(self, last_ocr_status=None) -> None:
        try:
            processor = self.processor
            if processor is None:
                return
            errors = getattr(processor, "errors", ()) or ()
            reported_type = "UnknownError"
            if isinstance(last_ocr_status, str):
                match = re.fullmatch(r"Falha: ([A-Za-z_][A-Za-z0-9_.]{0,79})", last_ocr_status)
                if match:
                    reported_type = match.group(1)
            while self._logged_processor_errors < len(errors):
                index = self._logged_processor_errors
                self._logged_processor_errors += 1
                self._log_diagnostic("processing_exception", stage="dialogue_processor",
                                     exception_type=reported_type, error_index=index + 1)
        except Exception:
            # The processor's existing in-memory error path remains authoritative.
            return

    def _log_processing_summary(self, state: str) -> None:
        try:
            processor = self.processor
            elapsed = (max(0.0, time.monotonic() - self._started_monotonic)
                       if self._started_monotonic is not None else 0.0)
            details = {
                "state": state,
                "elapsed_seconds": round(elapsed, 3),
                "frames_captured": int(self.source.frames_read),
                "frames_dropped": int(self.source.frames_dropped),
                "capture_fps_observed": round(float(self.source._graphics_capture.observed_fps), 3)
                if self.source._graphics_capture else None,
            }
            if processor is not None:
                detection_count = int(getattr(processor, "detection_ms_count", 0) or 0)
                ocr_count = int(getattr(processor, "ocr_ms_count", 0) or 0)
                detection_total = float(getattr(processor, "detection_ms_total", 0.0) or 0.0)
                ocr_total = float(getattr(processor, "ocr_ms_total", 0.0) or 0.0)
                details.update({
                    "frames_analyzed": int(getattr(processor, "analysis_count", 0) or 0),
                    "ocr_calls": int(getattr(processor, "ocr_calls", 0) or 0),
                    "ocr_failures": int(getattr(processor, "ocr_failures", 0) or 0),
                    "events_created": int(getattr(processor, "events_created", 0) or 0),
                    "detection_samples": detection_count,
                    "detection_ms_total": round(detection_total, 3),
                    "detection_ms_avg": round(detection_total / detection_count, 3) if detection_count else 0.0,
                    "ocr_samples": ocr_count,
                    "ocr_ms_total": round(ocr_total, 3),
                    "ocr_ms_avg": round(ocr_total / ocr_count, 3) if ocr_count else 0.0,
                })
            self._log_diagnostic("processing_summary", **details)
        except Exception:
            # Summary collection is optional and must not interfere with worker teardown.
            return

    def log_roi_update(self, regions: list[dict]) -> None:
        """Log only aggregate ROI metadata, never labels or character rules."""
        try:
            self._roi_revision += 1
            self._log_diagnostic("roi_updated", revision=self._roi_revision,
                                 roi_count=len(regions),
                                 enabled_roi_count=sum(1 for item in regions if item.get("enabled", True)))
        except Exception:
            return

    def launch(self) -> None:
        self.worker = threading.Thread(target=self._run, name=f"DubSyncGame-{self.session_id[:8]}", daemon=True)
        try:
            self.worker.start()
        except Exception as exc:
            if self.worker.is_alive():
                raise
            self.error = f"{type(exc).__name__}: {exc}"
            if self._resume_failed_before_first_frame():
                self._resume_initialization_failed = True
                message = (f"A retomada não iniciou ({type(exc).__name__}). O checkpoint e os dados salvos "
                           "foram preservados; selecione a janela do jogo e tente novamente.")
                with self._lock:
                    self.progress = {**self.progress, "stage": "paused", "activity_message": message}
                self.store.set_session_state(self.session_id, "runtime_interrupted", message)
                self._log_diagnostic("resume_initialization_failed", exception_type=type(exc).__name__,
                                     checkpoint_preserved=True)
            else:
                with self._lock:
                    self.progress = {**self.progress, "stage": "failed", "activity_message": self.error}
                self.store.set_session_state(self.session_id, "failed", self.error)
                self._log_diagnostic("worker_start_failed", exception_type=type(exc).__name__)
            self.source.close()
            if self.on_complete:
                self.on_complete(self.session_id)

    def _report(self, progress: dict) -> None:
        with self._lock:
            previous_source_time = float(self.progress.get("current_source_time") or 0.0)
            self.progress = {**self.progress, **progress}
            reported = float(progress.get("current_source_time") or 0.0)
            current = max(previous_source_time, reported, float(self.source.last_source_time or 0.0))
            self.progress["current_source_time"] = current
        if current >= self._next_duration_update:
            self._next_duration_update = current + 5.0
            with self._persistence_lock:
                self.store.extend_session_duration(self.session_id, max(1.0, current + 1.0))
        if current >= self._next_checkpoint_time:
            self._next_checkpoint_time = current + 2.0
            self._persist_checkpoint(current)
        self._log_processor_errors(progress.get("last_ocr_text"))

    def _persist_checkpoint(self, source_time: float | None = None) -> dict:
        """Persist a safe source cursor after frame processing has completed."""
        processor = self.processor
        cursor = max(0.0, float(source_time if source_time is not None else
                                (processor.last_packet_time if processor else self.source.last_source_time) or 0.0))
        checkpoint = {
            "version": 1,
            "source_time": cursor,
            "frames_seen": int(getattr(processor, "frame_count", self.source.frames_read) or 0),
            "frames_analyzed": int(getattr(processor, "analysis_count", 0) or 0),
            "ocr_calls": int(getattr(processor, "ocr_calls", 0) or 0),
            "ocr_failures": int(getattr(processor, "ocr_failures", 0) or 0),
            "events_created": int(getattr(processor, "events_created", 0) or 0),
            "saved_at": datetime.now(timezone.utc).isoformat(),
        }
        with self._persistence_lock:
            session = self.store.session(self.session_id) or {}
            config = dict(session.get("config_json") or {})
            checkpoint = reconcile_runtime_checkpoint(checkpoint, self.store.events(session_id=self.session_id))
            candidate_ids = None
            if self.processor is not None and getattr(self.processor, "resume_reconciliation_active", False):
                candidate_ids = self.processor.pending_resume_event_ids
            elif self.resume_checkpoint.get("interrupted_event_ids"):
                candidate_ids = list(self.resume_checkpoint.get("interrupted_event_ids") or [])
            previous = config.get("runtime_checkpoint")
            if isinstance(previous, dict) and previous.get("version") == 1:
                checkpoint["source_time"] = max(
                    float(checkpoint.get("source_time") or 0.0),
                    float(previous.get("source_time") or 0.0),
                )
                checkpoint["frames_seen"] = max(
                    int(checkpoint.get("frames_seen") or 0), int(previous.get("frames_seen") or 0))
                checkpoint["frames_analyzed"] = max(
                    int(checkpoint.get("frames_analyzed") or 0),
                    int(previous.get("frames_analyzed") or 0),
                )
                checkpoint["ocr_calls"] = max(
                    int(checkpoint.get("ocr_calls") or 0), int(previous.get("ocr_calls") or 0))
                checkpoint["ocr_failures"] = max(
                    int(checkpoint.get("ocr_failures") or 0), int(previous.get("ocr_failures") or 0))
                checkpoint["events_created"] = max(
                    int(checkpoint.get("events_created") or 0), int(previous.get("events_created") or 0))
            checkpoint = self.store.persist_runtime_checkpoint(self.session_id, checkpoint, candidate_ids)
        return checkpoint

    def _run(self) -> None:
        token = set_project_context(self.project_id)
        self._started_monotonic = time.monotonic()
        try:
            self.session_dir.mkdir(parents=True, exist_ok=True)
            self.source.open()
            self.store.set_session_state(self.session_id, "running")
            regions = [Region.from_dict(item, index, 0.0)
                       for index, item in enumerate(self.source.regions())]
            self.processor = DialogueProcessor(
                self.store, self.session_id, self.session_dir, regions, self.language,
                OcrEngine(self.language, self.settings), self._report, self.settings,
                regions_provider=lambda: self.source.regions(),
                resume_event_ids=list(self.resume_checkpoint.get("interrupted_event_ids") or []),
            )
            if self.resume_checkpoint:
                self.processor.frame_count = int(self.resume_checkpoint.get("frames_seen") or 0)
                self.processor.analysis_count = int(self.resume_checkpoint.get("frames_analyzed") or 0)
                self.processor.ocr_calls = int(self.resume_checkpoint.get("ocr_calls") or 0)
                self.processor.ocr_failures = int(self.resume_checkpoint.get("ocr_failures") or 0)
                self.processor.events_created = int(self.resume_checkpoint.get("events_created") or 0)
                self.processor.last_packet_time = float(self.resume_checkpoint.get("source_time") or 0.0)
            result = self.processor.run(self.source)
            if self.error:
                # A pause checkpoint can fail after requesting source.stop(). The
                # processor then returns normally, but that must never turn the
                # session into a completed capture or imply it can be resumed.
                with self._lock:
                    self.progress = {**self.progress, "stage": "failed",
                                     "current_source_time": self.source.last_source_time,
                                     "activity_message": self.error}
                self.store.set_session_state(self.session_id, "failed", self.error)
                return
            self.store.extend_session_duration(self.session_id, max(1.0, self.source.last_source_time))
            with self._lock:
                self.progress = {**self.progress, **result, "stage": "complete",
                                  "current_source_time": self.source.last_source_time,
                                  "activity_message": "Captura em tempo real encerrada; eventos e imagens salvos."}
            self.store.set_session_state(self.session_id, "complete")
        except Exception as exc:
            exception_error = f"{type(exc).__name__}: {exc}"
            self._log_diagnostic("worker_exception", stage=str(self.progress.get("stage", "starting")),
                                 exception_type=type(exc).__name__)
            if self._pause_checkpoint_failed:
                self.error = self.error or exception_error
                with self._lock:
                    self.progress = {**self.progress, "stage": "failed", "activity_message": self.error}
                self.store.set_session_state(self.session_id, "failed", self.error)
            elif self._resume_failed_before_first_frame():
                self.error = exception_error
                self._resume_initialization_failed = True
                message = (f"A retomada não iniciou ({type(exc).__name__}). O checkpoint e os dados salvos "
                           "foram preservados; selecione a janela do jogo e tente novamente.")
                with self._lock:
                    self.progress = {**self.progress, "stage": "paused", "activity_message": message}
                self.store.set_session_state(self.session_id, "runtime_interrupted", message)
                self._log_diagnostic("resume_initialization_failed", exception_type=type(exc).__name__,
                                     checkpoint_preserved=True)
            else:
                self.error = exception_error
                with self._lock:
                    self.progress = {**self.progress, "stage": "failed", "activity_message": self.error}
                self.store.set_session_state(self.session_id, "failed", self.error)
        finally:
            self._log_processor_errors()
            stopped = self.source._stop.is_set()
            final_state = ("runtime_interrupted" if self._resume_initialization_failed else
                           ("failed" if self.error else ("stopped" if stopped else
                            str(self.progress.get("stage", "complete")))))
            self._log_processing_summary(final_state)
            terminal_event = ("resume_initialization_failed" if self._resume_initialization_failed else
                              ("session_stopped" if stopped else
                               ("session_failed" if self.error else "session_completed")))
            self._log_diagnostic(terminal_event, state=final_state)
            self.source.close()
            if self._gpu_sampler:
                self._gpu_sampler.close()
            reset_project_context(token)
            if self.on_complete:
                self.on_complete(self.session_id)

    def _resume_failed_before_first_frame(self) -> bool:
        """Keep a valid checkpoint retryable only if this attempt consumed no new frame."""
        if self._pause_checkpoint_failed or not self.resume_checkpoint:
            return False
        saved_frames = max(0, int(self.resume_checkpoint.get("frames_seen") or 0))
        saved_time = max(0.0, float(self.resume_checkpoint.get("source_time") or 0.0))
        return (int(self.source.frames_read or 0) <= saved_frames and
                float(self.source.last_source_time or 0.0) <= saved_time + 1e-6)

    def state(self) -> dict:
        with self._lock:
            try:
                cpu_percent = self._process.cpu_percent(interval=None)
                memory_mb = self._process.memory_info().rss / (1024 * 1024)
            except psutil.Error:
                cpu_percent = None
                memory_mb = None
            capture_fps_actual = (self.source._graphics_capture.observed_fps
                                  if self.source._graphics_capture else self.source.observed_analysis_fps)
            gpu_percent = self._gpu_sampler.read() if self._gpu_sampler else None
            return {"session_id": self.session_id,
                    "state": "stopping" if self.source._stop.is_set() and self.worker and self.worker.is_alive()
                    else ("paused" if self.source.paused and self.source.wait_until_paused(timeout=0)
                          and self._pause_persisted.is_set()
                          and self.worker and self.worker.is_alive()
                          else ("pausing" if self.source.paused and self.worker and self.worker.is_alive()
                                else ("running" if self.worker and self.worker.is_alive()
                                      else self.progress.get("stage", "stopped")))),
                    "progress": dict(self.progress), "error": self.error,
                    "window": client_window(self.hwnd) if self.hwnd else None,
                    "capture_source": self.capture_source,
                    "regions": self.source.regions(),
                    # `fps` is kept for older clients; new clients receive both rates.
                    "fps": self.source.sample_fps,
                    "analysis_fps": self.source.sample_fps,
                    "capture_fps": self.source.capture_fps,
                    "analysis_fps_actual": self.source.observed_analysis_fps,
                    "capture_fps_actual": capture_fps_actual,
                    "cpu_percent": cpu_percent,
                    "gpu_percent": gpu_percent,
                    "memory_mb": memory_mb,
                    "capture_backend": self.source.capture_backend}


class RuntimeCaptureManager:
    def __init__(self, store: DubSyncStore, data_dir: Path,
                 settings_provider: Callable[[], dict], project_storage: ProjectStorage,
                 on_complete: Callable | None = None):
        self.store = store
        self.data_dir = data_dir
        self.settings_provider = settings_provider
        self.project_storage = project_storage
        self.on_complete = on_complete
        self.jobs: dict[str, RuntimeCaptureJob] = {}
        self._lock = threading.RLock()

    def processes(self) -> list[dict]:
        own = {os.getpid()}
        try:
            own.update(child.pid for child in psutil.Process().children(recursive=True))
        except (psutil.Error, OSError):
            pass
        result = []
        for item in visible_game_windows(own):
            result.append(item)
        return result[:100]

    def monitors(self) -> list[dict]:
        return available_capture_monitors() if os.name == "nt" else []

    def start(self, project_id: str, hwnd: int | None, regions: list[dict], language: str,
              fps: float = 5.0, overlay_mode: str = "python",
              capture_backend: str = "legacy", capture_fps: float | None = None,
              source_kind: str = "window", monitor_index: int | None = None,
              area_rect: dict | None = None, new_real_analysis: bool = False) -> dict:
        with self._lock:
            if any(job.worker and job.worker.is_alive() for job in self.jobs.values()):
                raise ValueError("Já existe uma Captura Real ativa. Encerre-a antes de iniciar outra.")
        source_kind = str(source_kind or "window").casefold()
        if source_kind == "window":
            if hwnd is None:
                raise ValueError("Selecione uma janela de jogo aberta e visível.")
            window = client_window(hwnd)
            if not window:
                raise ValueError("Selecione uma janela de jogo aberta e visível.")
            pid = int(window["pid"])
            try:
                process = psutil.Process(pid)
                process_name = process.name()
            except psutil.Error as exc:
                raise ValueError("O processo do jogo não está mais disponível.") from exc
            capture_source = {"kind": "window"}
            source_uri = f"game://{pid}/{hwnd}"
        else:
            if hwnd is not None:
                raise ValueError("Monitor e Área personalizada não aceitam HWND; selecione uma única fonte.")
            if source_kind not in {"monitor", "custom_area"}:
                raise ValueError("Fonte de captura inválida.")
            if capture_backend != "windows_graphics_capture":
                raise ValueError("Monitor e Área personalizada exigem Windows Graphics Capture; não há fallback de captura da tela inteira.")
            capture_source = resolve_runtime_capture_source(source_kind, monitor_index, area_rect)
            window = None
            pid = None
            process_name = capture_source["monitor_label"]
            source_uri = (f"monitor://{monitor_index}" if source_kind == "monitor"
                          else f"screen-area://{monitor_index}/{capture_source['area_rect']['x']},"
                               f"{capture_source['area_rect']['y']},"
                               f"{capture_source['area_rect']['width']},"
                               f"{capture_source['area_rect']['height']}")
        cleaned_regions = live_capture_regions(regions)
        if not cleaned_regions:
            raise ValueError("Adicione ao menos uma ROI ativa antes de iniciar.")
        if not any(item.get("enabled", True) for item in cleaned_regions):
            raise ValueError("Mantenha ao menos uma ROI de diálogo ativa.")
        if overlay_mode not in {"python", "native"}:
            raise ValueError("Modo de overlay inválido.")
        if capture_backend not in {"legacy", "windows_graphics_capture"}:
            raise ValueError("Backend de captura inválido.")
        if capture_backend == "windows_graphics_capture" and not windows_graphics_capture_available():
            raise RuntimeError(
                "Windows Graphics Capture não está disponível neste serviço. "
                "Execute setup.ps1 e reinicie o serviço quando for seguro."
            )
        session_id = str(uuid.uuid4())
        with self.store.Session() as db:
            from ..database.models import DubbingProject
            project = db.get(DubbingProject, project_id)
            if not project:
                raise KeyError(project_id)
            slug = project.slug
        session_dir = self.project_storage.capture_session_dir(slug, session_id)
        analysis_fps = max(1.0, min(20.0, float(fps)))
        capture_rate = max(1.0, min(60.0, float(capture_fps if capture_fps is not None else fps)))
        processing_settings = live_capture_processing_settings(self.settings_provider(), analysis_fps)
        config = {"mode": "game_live", "capture_source": capture_source,
                  "regions": cleaned_regions, "duration": 0, "start": 0,
                  "asset_root": f"projects/{slug}/capture/sessions/{session_id}",
                  "video_only": True,
                  "runtime_overlay": overlay_mode,
                  "capture_backend": capture_backend,
                  "processing_settings": processing_settings,
                  "runtime_capture": {"fps": analysis_fps,
                                      "analysis_fps": analysis_fps,
                                      "capture_fps": capture_rate,
                                      "capture_backend": capture_backend}}
        if hwnd is not None:
            config.update({"hwnd": int(hwnd), "pid": pid, "process_name": process_name,
                           "window_title": str(window.get("title", ""))})
        project_video_id = self.store.create_session(
            session_id, "game", source_uri, 0, 0, language, config,
            state="preparing", new_real_analysis=new_real_analysis)
        job = RuntimeCaptureJob(self.store, project_id, session_id, hwnd, cleaned_regions,
                                language, session_dir, {**config["processing_settings"],
                                                       "runtime_capture": config["runtime_capture"]},
                                on_complete=self._finished, capture_source=capture_source)
        with self._lock:
            self.jobs[session_id] = job
        job._log_diagnostic("session_started", hwnd=int(hwnd) if hwnd is not None else None, process_id=pid,
                            capture_source=capture_source,
                            capture_backend=capture_backend,
                            analysis_fps=analysis_fps, capture_fps=capture_rate,
                            roi_count=len(cleaned_regions),
                            enabled_roi_count=sum(1 for item in cleaned_regions if item.get("enabled", True)))
        job.launch()
        return {"session_id": session_id, "project_video_id": project_video_id,
                "state": "preparing", "config_json": config}

    def _finished(self, session_id: str) -> None:
        # Keep the latest jobs queryable until a later start so the UI can render final status.
        if self.on_complete:
            self.on_complete(session_id)

    def get(self, session_id: str) -> RuntimeCaptureJob | None:
        with self._lock:
            return self.jobs.get(session_id)

    def pause(self, session_id: str) -> dict:
        job = self.get(session_id)
        if not job or not job.worker or not job.worker.is_alive():
            raise KeyError(session_id)
        with self._lock:
            if not job.source.paused:
                job.source.pause()
                job._log_diagnostic("pause_requested")
                self.store.set_session_state(session_id, "pausing")
                threading.Thread(target=self._finish_pause, args=(session_id, job),
                                 name=f"DubSyncPause-{session_id[:8]}", daemon=True).start()
        return job.state()

    def _finish_pause(self, session_id: str, job: RuntimeCaptureJob) -> None:
        while job.worker and job.worker.is_alive():
            if job.source.wait_until_paused(timeout=0.2):
                break
            if job.source._stop.is_set() or not job.source.paused:
                return
        with self._lock:
            if (self.jobs.get(session_id) is job and job.worker and job.worker.is_alive() and
                    job.source.paused and not job.source._stop.is_set() and
                    job.source.wait_until_paused(timeout=0)):
                try:
                    checkpoint = job._persist_checkpoint(job.processor.last_packet_time if job.processor else
                                                         job.source.last_source_time)
                except Exception as exc:
                    job._pause_checkpoint_failed = True
                    job.error = f"Não foi possível salvar o ponto de retomada: {type(exc).__name__}."
                    job._log_diagnostic("checkpoint_save_failed", exception_type=type(exc).__name__)
                    job.source.stop()
                    self.store.set_session_state(session_id, "failed", job.error)
                    return
                self.store.set_session_state(session_id, "paused")
                job._pause_persisted.set()
                job._log_diagnostic("session_paused", source_time=checkpoint["source_time"])

    def resume(self, session_id: str) -> dict:
        job = self.get(session_id)
        if not job or not job.worker or not job.worker.is_alive():
            raise KeyError(session_id)
        with self._lock:
            if not job.source.paused or not job.source.wait_until_paused(timeout=0):
                raise KeyError(session_id)
            job.source.resume()
            job._pause_persisted.clear()
            job._log_diagnostic("session_resumed")
            self.store.set_session_state(session_id, "running")
        return job.state()

    def resume_from_checkpoint(self, session_id: str, project_id: str, hwnd: int | None,
                               source_kind: str = "window", monitor_index: int | None = None,
                               area_rect: dict | None = None) -> dict:
        """Resume a persisted capture after explicitly rebinding its source."""
        with self._lock:
            if any(existing.worker and existing.worker.is_alive() for existing in self.jobs.values()):
                raise ValueError("Já existe uma Captura Real ativa. Encerre-a antes de retomar outra.")
        session = self.store.session(session_id)
        if not session or session.get("source_type") != "game":
            raise KeyError(session_id)
        if str(session.get("project_id") or "") != str(project_id):
            raise KeyError(session_id)
        config = dict(session.get("config_json") or {})
        checkpoint = config.get("runtime_checkpoint")
        if (session.get("state") not in {"paused", "runtime_interrupted"}
                or not isinstance(checkpoint, dict) or checkpoint.get("version") != 1):
            raise ValueError("Esta sessão não tem um ponto de retomada válido.")
        saved_source = dict(config.get("capture_source") or {"kind": "window"})
        saved_kind = str(saved_source.get("kind") or "window")
        source_kind = str(source_kind or saved_kind).casefold()
        if source_kind != saved_kind:
            raise ValueError("Selecione novamente o mesmo tipo de fonte salvo nesta sessão.")
        window = None
        process_name = ""
        if source_kind == "window":
            if hwnd is None:
                raise ValueError("Selecione novamente uma janela de jogo aberta e visível.")
            window = client_window(int(hwnd))
            if not window:
                raise ValueError("Selecione novamente uma janela de jogo aberta e visível.")
            try:
                process = psutil.Process(int(window["pid"]))
                process_name = process.name()
            except (psutil.Error, KeyError, TypeError, ValueError) as exc:
                raise ValueError("O processo da janela selecionada não está mais disponível.") from exc
            capture_source = {"kind": "window"}
        else:
            if hwnd is not None:
                raise ValueError("Não envie HWND ao retomar uma fonte de monitor.")
            selected_monitor = monitor_index or saved_source.get("monitor_index")
            selected_area = area_rect if area_rect is not None else saved_source.get("area_rect")
            capture_source = resolve_runtime_capture_source(source_kind, selected_monitor, selected_area)
            process_name = capture_source["monitor_label"]
        cleaned_regions = live_capture_regions(config.get("regions") or [])
        if not cleaned_regions or not any(item.get("enabled", True) for item in cleaned_regions):
            raise ValueError("A sessão não tem uma ROI de diálogo ativa para retomar.")
        durable_events = self.store.events(session_id=session_id)
        checkpoint = reconcile_runtime_checkpoint(checkpoint, durable_events)
        config["regions"] = cleaned_regions
        config["capture_source"] = capture_source
        if window:
            config["hwnd"] = int(hwnd)
            config["pid"] = int(window["pid"])
            config["process_name"] = process_name
            config["window_title"] = str(window.get("title", ""))
        else:
            for key in ("hwnd", "pid", "window_title"):
                config.pop(key, None)
            config["process_name"] = process_name
        config["last_runtime_rebind_at"] = datetime.now(timezone.utc).isoformat()
        # Store the exact interrupted rows in the checkpoint in the same transaction
        # that closes open rows. A later capture can then reconcile only those events.
        checkpoint = self.store.prepare_runtime_resume(session_id, config, checkpoint)
        settings = dict(config.get("processing_settings") or self.settings_provider() or {})
        runtime_settings = dict(config.get("runtime_capture") or {})
        settings["runtime_capture"] = runtime_settings
        job = RuntimeCaptureJob(
            self.store, project_id, session_id, int(hwnd) if hwnd is not None else None, cleaned_regions,
            session.get("language") or "en", self.store.session_asset_dir(session_id),
            settings, on_complete=self._finished, resume_checkpoint=checkpoint,
            capture_source=capture_source,
        )
        with self._lock:
            self.jobs[session_id] = job
        self.store.set_session_state(session_id, "preparing")
        job._log_diagnostic("session_resumed_after_restart", source_time=checkpoint["source_time"],
                            frame_offset=checkpoint.get("frames_seen", 0))
        job.launch()
        return {"session_id": session_id, "state": "preparing",
                "resumed_from_source_time": checkpoint["source_time"],
                "window": window, "capture_source": capture_source, "regions": cleaned_regions}

    def stop(self, session_id: str) -> dict:
        job = self.get(session_id)
        if not job or not job.worker or not job.worker.is_alive():
            raise KeyError(session_id)
        with self._lock:
            job.source.stop()
            job._log_diagnostic("stop_requested")
            self.store.set_session_state(session_id, "stopping")
        return job.state()

    def update_regions(self, session_id: str, regions: list[dict]) -> dict:
        job = self.get(session_id)
        if not job or not job.worker or not job.worker.is_alive():
            raise KeyError(session_id)
        cleaned = validate_regions(regions)
        if not cleaned:
            raise ValueError("Mantenha ao menos uma ROI ativa.")
        if not any(item.get("enabled", True) for item in cleaned):
            raise ValueError("Mantenha ao menos uma ROI de diálogo ativa.")
        with job._persistence_lock:
            job.source.set_regions(cleaned)
            job.log_roi_update(cleaned)
            session = self.store.session(session_id) or {}
            config = dict(session.get("config_json") or {})
            config["regions"] = cleaned
            self.store.update_session_config(session_id, config)
        return job.state()


def list_game_windows(excluded_pids: set[int] | None = None) -> list[dict]:
    return visible_game_windows(excluded_pids or set())
