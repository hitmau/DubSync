from __future__ import annotations

import json
import os
import re
import tempfile
from copy import deepcopy
from datetime import datetime, timezone
from pathlib import Path
from threading import RLock


APP_ROOT = Path(__file__).resolve().parents[1]
SETTINGS_PATH = APP_ROOT / ".data" / "settings.json"
OPENAI_TEST_PATH = APP_ROOT / ".data" / "openai_test_result.json"
ENV_PATH = APP_ROOT / ".env.local"

FONT_SIZE_DEFAULTS = {
    "title": 31,
    "panel_title": 15,
    "subtitle": 13,
    "body": 12,
    "field": 11,
    "button": 11,
    "description": 10,
    "data": 11,
    "metadata": 10,
    "monospace": 10,
    "icon": 16,
}
MAX_FONT_PROFILES = 20
MAX_FONT_PROFILE_NAME_LENGTH = 40

DEFAULT_SETTINGS = {
    "detection": {
        "analysis_fps": 8,
        "change_threshold": 2.4,
        "changed_pixel_fraction": 0.006,
        "periodic_ocr_seconds": 1.25,
        "stable_observations": 3,
        "absence_observations": 2,
    },
    "preprocess": {
        "mode": "balanced",
        "contrast": 1.15,
        "brightness": 0,
        "clahe": True,
        "threshold": "otsu",
        "threshold_value": 180,
        "morphology": 1,
        "smart_upscale": True,
        "smart_sharpen": False,
        "fallback_confidence": 0.78,
    },
    "ocr": {
        "min_confidence": 0.30,
        "detection_side_limit": 1280,
        "strip_trailing_hud_artifacts": False,
    },
    "calibration": {
        "model": "gpt-5.4-mini",
        "duration_seconds": 10,
        "sample_count": 6,
    },
    "review": {
        "show_split_preview": True,
        "permanent_discard": False,
        "confirm_dialogue_removal": True,
    },
    "dubbing": {
        "provider": "omnivoice",
        "base_url": "http://127.0.0.1:8015",
        "timeout_seconds": 600,
        "auto_start_docker": False,
        "master_format": "flac_24khz_mono",
    },
    "appearance": {
        "border_width": 1,
        "border_color": "#26364d",
        "font_sizes": FONT_SIZE_DEFAULTS,
        "font_profiles": [],
        "font_profile_id": "default",
    },
    # Browser shortcuts used to live only in each browser's localStorage. Keeping
    # this group in the shared settings file lets the web and Windows clients agree.
    "shortcuts": {
        "bindings": {},
        "steps": {},
    },
}

_LOCK = RLock()


def _bounded(value, low, high, cast):
    try:
        parsed = cast(value)
    except (TypeError, ValueError, OverflowError):
        parsed = cast(low)
    return max(low, min(high, parsed))


def _sanitize_font_profiles(value) -> list[dict]:
    if not isinstance(value, list):
        return []
    profiles = []
    profile_ids = set()
    profile_names = set()
    for item in value:
        if len(profiles) >= MAX_FONT_PROFILES:
            break
        if not isinstance(item, dict):
            continue
        profile_id = str(item.get("id", "")).strip()
        if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_-]{0,63}", profile_id):
            continue
        if profile_id.casefold() in {"default", "custom"} or profile_id in profile_ids:
            continue
        name = str(item.get("name", "")).strip()[:MAX_FONT_PROFILE_NAME_LENGTH]
        normalized_name = name.casefold()
        if not name or normalized_name in profile_names:
            continue
        sizes = item.get("font_sizes", {})
        if not isinstance(sizes, dict):
            sizes = {}
        profiles.append({
            "id": profile_id,
            "name": name,
            "font_sizes": {
                role: _bounded(sizes.get(role, default), 7, 48, float)
                for role, default in FONT_SIZE_DEFAULTS.items()
            },
        })
        profile_ids.add(profile_id)
        profile_names.add(normalized_name)
    return profiles


