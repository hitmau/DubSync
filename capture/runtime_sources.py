from __future__ import annotations

from typing import Any

import mss


def available_capture_monitors() -> list[dict[str, Any]]:
    """Describe displays using the same 1-based order used by WGC monitor_index."""
    try:
        with mss.mss() as desktop:
            monitors = list(desktop.monitors[1:])
    except Exception:
        return []
    result = []
    for index, monitor in enumerate(monitors, start=1):
        rect = {key: int(monitor[key]) for key in ("left", "top", "width", "height")}
        if rect["width"] < 80 or rect["height"] < 80:
            continue
        result.append({"monitor_index": index, **rect,
                       "label": f"Monitor {index} · {rect['width']} × {rect['height']}"})
    return result


def resolve_runtime_capture_source(source_kind: str, monitor_index: int | None = None,
                                   area_rect: dict | None = None) -> dict[str, Any]:
    """Validate a display capture target and return its persisted physical-pixel bounds.

    Window targets remain represented by their legacy HWND fields. For WGC display
    targets, custom-area coordinates are relative to the selected monitor so the
    adapter can crop the mapped WGC frame before copying it into an analysis array.
    """
    kind = str(source_kind or "window").strip().casefold()
    if kind not in {"window", "monitor", "custom_area"}:
        raise ValueError("Fonte de captura inválida.")
    if kind == "window":
        if monitor_index is not None or area_rect is not None:
            raise ValueError("A fonte Janela não aceita monitor ou área personalizada.")
        return {"kind": "window"}

    if monitor_index is None or isinstance(monitor_index, bool):
        raise ValueError("Selecione um monitor válido para a Captura Real.")
    monitor = next((item for item in available_capture_monitors()
                    if item["monitor_index"] == int(monitor_index)), None)
    if monitor is None:
        raise ValueError("O monitor selecionado não está disponível. Atualize a lista e tente novamente.")

    bounds = {key: int(monitor[key]) for key in ("left", "top", "width", "height")}
    if kind == "monitor":
        if area_rect is not None:
            raise ValueError("A fonte Monitor inteiro não aceita um recorte personalizado.")
        return {"kind": kind, "monitor_index": int(monitor_index),
                "monitor_label": monitor["label"], "monitor_bounds": bounds,
                "capture_rect": bounds}

    if not isinstance(area_rect, dict):
        raise ValueError("Informe X, Y, largura e altura da área personalizada em pixels.")
    try:
        rect = {key: int(area_rect[key]) for key in ("x", "y", "width", "height")}
    except (KeyError, TypeError, ValueError, OverflowError) as exc:
        raise ValueError("A área personalizada precisa ter coordenadas inteiras em pixels.") from exc
    if any(isinstance(area_rect.get(key), bool) for key in ("x", "y", "width", "height")):
        raise ValueError("As coordenadas da área personalizada precisam ser inteiros válidos.")
    if (rect["x"] < 0 or rect["y"] < 0 or rect["width"] < 80 or rect["height"] < 80
            or rect["x"] + rect["width"] > bounds["width"]
            or rect["y"] + rect["height"] > bounds["height"]):
        raise ValueError("A área personalizada deve medir ao menos 80 × 80 px e ficar dentro do monitor.")
    capture_rect = {"left": bounds["left"] + rect["x"],
                    "top": bounds["top"] + rect["y"],
                    "width": rect["width"], "height": rect["height"]}
    return {"kind": kind, "monitor_index": int(monitor_index),
            "monitor_label": monitor["label"], "monitor_bounds": bounds,
            "area_rect": rect, "capture_rect": capture_rect}
