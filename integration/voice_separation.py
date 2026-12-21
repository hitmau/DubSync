"""Recover the music-and-effects bed of a voice file by comparing its language versions.

Localized cutscenes usually share one background mix and differ only in the voices. After
aligning the versions, the background is what most of the *other* languages agree on in each
time/frequency bin, so a complex median keeps music and effects and drops the voices.
"""
from __future__ import annotations

import subprocess
from pathlib import Path

import numpy as np

FFT_SIZE = 4096
HOP = 1024
CHUNK_FRAMES = 430          # about 10 s at 44.1 kHz
MIN_VERSIONS = 3            # besides the version being dubbed
MIN_CORRELATION = 0.25
LANGUAGE_DIRS = {
    "en", "de", "es", "fr", "it", "ja", "jp", "ru", "pt", "br", "pl", "ko", "kr", "zh", "cn", "cs", "tr", "nl",
    "english", "german", "spanish", "french", "italian", "japanese", "russian", "portuguese", "polish", "korean",
    "chinese", "czech", "turkish", "dutch",
}
CREATE_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def sibling_versions(relative: str, root: Path) -> list[Path]:
    """Paths (relative to root) of the same file in the other language folders."""
    parts = Path(relative).parts
    for index in range(len(parts) - 2, -1, -1):
        if parts[index].casefold() not in LANGUAGE_DIRS:
            continue
        parent = root.joinpath(*parts[:index])
        if not parent.is_dir():
            return []
        found = []
        for folder in sorted(parent.iterdir()):
            if folder.name.casefold() in LANGUAGE_DIRS and folder.name.casefold() != parts[index].casefold():
                candidate = folder.joinpath(*parts[index + 1:])
                if candidate.is_file():
                    found.append(candidate.relative_to(root))
        return found
    return []


def write_audio(path: Path, audio: np.ndarray, rate: int) -> None:
    result = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-y", "-f", "f32le", "-ac", str(audio.shape[1]),
                             "-ar", str(rate), "-i", "-", "-c:a", "flac", "-sample_fmt", "s32", str(path)],
                            input=audio.astype(np.float32).tobytes(), capture_output=True, timeout=300,
                            creationflags=CREATE_NO_WINDOW)
    if result.returncode != 0:
        raise ValueError(result.stderr.decode("utf-8", "replace")[-300:])


def decode(path: Path, rate: int, channels: int) -> np.ndarray:
    result = subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-i", str(path), "-f", "f32le", "-ac", str(channels),
                             "-ar", str(rate), "-"], capture_output=True, timeout=300, creationflags=CREATE_NO_WINDOW)
    if result.returncode != 0:
        raise ValueError(result.stderr.decode("utf-8", "replace")[-300:])
    return np.frombuffer(result.stdout, np.float32).reshape(-1, channels)


def _background_signal(audio: np.ndarray) -> np.ndarray:
    """Voices sit in the center, so left minus right is the best alignment signal when it exists."""
    if audio.shape[1] == 2:
        side = (audio[:, 0] - audio[:, 1]) / 2
        if side.std() > 0.05 * audio.std():
            return side
    return audio.mean(axis=1)