def sanitize_settings(value: dict | None) -> dict:
    result = deepcopy(DEFAULT_SETTINGS)
    if not isinstance(value, dict):
        return result
    detection = value.get("detection", {})
    if isinstance(detection, dict):
        result["detection"].update({
            "analysis_fps": int(_bounded(detection.get("analysis_fps", result["detection"]["analysis_fps"]), 2, 15, int)),
            "change_threshold": _bounded(detection.get("change_threshold", result["detection"]["change_threshold"]), 0.2, 20, float),
            "changed_pixel_fraction": _bounded(detection.get("changed_pixel_fraction", result["detection"]["changed_pixel_fraction"]), 0.001, 0.2, float),
            "periodic_ocr_seconds": _bounded(detection.get("periodic_ocr_seconds", result["detection"]["periodic_ocr_seconds"]), 0.25, 8, float),
            "stable_observations": int(_bounded(detection.get("stable_observations", result["detection"]["stable_observations"]), 1, 8, int)),
            "absence_observations": int(_bounded(detection.get("absence_observations", result["detection"]["absence_observations"]), 1, 8, int)),
        })
    preprocess = value.get("preprocess", {})
    if isinstance(preprocess, dict):
        result["preprocess"].update({
            "mode": preprocess.get("mode") if preprocess.get("mode") in {"fast", "balanced", "thorough"} else "balanced",
            "contrast": _bounded(preprocess.get("contrast", result["preprocess"]["contrast"]), 0.5, 2.5, float),
            "brightness": int(_bounded(preprocess.get("brightness", result["preprocess"]["brightness"]), -80, 80, int)),
            "clahe": bool(preprocess.get("clahe", True)),
            "threshold": preprocess.get("threshold") if preprocess.get("threshold") in {"none", "otsu", "adaptive", "manual"} else "none",
            "threshold_value": int(_bounded(preprocess.get("threshold_value", result["preprocess"]["threshold_value"]), 40, 245, int)),
            "morphology": int(_bounded(preprocess.get("morphology", result["preprocess"]["morphology"]), 0, 5, int)),
            "smart_upscale": bool(preprocess.get("smart_upscale", True)),
            "smart_sharpen": bool(preprocess.get("smart_sharpen", False)),
            "fallback_confidence": _bounded(preprocess.get("fallback_confidence", result["preprocess"]["fallback_confidence"]), 0.3, 0.98, float),
        })
    ocr = value.get("ocr", {})
    if isinstance(ocr, dict):
        result["ocr"].update({
            "min_confidence": _bounded(ocr.get("min_confidence", result["ocr"]["min_confidence"]), 0.05, 0.95, float),
            "detection_side_limit": int(_bounded(ocr.get("detection_side_limit", result["ocr"]["detection_side_limit"]), 640, 2560, int)),
            "strip_trailing_hud_artifacts": bool(ocr.get(
                "strip_trailing_hud_artifacts", result["ocr"]["strip_trailing_hud_artifacts"])),
        })
    calibration = value.get("calibration", {})
    if isinstance(calibration, dict):
        model = str(calibration.get("model", result["calibration"]["model"])).strip()
        result["calibration"].update({
            "model": model[:80] or DEFAULT_SETTINGS["calibration"]["model"],
            "duration_seconds": int(_bounded(calibration.get("duration_seconds", result["calibration"]["duration_seconds"]), 3, 30, int)),
            "sample_count": int(_bounded(calibration.get("sample_count", result["calibration"]["sample_count"]), 3, 10, int)),
        })
    review = value.get("review", {})
    if isinstance(review, dict):
        result["review"].update({
            "show_split_preview": bool(review.get("show_split_preview", True)),
            "permanent_discard": bool(review.get("permanent_discard", False)),
            "confirm_dialogue_removal": bool(review.get("confirm_dialogue_removal", True)),
        })
    dubbing = value.get("dubbing", {})
    if isinstance(dubbing, dict):
        base_url = str(dubbing.get("base_url", result["dubbing"]["base_url"])).strip().rstrip("/")
        if base_url not in {"http://127.0.0.1:8015", "http://localhost:8015", "http://[::1]:8015"}:
            base_url = DEFAULT_SETTINGS["dubbing"]["base_url"]
        master_format = str(dubbing.get("master_format", result["dubbing"]["master_format"])).strip().lower()
        if master_format not in {"wav_24khz_mono", "flac_24khz_mono"}:
            master_format = DEFAULT_SETTINGS["dubbing"]["master_format"]
        result["dubbing"].update({
            "provider": "omnivoice",
            "base_url": base_url,
            "timeout_seconds": int(_bounded(dubbing.get("timeout_seconds", result["dubbing"]["timeout_seconds"]), 30, 1800, int)),
            "auto_start_docker": bool(dubbing.get("auto_start_docker", False)),
            "master_format": master_format,
        })
    appearance = value.get("appearance", {})
    if isinstance(appearance, dict):
        border_color = str(appearance.get("border_color", result["appearance"]["border_color"])).strip()
        if not re.fullmatch(r"#[0-9a-fA-F]{6}", border_color):
            border_color = DEFAULT_SETTINGS["appearance"]["border_color"]
        font_sizes = appearance.get("font_sizes", {})
        if not isinstance(font_sizes, dict):
            font_sizes = {}
        font_profiles = _sanitize_font_profiles(appearance.get("font_profiles", []))
        font_profile_id = str(appearance.get("font_profile_id", "default")).strip()
        if font_profile_id not in {"default", "custom", *(profile["id"] for profile in font_profiles)}:
            font_profile_id = "custom"
        result["appearance"].update({
            "border_width": _bounded(appearance.get("border_width", result["appearance"]["border_width"]), 0.5, 4, float),
            "border_color": border_color.lower(),
            "font_sizes": {
                role: _bounded(font_sizes.get(role, default), 7, 48, float)
                for role, default in FONT_SIZE_DEFAULTS.items()
            },
            "font_profiles": font_profiles,
            "font_profile_id": font_profile_id,
        })
    shortcuts = value.get("shortcuts", {})
    if isinstance(shortcuts, dict):
        allowed_actions = {
            "togglePlayback", "seekBackward", "seekForward", "seekFineBackward",
            "seekFineForward", "seekFastBackward", "seekFastForward", "previousDialogue",
            "nextDialogue", "manualDialogue", "removeDialogue", "zoomIn", "zoomOut",
            "fitTimeline", "centerPlayhead", "openDubbing", "generateDubbingTake",
        }
        bindings = shortcuts.get("bindings", {})
        if isinstance(bindings, dict):
            clean_bindings = {}
            for action, binding in bindings.items():
                if action not in allowed_actions or not isinstance(binding, dict):
                    continue
                code = str(binding.get("code", "")).strip()
                if not code or len(code) > 32:
                    continue
                clean_bindings[action] = {
                    "code": code,
                    "ctrl": bool(binding.get("ctrl", False)),
                    "alt": bool(binding.get("alt", False)),
                    "shift": bool(binding.get("shift", False)),
                    "meta": bool(binding.get("meta", False)),
                }
            result["shortcuts"]["bindings"] = clean_bindings
        steps = shortcuts.get("steps", {})
        if isinstance(steps, dict):
            result["shortcuts"]["steps"] = {
                "main": _bounded(steps.get("main", 1), 0.01, 3600, float),
                "fine": _bounded(steps.get("fine", 0.1), 0.01, 60, float),
                "fast": _bounded(steps.get("fast", 5), 0.1, 3600, float),
            }
    return result


