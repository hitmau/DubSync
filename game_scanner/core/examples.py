from __future__ import annotations

import json
import os
import re
from pathlib import Path

from game_scanner.core.models import DiagnosticReport


_AUDIO_SUFFIXES = {".ogg", ".wav", ".mp3", ".flac", ".opus", ".m4a", ".aac"}
_IGNORED_OCR = {"interagir", "ouvir", "foco", "hollow knight"}
_IGNORED_OCR_FRAGMENTS = ("steam", "para acampar", "pressione enter", "press enter")


def _normalized_path(value: str | Path | None) -> str:
    if not value:
        return ""
    try:
        return os.path.normcase(os.path.abspath(str(value)))
    except (OSError, TypeError, ValueError):
        return ""


def runtime_text_examples(report: DiagnosticReport, runtime_root: Path,
                          limit: int = 5) -> list[dict]:
    """Return distinct, high-confidence visible text captured for this game."""
    target_root = _normalized_path(report.root_path)
    target_executable = _normalized_path(report.executable_path)
    sessions = []
    try:
        sessions = list(runtime_root.glob("OBS_*/observation.json"))
    except OSError:
        return []

    def modified_at(path: Path) -> float:
        try:
            return path.stat().st_mtime
        except OSError:
            return 0.0

    examples: list[dict] = []
    seen: set[str] = set()
    # Recent observations are the most useful when a game has several sessions.
    for session_path in sorted(sessions, key=modified_at, reverse=True):
        try:
            data = json.loads(session_path.read_text(encoding="utf-8"))
        except (OSError, ValueError, TypeError):
            continue
        session_executable = _normalized_path(data.get("executable_path"))
        session_root = _normalized_path(Path(session_executable).parent) if session_executable else ""
        same_game = (
            data.get("static_report_id") == report.report_id
            or bool(target_executable and session_executable == target_executable)
            or bool(target_root and session_root == target_root)
        )
        if not same_game:
            continue

        for observation in data.get("visual_observations", []):
            for line in observation.get("ocr_lines", []):
                try:
                    confidence = float(line.get("confidence", 0))
                except (TypeError, ValueError):
                    continue
                text = re.sub(r"\s+", " ", str(line.get("text", ""))).strip()
                folded = text.casefold()
                letters = sum(character.isalpha() for character in text)
                if (confidence < 0.72 or len(text) < 18 or letters < 10
                        or folded in _IGNORED_OCR or " qps" in folded
                        or folded.endswith(" qps") or folded == report.game_name.casefold()
                        or any(fragment in folded for fragment in _IGNORED_OCR_FRAGMENTS)):
                    continue
                key = re.sub(r"[^a-z0-9]+", "", folded)
                if not key or key in seen:
                    continue
                seen.add(key)
                examples.append({
                    "text": text,
                    "confidence": confidence,
                    "at": observation.get("at", ""),
                    "frame_path": observation.get("frame_path", ""),
                    "source": observation.get("source", "automatic_ocr"),
                })
                if len(examples) >= limit:
                    return examples
    return examples


def runtime_frame_path(example: dict, runtime_root: Path) -> Path | None:
    """Resolve a captured frame only when it remains inside scanner runtime data."""
    value = example.get("frame_path")
    if not value:
        return None
    try:
        root = runtime_root.resolve(strict=True)
        frame = Path(value).resolve(strict=True)
        frame.relative_to(root)
        return frame if frame.is_file() else None
    except (OSError, ValueError, TypeError):
        return None


def standalone_audio_examples(report: DiagnosticReport, limit: int = 3) -> list[Path]:
    """Resolve playable loose audio assets without leaving the selected game folder."""
    finding = next((item for item in report.findings if item.layer == "audio"), None)
    if not finding or not report.root_path:
        return []
    try:
        root = Path(report.root_path).resolve(strict=True)
    except OSError:
        return []

    result: list[Path] = []
    seen: set[str] = set()
    for evidence in finding.evidence:
        if evidence.kind != "audio_file":
            continue
        try:
            candidate = (root / evidence.path).resolve(strict=True)
            candidate.relative_to(root)
            if candidate.suffix.casefold() not in _AUDIO_SUFFIXES or not candidate.is_file():
                continue
            if candidate.stat().st_size > 200 * 1024 * 1024:
                continue
        except (OSError, ValueError):
            continue
        key = os.path.normcase(str(candidate))
        if key in seen:
            continue
        seen.add(key)
        result.append(candidate)
        if len(result) >= limit:
            break
    return result
