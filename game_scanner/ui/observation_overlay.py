"""Compact, non-activating status panel shown over the observed game."""

from __future__ import annotations

import ctypes
import os
import re
import tkinter as tk
from typing import Callable


WIDTH = 360
HEIGHT = 250
BUBBLE_SIZE = 52
BUBBLE_TRANSPARENT = "#ff00ff"
BG = "#071522"
EDGE = "#187ac1"
TEXT = "#edf4ff"
MUTED = "#a3bddb"
CYAN = "#44bfff"
GREEN = "#20d8a0"
YELLOW = "#ffd160"


def visible_ocr_text(lines: list[dict] | None, game_name: str,
                     fallback: str = "") -> str:
    """Show OCR lines without the window title or the capture FPS counter."""
    if lines is None:
        text = fallback.strip()
        if text.casefold() == game_name.casefold():
            return ""
        if game_name and text.casefold().startswith(game_name.casefold() + " "):
            text = text[len(game_name):].strip()
        return text
    selected = []
    for line in lines:
        try:
            confidence = float(line.get("confidence", 0))
        except (TypeError, ValueError):
            continue
        text = " ".join(str(line.get("text", "")).split())
        if (confidence < 0.45 or not text
                or text.casefold() == game_name.casefold()
                or re.fullmatch(r"\d+\s*(?:QPS|FPS)", text, flags=re.IGNORECASE)):
            continue
        selected.append(text)
    return "\n".join(selected)


