"""Best-effort detection of a game's integration profile from what DubSync already knows.

Nothing here writes to the game folder: it only lists directories and reads small
metadata files (Steam app manifests, GOG/Epic markers) to suggest profile values.
Each suggested field carries a confidence so the UI can highlight what needs review.
"""
from __future__ import annotations

import fnmatch
import os
import re
import unicodedata
from pathlib import Path

IGNORED_EXE = re.compile(r"(unins|uninstall|crash|report|redist|vc_?redist|dxsetup|setup|launcher_?helper|"
                         r"ue4prereq|ueprereq|dotnet|directx|easyanticheat|anticheat|^eac|battleye|cleanup|update|"
                         r"installer|ubisoftconnect|splash|config|conf\b|^hlds|dedicated|server|dos4gw|^pass\.|"
                         r"handler|helper|hltv|benchmark|cefprocess|webhelper|7z|unitycrash)", re.I)
WINDOWS_PATH = re.compile(r"[A-Za-z]:\\[^\r\n\"'<>|?*]+")
STEAM_ROOTS = (r"C:\Program Files (x86)\Steam", r"C:\Program Files\Steam")


def _normalize(text: str) -> str:
    text = unicodedata.normalize("NFKD", text or "").encode("ascii", "ignore").decode("ascii")
    return re.sub(r"[^a-z0-9]+", " ", text.lower()).strip()


def _words(text: str) -> set[str]:
    return {word for word in _normalize(text).split() if len(word) > 1 and word not in {"the", "of", "and", "remastered"}}


def _steam_libraries() -> list[Path]:
    libraries: list[Path] = []
    for root in STEAM_ROOTS:
        vdf = Path(root) / "steamapps" / "libraryfolders.vdf"
        if not vdf.is_file():
            continue
        libraries.append(Path(root))
        try:
            text = vdf.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            continue
        for match in re.finditer(r'"path"\s+"([^"]+)"', text):
            path = Path(match.group(1).replace("\\\\", "\\"))
            if path not in libraries:
                libraries.append(path)
    # Libraries copied from another Windows install are not listed in libraryfolders.vdf.
    for letter in "CDEFGHIJKLMNOPQRSTUVWXYZ":
        for guess in (f"{letter}:\\SteamLibrary", f"{letter}:\\Steam", f"{letter}:\\Games\\Steam",
                      f"{letter}:\\Program Files (x86)\\Steam", f"{letter}:\\Program Files\\Steam"):
            path = Path(guess)
            try:
                if path not in libraries and (path / "steamapps").is_dir():
                    libraries.append(path)
            except OSError:
                continue
    return [path for path in libraries if (path / "steamapps").is_dir()]


def _read_manifest(path: Path) -> dict:
    try:
        text = path.read_text(encoding="utf-8", errors="ignore")
    except OSError:
        return {}
    return {key: value for key, value in re.findall(r'^\s*"(\w+)"\s+"([^"]*)"', text, re.M)}


def _steam_manifest_for(install_root: Path) -> dict | None:
    """Return the Steam app manifest whose installdir is install_root, if any."""
    parts = [part.lower() for part in install_root.parts]
    if "steamapps" not in parts or "common" not in parts:
        return None
    index = parts.index("steamapps")
    steamapps = Path(*install_root.parts[:index + 1])
    common_index = parts.index("common")
    if common_index + 1 >= len(install_root.parts):
        return None
    installdir = install_root.parts[common_index + 1].lower()
    for manifest in steamapps.glob("appmanifest_*.acf"):
        data = _read_manifest(manifest)
        if data.get("installdir", "").lower() == installdir:
            return data
    return None


def _steam_root_of(path: Path) -> Path | None:
    parts = [part.lower() for part in path.parts]
    if "steamapps" in parts and "common" in parts:
        index = parts.index("common")
        if index + 1 < len(path.parts):
            return Path(*path.parts[:index + 2])
    return None