def _lag(reference: np.ndarray, other: np.ndarray, limit: int | None = None) -> tuple[float, float]:
    size = 1 << int(np.ceil(np.log2(len(reference) + len(other))))
    cross = np.fft.irfft(np.fft.rfft(reference, size) * np.conj(np.fft.rfft(other, size)), size)
    if limit is not None:
        cross[limit + 1:size - limit] = -np.inf
    peak = int(np.argmax(cross))
    value = float(cross[peak])
    left, right = float(cross[peak - 1]), float(cross[(peak + 1) % size])
    curve = left - 2 * value + right
    shift = 0.5 * (left - right) / curve if np.isfinite(curve) and curve < 0 else 0.0
    energy = float(np.sqrt(np.dot(reference, reference) * np.dot(other, other))) or 1.0
    return (peak if peak < size // 2 else peak - size) + shift, value / energy


def _slice(audio: np.ndarray, start: int, length: int) -> np.ndarray:
    out = np.zeros((length, audio.shape[1]), np.float32)
    first, last = max(0, start), min(len(audio), start + length)
    if last > first:
        out[first - start:last - start] = audio[first:last]
    return out


def _consensus(own: np.ndarray, others: list[np.ndarray]) -> np.ndarray:
    """What the other languages share. ``own`` stays out so its voice cannot leak into the bed.

    Voices only add energy, so the magnitude is capped at a low quantile of the versions.
    """
    stack = np.stack(others)
    middle = np.median(stack.real, axis=0) + 1j * np.median(stack.imag, axis=0)
    ceiling = np.quantile(np.abs(np.concatenate([own[None], stack])), 0.35, axis=0)
    return middle * np.minimum(1, ceiling / np.maximum(np.abs(middle), 1e-9))


def remove_center_voice(audio: np.ndarray, rate: int) -> np.ndarray | None:
    """Fallback for stereo files without language versions: drop the voice band of the center only."""
    if audio.shape[1] != 2:
        return None
    middle, side = audio.mean(axis=1), (audio[:, 0] - audio[:, 1]) / 2
    if side.std() <= 0.05 * audio.std():
        return None
    spectrum = np.fft.rfft(middle)
    frequency = np.fft.rfftfreq(len(middle), 1 / rate)
    voice_band = np.clip((frequency - 90) / 60, 0, 1) * np.clip((9000 - frequency) / 1500, 0, 1)
    middle = np.fft.irfft(spectrum * (1 - voice_band), len(middle)).astype(np.float32)
    return np.stack([middle + side, middle - side], axis=1)


def _match_gain(spectrum: np.ndarray, own: np.ndarray) -> np.ndarray | None:
    """Scale one version to the original using only bins where both hold the same sound (equal phase)."""
    power = np.abs(spectrum) ** 2
    loud = power > np.percentile(power, 70)
    if not loud.any():
        return None
    ratio = own[loud] * np.conj(spectrum[loud]) / np.maximum(power[loud], 1e-12)
    shared = ratio[(ratio.real > 0.2) & (np.abs(ratio.imag) < 0.12 * ratio.real) & (ratio.real < 5)]
    if len(shared) < 200:
        return None
    return spectrum * float(np.median(shared.real))


def recover_background(original: np.ndarray, versions: list[np.ndarray]) -> tuple[np.ndarray, dict] | None:
    """Return (background, report) aligned with ``original``, or None when versions do not share a bed."""
    reference = _background_signal(original)
    aligned = []
    for version in versions:
        lag, correlation = _lag(reference, _background_signal(version))
        if correlation >= MIN_CORRELATION:
            aligned.append((version, int(round(lag))))
    if len(aligned) < MIN_VERSIONS:
        return None
    window = np.sqrt(np.hanning(FFT_SIZE + 1)[:-1]).astype(np.float32)[None, :, None]
    omega = 2 * np.pi * np.arange(FFT_SIZE // 2 + 1) / FFT_SIZE
    frames = int(np.ceil((len(original) + FFT_SIZE) / HOP))
    output = np.zeros(((frames - 1) * HOP + FFT_SIZE, original.shape[1]), np.float32)
    weight = np.zeros((len(output), 1), np.float32)
    used, fallback = [], 0
    for begin in range(0, frames, CHUNK_FRAMES):
        count = min(CHUNK_FRAMES, frames - begin)
        start = begin * HOP - FFT_SIZE + HOP
        length = (count - 1) * HOP + FFT_SIZE
        index = np.arange(FFT_SIZE)[None, :] + HOP * np.arange(count)[:, None]

        def spectrum(audio):
            return np.fft.rfft(audio[index] * window, axis=1).astype(np.complex64)

        base = _slice(original, start, length)
        own = spectrum(base)
        stack = [own]
        base_signal = _background_signal(base)
        for version, lag in aligned:
            piece = _slice(version, start - lag, length)
            if piece.std() < 1e-5 or base.std() < 1e-5:
                continue
            fine, correlation = _lag(base_signal, _background_signal(piece), limit=64)
            if correlation < MIN_CORRELATION:
                continue
            whole = int(round(fine))
            piece = _slice(version, start - lag - whole, length)
            stack.append(spectrum(piece) * np.exp(-1j * omega * (fine - whole)).astype(np.complex64)[None, :, None])
        if len(stack) - 1 < MIN_VERSIONS:
            background, fallback = own, fallback + (1 if base.std() >= 1e-4 else 0)
        else:
            matched = [item for item in (_match_gain(item, own) for item in stack[1:]) if item is not None]
            if len(matched) >= MIN_VERSIONS:
                used.append(len(matched))
                background = _consensus(own, matched)
            else:
                background, fallback = own, fallback + 1
        restored = np.fft.irfft(background, FFT_SIZE, axis=1).astype(np.float32) * window
        for frame in range(count):
            at = (begin + frame) * HOP
            output[at:at + FFT_SIZE] += restored[frame]
            weight[at:at + FFT_SIZE] += window[0] ** 2
    if not used or fallback > len(used):
        return None
    offset = FFT_SIZE - HOP
    result = (output / np.maximum(weight, 1e-6))[offset:offset + len(original)]
    return result, {"versions": min(used), "chunks": len(used), "chunks_without_match": fallback}