class ObservationOverlay:
    def __init__(self, owner: tk.Misc, on_hide: Callable[[], None],
                 on_bounds: Callable[[tuple[int, int, int, int] | None], None]):
        self.on_bounds = on_bounds
        self.window = tk.Toplevel(owner)
        self.window.withdraw()
        self.window.overrideredirect(True)
        self.window.configure(bg=EDGE)
        self.window.attributes("-topmost", True)
        bubble_background = BG
        try:
            self.window.attributes("-toolwindow", True)
            self.window.attributes("-alpha", 0.94)
            self.window.attributes("-transparentcolor", BUBBLE_TRANSPARENT)
            bubble_background = BUBBLE_TRANSPARENT
        except tk.TclError:
            pass
        self.visible = False
        self.compact = False
        self.dragged = False
        self.drag_offset: tuple[int, int] | None = None
        self.bubble_press: tuple[int, int] | None = None
        self.bubble_was_dragged = False
        self.position = (0, 0)
        self.pid: int | None = None
        self.capture_count = 0
        self.last_game_window: dict | None = None

        self.panel = tk.Frame(self.window, bg=BG, padx=10, pady=8)
        self.panel.pack(fill="both", expand=True, padx=1, pady=1)
        header = tk.Frame(self.panel, bg=BG)
        header.pack(fill="x")
        header_title = tk.Label(header, text="◉  DubSync · observando", bg=BG, fg=CYAN,
                                font=("Segoe UI", 10, "bold"))
        header_title.pack(side="left")
        tk.Button(header, text="×", command=on_hide, bg=BG, fg=MUTED,
                  activebackground="#16304b", activeforeground=TEXT,
                  relief="flat", bd=0, font=("Segoe UI", 13, "bold"),
                  cursor="hand2", padx=5).pack(side="right")
        tk.Button(header, text="◉ Compactar", command=self.collapse, bg=BG, fg=CYAN,
                  activebackground="#16304b", activeforeground=TEXT,
                  relief="flat", bd=0, font=("Segoe UI", 8, "bold"),
                  cursor="hand2", padx=5).pack(side="right", padx=(0, 5))
        for handle in (header, header_title):
            handle.bind("<ButtonPress-1>", self._drag_start)
            handle.bind("<B1-Motion>", self._drag_move)

        self.state_label = tk.Label(self.panel, text="Aguardando a janela do jogo", bg=BG,
                                    fg=YELLOW, font=("Segoe UI", 9), anchor="w")
        self.state_label.pack(fill="x", pady=(5, 0))
        self.count_label = tk.Label(self.panel, text="PID —  ·  0 capturas", bg=BG, fg=MUTED,
                                    font=("Segoe UI", 9), anchor="w")
        self.count_label.pack(fill="x", pady=(2, 0))
        self.last_label = tk.Label(self.panel, text="Aguardando texto visível",
                                   bg="#0e2940", fg=TEXT, font=("Segoe UI", 9),
                                   justify="left", anchor="nw", wraplength=324,
                                   padx=8, pady=7, height=6)
        self.last_label.pack(fill="x", pady=(7, 4))
        tk.Label(self.panel, text="Método externo: tela (MSS) + PaddleOCR", bg=BG,
                 fg=CYAN, font=("Segoe UI", 8, "bold"), anchor="w").pack(fill="x")
        tk.Label(self.panel, text="Engine (1) / Áudio (5): apenas diagnóstico",
                 bg=BG, fg=MUTED, font=("Segoe UI", 8), anchor="w").pack(fill="x", pady=(2, 0))

        self.bubble_canvas = tk.Canvas(
            self.window, width=BUBBLE_SIZE, height=BUBBLE_SIZE,
            bg=bubble_background, highlightthickness=0, bd=0, cursor="hand2")
        self.bubble_canvas.create_oval(3, 3, BUBBLE_SIZE - 3, BUBBLE_SIZE - 3,
                                       fill="#103251", outline=CYAN, width=2)
        self.bubble_canvas.create_text(BUBBLE_SIZE // 2, 21, text="DS",
                                       fill=TEXT, font=("Segoe UI", 11, "bold"))
        self.bubble_count = self.bubble_canvas.create_text(
            BUBBLE_SIZE // 2, 38, text="0", fill=MUTED,
            font=("Segoe UI", 8, "bold"))
        self.bubble_state = self.bubble_canvas.create_oval(
            39, 7, 46, 14, fill=GREEN, outline="")
        self.bubble_canvas.bind("<ButtonPress-1>", self._bubble_drag_start)
        self.bubble_canvas.bind("<B1-Motion>", self._bubble_drag_move)
        self.bubble_canvas.bind("<ButtonRelease-1>", self._bubble_release)

        self.window.geometry(f"{WIDTH}x{HEIGHT}+0+0")
        self.bubble_canvas.pack_forget()
        self.window.update_idletasks()
        self._make_non_activating(self.window)

    def _make_non_activating(self, window: tk.Toplevel):
        if os.name != "nt":
            return
        user32 = ctypes.windll.user32
        hwnd = window.winfo_id()
        current = user32.GetWindowLongW(hwnd, -20)
        user32.SetWindowLongW(hwnd, -20, current | 0x08000000 | 0x00000080)
        user32.SetWindowPos(hwnd, -1, 0, 0, 0, 0,
                            0x0001 | 0x0002 | 0x0010 | 0x0020)

    def _notify_bounds(self):
        if self.visible:
            width, height = ((BUBBLE_SIZE, BUBBLE_SIZE) if self.compact else (WIDTH, HEIGHT))
            self.on_bounds((self.position[0], self.position[1], width, height))
        else:
            self.on_bounds(None)

    def _place_current(self):
        width, height = ((BUBBLE_SIZE, BUBBLE_SIZE) if self.compact else (WIDTH, HEIGHT))
        x, y = self.position
        self.window.geometry(f"{width}x{height}{x:+d}{y:+d}")

    def _show_current(self):
        if self.compact:
            self.panel.pack_forget()
            self.bubble_canvas.pack(fill="both", expand=True)
        else:
            self.bubble_canvas.pack_forget()
            self.panel.pack(fill="both", expand=True, padx=1, pady=1)
        self._place_current()
        self.window.deiconify()
        self.window.lift()
        self._make_non_activating(self.window)
        self.visible = True
        self._notify_bounds()

    def collapse(self):
        """Replace the detail panel with a small, clickable status bubble."""
        if self.compact:
            return
        self.position = (self.position[0] + WIDTH - BUBBLE_SIZE, self.position[1])
        self.compact = True
        if self.visible:
            self._show_current()
        else:
            self._place_current()

    def expand(self):
        if not self.compact:
            return
        x = self.position[0] + BUBBLE_SIZE - WIDTH
        y = self.position[1]
        if self.last_game_window:
            game = self.last_game_window
            max_x = game["left"] + max(8, game["width"] - WIDTH - 8)
            max_y = game["top"] + max(8, game["height"] - HEIGHT - 8)
            x = max(game["left"] + 8, min(x, max_x))
            y = max(game["top"] + 8, min(y, max_y))
        self.position = (x, y)
        self.compact = False
        if self.visible:
            self._show_current()
        else:
            self._place_current()

    def _drag_start(self, event):
        self.drag_offset = (event.x_root - self.position[0], event.y_root - self.position[1])

    def _drag_move(self, event):
        if self.drag_offset is None:
            return
        x = event.x_root - self.drag_offset[0]
        y = event.y_root - self.drag_offset[1]
        self.dragged = True
        self.position = (x, y)
        self._place_current()
        self._notify_bounds()

    def _bubble_drag_start(self, event):
        self.bubble_press = (event.x_root, event.y_root)
        self.bubble_was_dragged = False
        self._drag_start(event)

    def _bubble_drag_move(self, event):
        if self.bubble_press is None:
            return
        if (abs(event.x_root - self.bubble_press[0]) > 4
                or abs(event.y_root - self.bubble_press[1]) > 4):
            self.bubble_was_dragged = True
        if self.bubble_was_dragged:
            self._drag_move(event)

    def _bubble_release(self, _event):
        if self.bubble_press is not None and not self.bubble_was_dragged:
            self.expand()
        self.bubble_press = None
        self.drag_offset = None

    def show_for_game(self, game_window: dict):
        if not game_window.get("foreground"):
            self.hide()
            return
        self.last_game_window = game_window
        if not self.dragged:
            width = BUBBLE_SIZE if self.compact else WIDTH
            x = game_window["left"] + max(8, game_window["width"] - width - 22)
            y = game_window["top"] + 22
            self.position = (x, y)
        self._show_current()

    def hide(self):
        self.window.withdraw()
        self.visible = False
        self._notify_bounds()

    def update(self, *, state: str | None = None,
               pid: int | None = None, count: int | None = None,
               last_text: str | None = None, warning: bool = False):
        if state is not None:
            self.state_label.configure(text=state[:66], fg=YELLOW if warning else GREEN)
            self.bubble_canvas.itemconfigure(self.bubble_state, fill=YELLOW if warning else GREEN)
        if pid is not None:
            self.pid = pid
        if count is not None:
            self.capture_count = count
        if pid is not None or count is not None:
            self.count_label.configure(text=f"PID {self.pid if self.pid is not None else '—'}"
                                       f"  ·  {self.capture_count} capturas")
            self.bubble_canvas.itemconfigure(self.bubble_count, text=str(self.capture_count))
        if last_text is not None:
            cleaned = last_text.strip()
            self.last_label.configure(text=cleaned or "Aguardando texto da cena…")

    def destroy(self):
        self.hide()
        self.window.destroy()