def load_settings() -> dict:
    with _LOCK:
        try:
            saved = json.loads(SETTINGS_PATH.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            saved = {}
        return sanitize_settings(saved)


def save_settings(value: dict) -> dict:
    clean = sanitize_settings(value)
    with _LOCK:
        SETTINGS_PATH.parent.mkdir(parents=True, exist_ok=True)
        fd, temporary = tempfile.mkstemp(prefix="settings-", suffix=".tmp", dir=SETTINGS_PATH.parent)
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                json.dump(clean, stream, ensure_ascii=False, indent=2)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, SETTINGS_PATH)
        finally:
            try:
                os.unlink(temporary)
            except FileNotFoundError:
                pass
    return clean


def openai_api_key() -> str | None:
    key = os.environ.get("OPENAI_API_KEY", "").strip()
    if key.startswith("sk-"):
        return key
    try:
        lines = ENV_PATH.read_text(encoding="utf-8").splitlines()
    except OSError:
        return None
    for line in lines:
        match = re.match(r"^\s*OPENAI_API_KEY\s*=\s*(.*?)\s*$", line)
        if match:
            candidate = match.group(1).strip().strip("\"'")
            if candidate.startswith("sk-"):
                return candidate
    return None


def save_openai_api_key(value: str | None) -> bool:
    """Store an OpenAI key in the existing local env file without returning it."""
    if os.environ.get("OPENAI_API_KEY", "").strip():
        raise ValueError("OPENAI_API_KEY está definida no ambiente do serviço e tem prioridade sobre o arquivo local.")
    key = (value or "").strip()
    if key and (not key.startswith("sk-") or any(char in key for char in "\r\n\0\"'")):
        raise ValueError("Informe uma chave OpenAI válida iniciada por sk-.")

    try:
        lines = ENV_PATH.read_text(encoding="utf-8").splitlines()
    except FileNotFoundError:
        lines = []
    except OSError as exc:
        raise ValueError("Não foi possível ler o arquivo local de configuração.") from exc

    output = []
    replaced = False
    for line in lines:
        if re.match(r"^\s*OPENAI_API_KEY\s*=", line):
            if key:
                output.append(f"OPENAI_API_KEY={key}")
            replaced = True
        else:
            output.append(line)
    if key and not replaced:
        output.append(f"OPENAI_API_KEY={key}")

    if output:
        ENV_PATH.parent.mkdir(parents=True, exist_ok=True)
        fd, temporary = tempfile.mkstemp(prefix="env-", suffix=".tmp", dir=ENV_PATH.parent)
        try:
            with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as stream:
                stream.write("\n".join(output) + "\n")
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, ENV_PATH)
        finally:
            try:
                os.unlink(temporary)
            except FileNotFoundError:
                pass
    else:
        try:
            ENV_PATH.unlink()
        except FileNotFoundError:
            pass
        except OSError as exc:
            raise ValueError("Não foi possível remover a chave do arquivo local.") from exc
    return bool(key)