def _find_by_title(game_title: str) -> Path | None:
    wanted = _words(game_title)
    if not wanted:
        return None
    best, best_score = None, 0.0
    for library in _steam_libraries():
        for manifest in (library / "steamapps").glob("appmanifest_*.acf"):
            data = _read_manifest(manifest)
            name_words = _words(data.get("name", "")) | _words(data.get("installdir", ""))
            score = len(wanted & name_words) / len(wanted)
            folder = library / "steamapps" / "common" / data.get("installdir", "")
            if score > best_score and data.get("installdir") and folder.is_dir():
                best, best_score = folder, score
    return best if best_score >= 0.5 else None


def _executables(root: Path, depth: int = 3) -> list[Path]:
    found: list[Path] = []
    base_depth = len(root.parts)
    try:
        for current, dirs, files in os.walk(root):
            current_path = Path(current)
            if len(current_path.parts) - base_depth >= depth:
                dirs[:] = []
            dirs[:] = [name for name in dirs if not name.lower().startswith(("_commonredist", "redist", "directx", "support"))]
            for name in files:
                if name.lower().endswith(".exe") and not IGNORED_EXE.search(name):
                    found.append(current_path / name)
            if len(found) > 200:
                break
    except OSError:
        pass
    return found


def _compact(text: str) -> str:
    return _normalize(text).replace(" ", "")


def _pick_executable(root: Path, game_title: str) -> tuple[Path | None, str]:
    candidates = _executables(root)
    if not candidates:
        return None, "missing"
    names = [game_title, root.name]
    wanted = set().union(*(_words(name) for name in names))
    compact_names = [_compact(name) for name in names if _compact(name)]

    def score(path: Path) -> tuple:
        stem = _compact(path.stem)
        word_hits = len(wanted & _words(path.stem))
        contained = any(stem and (stem in name or name in stem) for name in compact_names if len(stem) >= 3)
        try:
            size = path.stat().st_size
        except OSError:
            size = 0
        shipping = "shipping" in path.stem.lower()
        return (word_hits + (2 if contained else 0), shipping, size, -len(path.relative_to(root).parts))

    ranked = sorted(candidates, key=score, reverse=True)
    confidence = "high" if len(candidates) == 1 or score(ranked[0])[0] > 0 else "review"
    return ranked[0], confidence


def _inventory(root: Path, max_entries: int = 60000, max_depth: int = 6) -> dict:
    """Names, directories, extensions and relative paths of the game tree (read-only)."""
    files: set[str] = set()
    dirs: set[str] = set()
    paths: list[str] = []
    extensions: dict[str, int] = {}
    count = 0
    base_depth = len(root.parts)
    try:
        for current, subdirs, names in os.walk(root):
            current_path = Path(current)
            if len(current_path.parts) - base_depth >= max_depth:
                subdirs[:] = []
            for name in subdirs:
                dirs.add(name.lower())
            relative = current_path.relative_to(root).as_posix().lower()
            for name in names:
                lowered = name.lower()
                files.add(lowered)
                suffix = Path(lowered).suffix
                if suffix:
                    extensions[suffix] = extensions.get(suffix, 0) + 1
                paths.append(f"{relative}/{lowered}" if relative != "." else lowered)
                count += 1
            if count >= max_entries:
                break
    except OSError:
        pass
    return {"files": files, "dirs": dirs, "paths": paths, "extensions": extensions}


def _exe_strings(executable: Path | None, limit_bytes: int = 64 * 1024 * 1024) -> str:
    if not executable or not executable.is_file():
        return ""
    try:
        with executable.open("rb") as stream:
            data = stream.read(limit_bytes)
    except OSError:
        return ""
    ascii_strings = re.findall(rb"[\x20-\x7e]{5,}", data)
    wide_strings = re.findall(rb"(?:[\x20-\x7e]\x00){5,}", data)
    return "\n".join([item.decode("latin1") for item in ascii_strings] +
                     [item.decode("utf-16le", "ignore") for item in wide_strings])


