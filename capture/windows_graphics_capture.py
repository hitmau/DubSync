from __future__ import annotations

import importlib
import threading
import time
from collections import deque
from typing import Any

import numpy as np


def _load_capture_type():
    try:
        module = importlib.import_module("windows_capture")
        return module.WindowsCapture
    except Exception as exc:
        raise RuntimeError(
            "A captura nativa do Windows não está instalada neste serviço. "
            "Execute setup.ps1 para instalar as dependências e reinicie o serviço quando a sessão atual puder ser encerrada."
        ) from exc


def windows_graphics_capture_available() -> bool:
    try:
        _load_capture_type()
        return True
    except RuntimeError:
        return False


class WindowsGraphicsCaptureStream:
    """Keeps only the newest HWND frame from Windows Graphics Capture."""

    def __init__(self, hwnd: int | None = None, fps: float = 5.0, capture_type=None,
                 monitor_index: int | None = None, crop_rect: dict[str, int] | None = None):
        if (hwnd is None) == (monitor_index is None):
            raise ValueError("Informe exatamente uma janela ou um monitor para Windows Graphics Capture.")
        self.hwnd = int(hwnd) if hwnd is not None else None
        self.monitor_index = int(monitor_index) if monitor_index is not None else None
        self.crop_rect = ({key: int(crop_rect[key]) for key in ("x", "y", "width", "height")}
                          if crop_rect is not None else None)
        if self.crop_rect and (self.crop_rect["x"] < 0 or self.crop_rect["y"] < 0 or
                               self.crop_rect["width"] < 1 or self.crop_rect["height"] < 1):
            raise ValueError("O recorte nativo do monitor precisa ter coordenadas e dimensões positivas.")
        self.fps = max(1.0, min(60.0, float(fps)))
        self._capture_type = capture_type
        self._condition = threading.Condition()
        self._capture: Any = None
        self._control: Any = None
        self._latest: np.ndarray | None = None
        self._generation = 0
        self._latest_arrival_monotonic = 0.0
        self._latest_arrival_wall_time = 0.0
        self._capture_epoch = 0
        self._last_copy_at = 0.0
        self._copy_times: deque[float] = deque(maxlen=120)
        self._paused = False
        self._stopping = False
        self._closed = False
        self._error: Exception | None = None

    def start(self, timeout: float = 8.0) -> None:
        capture_type = self._capture_type or _load_capture_type()
        interval_ms = max(1, round(1000 / self.fps))
        capture = capture_type(
            cursor_capture=False,
            draw_border=False,
            secondary_window=False,
            minimum_update_interval=interval_ms,
            dirty_region=False,
            monitor_index=self.monitor_index,
            window_name=None,
            window_hwnd=self.hwnd,
        )
        self._capture = capture

        @capture.event
        def on_frame_arrived(frame, capture_control):
            arrival_monotonic = time.monotonic()
            arrival_wall_time = time.time()
            with self._condition:
                if self._stopping or self._paused or arrival_monotonic - self._last_copy_at < 1 / self.fps:
                    return
                self._last_copy_at = arrival_monotonic
                capture_epoch = self._capture_epoch
            try:
                source_frame = frame
                if self.crop_rect:
                    rect = self.crop_rect
                    right = rect["x"] + rect["width"]
                    bottom = rect["y"] + rect["height"]
                    if right > int(getattr(frame, "width", 0)) or bottom > int(getattr(frame, "height", 0)):
                        raise RuntimeError("O frame WGC do monitor é menor que a área personalizada selecionada.")
                    crop = getattr(frame, "crop", None)
                    if not callable(crop):
                        raise RuntimeError("A versão instalada do WGC não fornece recorte nativo de frame.")
                    source_frame = crop(rect["x"], rect["y"], right, bottom)
                convert = getattr(source_frame, "convert_to_bgr", None) or getattr(source_frame, "to_bgr", None)
                if convert is None:
                    raise RuntimeError("A versão instalada da captura nativa não fornece conversão BGR.")
                converted = convert()
                image = np.asarray(converted.frame_buffer, dtype=np.uint8).copy()
                if image.ndim != 3 or image.shape[2] != 3 or image.size == 0:
                    raise RuntimeError("O Windows Graphics Capture retornou um frame inválido.")
            except Exception as exc:
                with self._condition:
                    self._error = exc
                    self._condition.notify_all()
                try:
                    capture_control.stop()
                except Exception:
                    pass
                return
            with self._condition:
                if self._stopping or self._paused or capture_epoch != self._capture_epoch:
                    return
                self._latest = image
                self._generation += 1
                self._latest_arrival_monotonic = arrival_monotonic
                self._latest_arrival_wall_time = arrival_wall_time
                copied_at = time.monotonic()
                while self._copy_times and copied_at - self._copy_times[0] > 2.0:
                    self._copy_times.popleft()
                self._copy_times.append(copied_at)
                self._condition.notify_all()

        @capture.event
        def on_closed():
            with self._condition:
                self._closed = True
                self._condition.notify_all()

        try:
            self._control = capture.start_free_threaded()
        except Exception as exc:
            self._fail_and_stop(exc)
            raise RuntimeError(f"Não foi possível iniciar Windows Graphics Capture: {exc}") from exc

        with self._condition:
            ready = self._condition.wait_for(
                lambda: self._latest is not None or self._error is not None or self._closed or self._stopping,
                timeout=max(0.1, float(timeout)),
            )
            error = self._error
            closed = self._closed
            has_frame = self._latest is not None
        if error:
            self.stop()
            raise RuntimeError(f"Falha ao obter frame nativo do jogo: {error}") from error
        if closed and not has_frame:
            self.stop()
            raise RuntimeError("A janela do jogo foi fechada antes de fornecer um frame.")
        if not ready or not has_frame:
            self.stop()
            raise RuntimeError("O Windows não forneceu um frame da janela do jogo no tempo esperado.")

    def _fail_and_stop(self, error: Exception) -> None:
        with self._condition:
            self._error = error
            self._stopping = True
            self._condition.notify_all()
        control = self._control
        if control:
            try:
                control.stop()
            except Exception:
                pass

    def latest_frame(self, copy: bool = True) -> np.ndarray | None:
        image, _generation = self.latest_frame_state(copy=copy)
        return image

    def latest_frame_state(self, copy: bool = True) -> tuple[np.ndarray | None, int]:
        image, generation, _arrival_monotonic, _arrival_wall_time = self.latest_frame_timed_state(copy=copy)
        return image, generation

    def latest_frame_timed_state(self, copy: bool = True) -> tuple[np.ndarray | None, int, float, float]:
        """Return the latest image and its native callback-arrival timestamps."""
        with self._condition:
            if self._error:
                raise RuntimeError(f"Falha na captura nativa: {self._error}") from self._error
            if self._closed and not self._stopping:
                raise RuntimeError("A janela do jogo foi fechada durante a captura.")
            image = self._latest
            return ((image.copy() if copy and image is not None else image), self._generation,
                    self._latest_arrival_monotonic, self._latest_arrival_wall_time)

    def wait_for_generation(self, after_generation: int, timeout: float) -> bool:
        with self._condition:
            self._condition.wait_for(
                lambda: self._generation > after_generation or self._error is not None or
                self._closed or self._stopping,
                timeout=max(0.0, float(timeout)),
            )
            if self._error:
                raise RuntimeError(f"Falha na captura nativa: {self._error}") from self._error
            if self._closed and not self._stopping:
                raise RuntimeError("A janela do jogo foi fechada durante a captura.")
            return self._generation > after_generation

    @property
    def observed_fps(self) -> float:
        with self._condition:
            if len(self._copy_times) < 2 or time.monotonic() - self._copy_times[-1] > 2.0:
                return 0.0
            elapsed = self._copy_times[-1] - self._copy_times[0]
            return (len(self._copy_times) - 1) / elapsed if elapsed > 0 else 0.0

    def wait_for_frame(self, timeout: float) -> bool:
        with self._condition:
            self._condition.wait_for(
                lambda: self._latest is not None or self._error is not None or self._closed or self._stopping,
                timeout=max(0.0, float(timeout)),
            )
            if self._error:
                raise RuntimeError(f"Falha na captura nativa: {self._error}") from self._error
            if self._closed and not self._stopping:
                raise RuntimeError("A janela do jogo foi fechada durante a captura.")
            return self._latest is not None

    def set_paused(self, paused: bool) -> None:
        with self._condition:
            paused = bool(paused)
            if self._paused != paused:
                self._capture_epoch += 1
            self._paused = paused
            if not paused:
                self._last_copy_at = 0.0

    def stop(self) -> None:
        with self._condition:
            if self._stopping:
                control = self._control
            else:
                self._stopping = True
                control = self._control
                self._condition.notify_all()
        if control:
            try:
                control.stop()
            except Exception:
                pass