def load_openai_test_result() -> dict | None:
    with _LOCK:
        try:
            saved = json.loads(OPENAI_TEST_PATH.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            return None
    if not isinstance(saved, dict) or not isinstance(saved.get("ok"), bool):
        return None
    tested_at = str(saved.get("tested_at", ""))[:40]
    selected_model = str(saved.get("selected_model", ""))[:120]
    message = str(saved.get("message", ""))[:300]
    if not tested_at:
        return None
    return {
        "ok": saved["ok"],
        "tested_at": tested_at,
        "selected_model": selected_model,
        "selected_model_available": bool(saved.get("selected_model_available", False)),
        "message": message,
    }


def save_openai_test_result(*, ok: bool, selected_model: str, selected_model_available: bool,
                            message: str, tested_at: str | None = None) -> dict:
    result = {
        "ok": bool(ok),
        "tested_at": (tested_at or datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z"))[:40],
        "selected_model": str(selected_model or "")[:120],
        "selected_model_available": bool(selected_model_available),
        "message": str(message or "")[:300],
    }
    with _LOCK:
        OPENAI_TEST_PATH.parent.mkdir(parents=True, exist_ok=True)
        fd, temporary = tempfile.mkstemp(prefix="openai-test-", suffix=".tmp", dir=OPENAI_TEST_PATH.parent)
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                json.dump(result, stream, ensure_ascii=False, indent=2)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, OPENAI_TEST_PATH)
        finally:
            try:
                os.unlink(temporary)
            except FileNotFoundError:
                pass
    return result


def public_settings(value: dict | None = None) -> dict:
    key = openai_api_key()
    key_hint = f"{key[:8]}...{key[-4:]}" if key and len(key) > 12 else (f"{key[:3]}...{key[-2:]}" if key else None)
    return {**sanitize_settings(value or load_settings()),
            "font_size_defaults": dict(FONT_SIZE_DEFAULTS),
            "openai": {"configured": bool(key), "env_file": ENV_PATH.name, "key_hint": key_hint,
                       "last_test": load_openai_test_result()}}