def _match_marker(kind: str, value: str, inventory: dict, exe_text: str) -> bool:
    if kind == "file":
        return any(fnmatch.fnmatchcase(name, value) for name in inventory["files"]) if any(ch in value for ch in "*?[") \
            else value in inventory["files"]
    if kind == "dir":
        return any(fnmatch.fnmatchcase(name, value) for name in inventory["dirs"]) if any(ch in value for ch in "*?[") \
            else value in inventory["dirs"]
    if kind == "path":
        return any(value in path for path in inventory["paths"])
    if kind == "ext":
        return inventory["extensions"].get(value, 0) > 0
    if kind == "exe":
        return bool(exe_text) and re.search(value, exe_text) is not None
    return False


def _score(signature: dict, inventory: dict, exe_text: str) -> tuple[int, list[str]]:
    total, evidence = 0, []
    for kind, value, weight in signature["markers"]:
        if _match_marker(kind, value, inventory, exe_text):
            total += weight
            label = {"file": "arquivo", "dir": "pasta", "path": "caminho", "ext": "extensão", "exe": "executável contém"}[kind]
            shown = value if kind != "exe" else value.replace("\\", "").split("|")[0]
            evidence.append(f"{label} {shown}")
    return total, evidence


def analyze_game(root: Path, executable: Path | None) -> dict:
    """Identify engine, audio middleware and the likely way to deliver dubbed voice."""
    from .engine_signatures import ENGINES, MIDDLEWARE, MIN_SCORE
    inventory = _inventory(root)
    exe_text = _exe_strings(executable)
    ranked = sorted(((*_score(signature, inventory, exe_text), signature) for signature in ENGINES),
                    key=lambda item: item[0], reverse=True)
    best_score, best_evidence, best = ranked[0]
    runner_up = ranked[1][0] if len(ranked) > 1 else 0
    middleware = []
    for item in MIDDLEWARE:
        score, evidence = _score(item, inventory, exe_text)
        if score >= 2:
            middleware.append({"id": item["id"], "name": item["name"], "voice_format": item["voice_format"],
                               "note": item["note"], "evidence": evidence, "score": score})
    middleware.sort(key=lambda item: item["score"], reverse=True)
    top_extensions = sorted(inventory["extensions"].items(), key=lambda item: item[1], reverse=True)[:12]
    company = ""
    for pattern in (r"(?m)^\$?([A-Z][A-Za-z0-9 &.,-]{2,40}?)(?: Ltd\.| Inc\.| LLC)$",):
        match = re.search(pattern, exe_text) if exe_text else None
        if match:
            company = match.group(0).lstrip("$")
    if best_score < MIN_SCORE:
        return {"engine": None, "confidence": "missing", "evidence": [], "middleware": middleware,
                "top_extensions": top_extensions, "company": company,
                "candidates": [{"name": sig["name"], "score": score} for score, _ev, sig in ranked[:3] if score]}
    confidence = "high" if best_score >= 5 and best_score - runner_up >= 2 else "review"
    return {"engine": {key: best[key] for key in ("id", "name", "vendor", "audio", "integration", "plugin_kind")},
            "confidence": confidence, "score": best_score, "evidence": best_evidence,
            "middleware": middleware, "top_extensions": top_extensions, "company": company,
            "candidates": [{"name": sig["name"], "score": score} for score, _ev, sig in ranked[:3] if score]}


def _platform(root: Path) -> tuple[str, str]:
    lowered = str(root).lower()
    if "steamapps" in lowered:
        return "Windows · Steam", "high"
    if any(root.glob("goggame-*.info")):
        return "Windows · GOG", "high"
    if (root / ".egstore").is_dir():
        return "Windows · Epic Games", "high"
    if "windowsapps" in lowered or "xboxgames" in lowered:
        return "Windows · Microsoft Store", "high"
    return "Windows", "review"


def detect_profile(*, game_title: str, dub_language: str, game_version: str | None,
                   hint_texts: list[str], current: dict | None = None) -> dict:
    """Suggest profile values. Returns fields, per-field confidence and human notes."""
    current = current or {}
    root: Path | None = None
    root_source = ""
    saved_root = str(current.get("install_root") or "").strip()
    if saved_root and Path(saved_root).is_dir():
        root, root_source = Path(saved_root), "perfil salvo"
    if root is None:
        for text in hint_texts:
            for match in WINDOWS_PATH.findall(text or ""):
                path = Path(match.strip().rstrip(".,;"))
                while path and not path.exists() and path.parent != path:
                    path = path.parent
                if not path.exists():
                    continue
                steam_root = _steam_root_of(path)
                if steam_root and steam_root.is_dir():
                    root, root_source = steam_root, "arquivos importados do projeto"
                    break
                probe = path if path.is_dir() else path.parent
                while probe.parent != probe:
                    if _executables(probe, depth=1):
                        root, root_source = probe, "arquivos importados do projeto"
                        break
                    probe = probe.parent
                if root:
                    break
            if root:
                break
    if root is None:
        found = _find_by_title(game_title)
        if found:
            root, root_source = found, "biblioteca Steam"

    fields: dict = {"language": dub_language or "pt-BR", "audio_format": "ogg", "bitrate_kbps": 64}
    confidence: dict = {"language": "high", "audio_format": "default", "bitrate_kbps": "default"}
    notes: list[str] = []
    if root is None:
        for key in ("install_root", "executable_path", "engine", "platform", "build_version"):
            fields[key] = ""
            confidence[key] = "missing"
        notes.append("Não encontrei a pasta do jogo. Use 'Localizar pasta…' e detecte de novo.")
        return {"found": False, "fields": fields, "confidence": confidence, "notes": notes}

    fields["install_root"] = str(root)
    confidence["install_root"] = "high"
    notes.append(f"Pasta encontrada pelos {root_source}." if root_source != "perfil salvo" else "Pasta do perfil salvo.")
    executable, exe_confidence = _pick_executable(root, game_title)
    fields["executable_path"] = str(executable) if executable else ""
    confidence["executable_path"] = exe_confidence
    if not executable:
        notes.append("Nenhum executável encontrado na pasta. Localize o .exe manualmente.")
    analysis = analyze_game(root, executable)
    engine = analysis.get("engine")
    if engine:
        fields["engine"], confidence["engine"] = engine["name"], analysis["confidence"]
        notes.append(f"Engine: {engine['name']} ({engine['vendor']}). Pistas: {', '.join(analysis['evidence'][:4])}.")
        notes.append(f"Como levar a dublagem para o jogo: {engine['integration']}")
        if analysis["confidence"] == "review":
            notes.append("A engine tem pistas parecidas com outras; confira o campo Engine.")
    else:
        fields["engine"], confidence["engine"] = "Custom", "review"
        notes.append("Nenhuma engine conhecida bateu com os arquivos do jogo; ficou como Custom.")
    for item in analysis.get("middleware", [])[:2]:
        notes.append(f"Áudio: {item['name']} ({item['voice_format']}).")
    fields["platform"], confidence["platform"] = _platform(root)
    manifest = _steam_manifest_for(root)
    if manifest and manifest.get("buildid"):
        fields["build_version"], confidence["build_version"] = f"Steam build {manifest['buildid']}", "high"
    elif game_version:
        fields["build_version"], confidence["build_version"] = game_version, "review"
    else:
        fields["build_version"], confidence["build_version"] = "", "missing"
        notes.append("Informe a versão ou build instalado do jogo.")
    voice_ogg = any(item["id"] == "loose-ogg" for item in analysis.get("middleware", []))
    fields["audio_format"], confidence["audio_format"] = "ogg", "high" if voice_ogg else "default"
    return {"found": True, "fields": fields, "confidence": confidence, "notes": notes, "analysis": analysis}
