"""Voice-file adapter: put approved dubbed takes into games that read loose voice files.

For every original voice file that has approved takes linked to it (GameAudioDialogueLink /
occurrence timing), the adapter renders a new file with the same name: each take is placed at
its cue time and mixed with the original voice according to the profile's mix settings. Music
and effects baked into the same file are separated first, so only the voice is turned down.

The result is a portable "voice pack" (a folder and a ZIP) with a manifest and PowerShell
install/restore scripts, so it can be used with or without DubSync. Installing into the game
always keeps the untouched originals in ``_DubSync_originais`` inside the game folder, and
restoring puts them back. Nothing in the game folder is deleted.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import subprocess
import uuid
import zipfile
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import select

from ..database.models import (
    AudioTake, DialogueLine, DialogueOccurrence, DubbingProject, GameAudioAsset, GameAudioDialogueLink, GameProfile,
)
from ..dubbing.audio import data_path
from . import detect, voice_separation

PACK_FORMAT = "dubsync-voice-pack/1"
CATALOG_FORMAT = "dubsync-catalog/1"
BACKUP_DIR = "_DubSync_originais"
STATE_FILE = "dubsync-instalado.json"
MAX_SPEEDUP = 1.35
BED_VERSION = 1  # bump when the separation changes, so cached beds are rebuilt
CREATE_NO_WINDOW = 0x08000000


class VoicePackError(Exception):
    def __init__(self, code: str, message: str, status_code: int = 400):
        super().__init__(message)
        self.code, self.message, self.status_code = code, message, status_code


def _now() -> str:
    return datetime.now(timezone.utc).isoformat()


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _run(command: list[str], timeout: int = 600) -> subprocess.CompletedProcess:
    result = subprocess.run(command, capture_output=True, text=True, timeout=timeout,
                            creationflags=CREATE_NO_WINDOW if hasattr(subprocess, "CREATE_NO_WINDOW") else 0)
    if result.returncode != 0:
        raise VoicePackError("ffmpeg_failed", (result.stderr or result.stdout or "ffmpeg falhou")[-600:], 500)
    return result


def _probe(path: Path) -> dict:
    result = _run(["ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries",
                   "stream=sample_rate,channels:format=duration", "-of", "json", str(path)], timeout=60)
    data = json.loads(result.stdout or "{}")
    stream = (data.get("streams") or [{}])[0]
    return {"sample_rate": int(stream.get("sample_rate") or 44100), "channels": int(stream.get("channels") or 1),
            "duration": float((data.get("format") or {}).get("duration") or 0)}


def dub_id(slug: str, language: str | None) -> str:
    """Stable id of one dub (game + language), shared with the plugin manager."""
    return re.sub(r"[^a-z0-9]+", "-", f"{slug}-{language or 'dub'}".lower()).strip("-")[:96] or "dub"


def _read_state(root: Path) -> dict:
    try:
        state = json.loads((root / BACKUP_DIR / STATE_FILE).read_text(encoding="utf-8-sig"))
        return state if isinstance(state, dict) else {}
    except (OSError, ValueError):
        return {}


class VoicePackService:
    def __init__(self, store, data_root: Path):
        self.store = store
        self.data_root = data_root.resolve()

    # ---------------- data ----------------

    def _context(self, project_id: str) -> dict:
        with self.store.Session() as db:
            project = db.get(DubbingProject, project_id)
            if project is None:
                raise VoicePackError("project_not_found", "Projeto não encontrado.", 404)
            profile = db.scalar(select(GameProfile).where(GameProfile.project_id == project_id,
                                                          GameProfile.profile_key == "primary"))
            if profile is None or not profile.install_root:
                raise VoicePackError("profile_not_configured", "Salve a configuração do jogo (pasta do jogo) primeiro.", 409)
            root = Path(profile.install_root)
            if not root.is_dir():
                raise VoicePackError("game_folder_missing", f"A pasta do jogo não foi encontrada: {root}", 409)
            audio = dict(profile.audio_profile_json or {})
            rows = db.execute(
                select(AudioTake, DialogueOccurrence, GameAudioAsset, GameAudioDialogueLink, DialogueLine)
                .join(DialogueOccurrence, DialogueOccurrence.occurrence_id == AudioTake.occurrence_id)
                .join(DialogueLine, DialogueLine.line_id == AudioTake.line_id)
                .join(GameAudioDialogueLink, GameAudioDialogueLink.occurrence_id == AudioTake.occurrence_id)
                .join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioDialogueLink.audio_asset_id)
                .where(DialogueLine.project_id == project_id, AudioTake.status == "approved",
                       AudioTake.audio_master_path.is_not(None), GameAudioDialogueLink.status == "confirmed")
                .order_by(AudioTake.approved_at.desc())
            ).all()
            clips: dict[str, dict] = {}
            seen: set[str] = set()
            for take, occurrence, asset, link, line in rows:
                if occurrence.occurrence_id in seen:
                    continue  # newest approved take per occurrence
                seen.add(occurrence.occurrence_id)
                original = Path(asset.physical_path)
                try:
                    relative = original.resolve().relative_to(root.resolve()).as_posix()
                except ValueError:
                    continue
                evidence = dict(link.evidence_json or {})
                condition = dict(occurrence.condition_json or {})
                start_ms = int(evidence.get("start_ms", condition.get("cue_start_ms", 0)) or 0)
                end_ms = int(evidence.get("end_ms", condition.get("cue_end_ms", start_ms + 2000)) or start_ms + 2000)
                take_path = data_path(self.data_root, take.audio_master_path)
                if not take_path.is_file():
                    continue
                # Once a pack is installed the game file is the dubbed one; the true original is the backup.
                saved = root / BACKUP_DIR / relative
                clip = clips.setdefault(relative, {"relative": relative, "cues": [],
                                                   "original": saved if saved.is_file() else original})
                clip["cues"].append({"occurrence_id": occurrence.occurrence_id, "take_id": take.take_id,
                                     "start_ms": start_ms, "end_ms": max(end_ms, start_ms + 200),
                                     "take_path": take_path, "duration_ms": take.actual_duration_ms or 0,
                                     "text": line.dub_text})
            for clip in clips.values():
                clip["cues"].sort(key=lambda cue: cue["start_ms"])
            return {"project": {"project_id": project.project_id, "slug": project.slug, "name": project.name,
                                "game_title": project.game_title, "dub_language": project.dub_language},
                    "profile": {"install_root": str(root), "engine": profile.engine, "language": profile.language},
                    "mix": {"mode": audio.get("mix_mode", "manual"), "balance": float(audio.get("mix_balance", 100)),
                            "gain_percent": float(audio.get("volume_percent", 100))},
                    "clips": sorted(clips.values(), key=lambda clip: clip["relative"])}

    def packs_root(self, slug: str) -> Path:
        safe = re.sub(r"[^A-Za-z0-9._-]+", "_", slug).strip("._") or "project"
        return self.data_root / "projects" / safe / "integration" / "voice-packs"

    # ---------------- rendering ----------------

    def _separate(self, clip: dict, root: Path, slug: str, info: dict) -> tuple[str, Path | None, Path | None]:
        """Split the original into (method, voice, background); (…, None, None) means voice-only file."""
        if not self._has_background(clip["original"]):
            return "voice_only", None, None
        folder = self.packs_root(slug).parent / "voice-beds"
        key = f"{_sha256(clip['original'])[:24]}-v{BED_VERSION}"
        for method in ("languages", "center"):
            voice, bed = (folder / f"{key}-{method}-{kind}.flac" for kind in ("voz", "fundo"))
            if voice.is_file() and bed.is_file():
                return method, voice, bed
        rate, channels = info["sample_rate"], info["channels"]
        original = voice_separation.decode(clip["original"], rate, channels)
        versions = []
        for relative in voice_separation.sibling_versions(clip["relative"], root):
            saved = root / BACKUP_DIR / relative
            try:
                versions.append(voice_separation.decode(saved if saved.is_file() else root / relative, rate, channels))
            except ValueError:
                continue
        found = voice_separation.recover_background(original, versions)
        method, background = ("languages", found[0]) if found else (
            "center", voice_separation.remove_center_voice(original, rate))
        if background is None:
            return "not_separated", None, None
        folder.mkdir(parents=True, exist_ok=True)
        voice, bed = (folder / f"{key}-{method}-{kind}.flac" for kind in ("voz", "fundo"))
        for path, audio in ((bed, background), (voice, original - background)):
            temporary = path.with_name(f"{path.stem}.{uuid.uuid4().hex[:8]}.tmp.flac")
            voice_separation.write_audio(temporary, audio, rate)
            temporary.replace(path)
        return method, voice, bed

    def _render_clip(self, clip: dict, mix: dict, destination: Path, root: Path, slug: str) -> dict:
        info = _probe(clip["original"])
        method, voice_path, bed_path = self._separate(clip, root, slug, info)
        rate, channels = info["sample_rate"], info["channels"]
        layout = "mono" if channels == 1 else "stereo"
        cues = clip["cues"]
        dub_gain = max(0.0, mix["gain_percent"] / 100) * (1.0 if mix["mode"] == "auto" else mix["balance"] / 100)
        original_gain = 1.0 if mix["mode"] == "auto" else max(0.0, 1 - mix["balance"] / 100)
        inputs = ["-i", str(voice_path or clip["original"])]
        filters, labels, windows = [], [], []
        for index, cue in enumerate(cues):
            inputs += ["-i", str(cue["take_path"])]
            next_start = cues[index + 1]["start_ms"] if index + 1 < len(cues) else None
            available = (next_start - cue["start_ms"]) if next_start else None
            duration = cue["duration_ms"] or int(_probe(cue["take_path"])["duration"] * 1000)
            tempo = 1.0
            if available and duration > available:
                tempo = min(MAX_SPEEDUP, duration / available)
            played = int(duration / tempo)
            # Only the stretch where the dub is actually speaking (plus a short tail) touches the original.
            # With the voice separated, the whole original line can go without touching music and effects.
            stop = cue["start_ms"] + played + 150
            windows.append((cue["start_ms"] / 1000, (max(stop, cue["end_ms"]) if bed_path else stop) / 1000))
            chain = f"[{index + 1}:a]aresample={rate},aformat=channel_layouts={layout}"
            if tempo > 1.0:
                chain += f",atempo={tempo:.4f}"
            chain += f",adelay={cue['start_ms']}:all=1,volume={dub_gain:.4f}[d{index}]"
            filters.append(chain)
            labels.append(f"[d{index}]")
        filters.append(f"{''.join(labels)}amix=inputs={len(labels)}:normalize=0:dropout_transition=0[dub]")
        filters.append("[dub]asplit=2[dubmix][dubsc]")
        base = f"[0:a]aresample={rate},aformat=channel_layouts={layout}"
        if mix["mode"] == "auto":
            # Duck the original voice only while the dub is audible.
            filters.append(f"{base}[orig]")
            # The compressor stops with its shorter input, so the dub is padded to the full clip.
            filters.append(f"[dubsc]apad=whole_dur={info['duration'] + 1:.3f}[dubkey]")
            filters.append("[orig][dubkey]sidechaincompress=threshold=0.015:ratio=14:attack=15:release=350:makeup=1[origduck]")
        else:
            # Smooth 120 ms ramps around each dubbed window avoid clicks in clips with music or ambience.
            ramp = 0.12
            weights = [f"min(1,max(0,(t-{start - ramp:.3f})/{ramp}))*min(1,max(0,({end + ramp:.3f}-t)/{ramp}))"
                       for start, end in windows]
            weight = weights[0]
            for item in weights[1:]:
                weight = f"max({weight},{item})"
            filters.append(f"{base},volume='1-{1 - original_gain:.4f}*({weight})':eval=frame[origduck]")
            filters.append("[dubsc]anullsink")
        bed = ""
        if bed_path:
            inputs += ["-i", str(bed_path)]
            filters.append(f"[{len(cues) + 1}:a]aresample={rate},aformat=channel_layouts={layout}[bed]")
            bed = "[bed]"
        filters.append(f"[origduck]{bed}[dubmix]amix=inputs={3 if bed else 2}:normalize=0:duration=longest,"
                       "alimiter=limit=0.97:level=0:latency=1[out]")
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_name(destination.stem + f".{uuid.uuid4().hex[:8]}.tmp.ogg")
        _run(["ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-y", *inputs,
              "-filter_complex", ";".join(filters), "-map", "[out]", "-c:a", "libvorbis", "-q:a", "5",
              "-ar", str(rate), "-ac", str(channels), str(temporary)], timeout=900)
        temporary.replace(destination)
        return {"sample_rate": rate, "channels": channels, "lines": len(cues),
                "has_background": method != "voice_only", "voice_separation": method}

    @staticmethod
    def _has_background(path: Path) -> bool:
        """True when the clip is not voice-only (music or ambience keeps playing between lines)."""
        result = subprocess.run(["ffmpeg", "-hide_banner", "-nostats", "-i", str(path), "-af",
                                 "silencedetect=n=-45dB:d=0.4", "-f", "null", "-"],
                                capture_output=True, text=True, timeout=300,
                                creationflags=CREATE_NO_WINDOW if hasattr(subprocess, "CREATE_NO_WINDOW") else 0)
        silences = re.findall(r"silence_duration: ([0-9.]+)", result.stderr or "")
        total = sum(float(item) for item in silences)
        duration = _probe(path)["duration"] or 1
        return total / duration < 0.15

    def build(self, project_id: str) -> dict:
        context = self._context(project_id)
        if not context["clips"]:
            raise VoicePackError("no_approved_takes",
                                 "Nenhuma fala aprovada ligada a um arquivo de voz do jogo. Aprove takes na Dublagem.", 409)
        slug = context["project"]["slug"]
        pack_id = f"{datetime.now().strftime('%Y%m%d-%H%M%S')}"
        root = self.packs_root(slug) / pack_id
        files_root = root / "arquivos"
        files = []
        for clip in context["clips"]:
            destination = files_root / clip["relative"]
            rendered = self._render_clip(clip, context["mix"], destination,
                                         Path(context["profile"]["install_root"]), slug)
            files.append({"path": clip["relative"], "sha256": _sha256(destination),
                          "original_sha256": _sha256(clip["original"]), "size_bytes": destination.stat().st_size,
                          **rendered, "takes": [cue["take_id"] for cue in clip["cues"]]})
        manifest = {
            "format": PACK_FORMAT, "pack_id": pack_id, "created_at": _now(),
            "game": {"title": context["project"]["game_title"], "project_slug": slug,
                     "engine": context["profile"]["engine"], "default_install_root": context["profile"]["install_root"]},
            "language": context["profile"]["language"] or context["project"]["dub_language"],
            "mix": context["mix"], "backup_folder": BACKUP_DIR,
            "files": files, "lines": sum(item["lines"] for item in files),
        }
        (root / "manifest.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2), encoding="utf-8")
        self._write_scripts(root, manifest)
        zip_path = root.with_suffix(".zip")
        with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as archive:
            for path in sorted(root.rglob("*")):
                if path.is_file():
                    archive.write(path, Path(f"DubSync-{slug}-{pack_id}") / path.relative_to(root))
        latest = {"not_separated": [item["path"] for item in files if item["voice_separation"] == "not_separated"],
                  "approximate": [item["path"] for item in files if item["voice_separation"] == "center"],
                  "pack_id": pack_id, "directory": str(root), "zip": str(zip_path), "files": len(files),
                  "lines": manifest["lines"], "created_at": manifest["created_at"], "mix": context["mix"]}
        latest["repository"] = str(self._export_repository(context, manifest, zip_path))
        (self.packs_root(slug) / "latest.json").write_text(json.dumps(latest, ensure_ascii=False, indent=2), encoding="utf-8")
        return {**latest, "status": self.status(project_id)}

    def _export_repository(self, context: dict, manifest: dict, zip_path: Path) -> Path:
        """Keep a folder ready to publish (catalog.json + packs) for the plugin manager."""
        repository = self.data_root / "repositorio-dublagens"
        packs = repository / "packs"
        packs.mkdir(parents=True, exist_ok=True)
        catalog_path = repository / "catalog.json"
        try:
            catalog = json.loads(catalog_path.read_text(encoding="utf-8"))
            dubs = [item for item in catalog.get("dubs", []) if isinstance(item, dict)]
        except (OSError, ValueError, AttributeError):
            catalog, dubs = {}, []
        root = Path(context["profile"]["install_root"])
        steam = detect._steam_manifest_for(root) or {}
        game_root = detect._steam_root_of(root) or root
        subfolder = root.relative_to(game_root).as_posix() if root != game_root else ""
        identifier = dub_id(context["project"]["slug"], manifest["language"])
        name = f"{identifier}-{manifest['pack_id']}.zip"
        target = packs / name
        try:
            os.link(zip_path, target)  # same bytes, no extra disk space
        except OSError:
            shutil.copy2(zip_path, target)
        entry = {
            "id": identifier, "title": context["project"]["name"] or manifest["game"]["title"],
            "language": manifest["language"], "version": manifest["pack_id"], "created_at": manifest["created_at"],
            "lines": manifest["lines"], "files": len(manifest["files"]), "size_bytes": target.stat().st_size,
            "sha256": _sha256(target), "url": f"packs/{name}",
            "game": {"title": steam.get("name") or manifest["game"]["title"], "steam_app_id": steam.get("appid"),
                     "epic_app_name": None, "folders": [game_root.name], "subfolder": subfolder},
        }
        dubs = sorted([item for item in dubs if item.get("id") != identifier] + [entry], key=lambda item: str(item.get("id")))
        temporary = catalog_path.with_suffix(".tmp")
        temporary.write_text(json.dumps({"format": CATALOG_FORMAT, "name": catalog.get("name") or "Dublagens DubSync", "dubs": dubs},
                                        ensure_ascii=False, indent=2), encoding="utf-8")
        temporary.replace(catalog_path)
        # Superseded packs of this same dub are generated copies; the build folder still has them.
        for old in packs.glob(f"{identifier}-*.zip"):
            if old.name != name and re.fullmatch(r"\d{8}-\d{6}", old.stem[len(identifier) + 1:]):
                old.unlink(missing_ok=True)
        return repository

    @staticmethod
    def _write_scripts(root: Path, manifest: dict) -> None:
        install = r'''# DubSync - instala a dublagem nos arquivos de voz do jogo, guardando os originais.
param([string]$GameRoot = "")
$ErrorActionPreference = "Stop"
$pack = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifest = Get-Content -Raw -Encoding UTF8 (Join-Path $pack "manifest.json") | ConvertFrom-Json
if (-not $GameRoot) { $GameRoot = $manifest.game.default_install_root }
if (-not (Test-Path -LiteralPath $GameRoot)) {
  Add-Type -AssemblyName System.Windows.Forms
  $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
  $dialog.Description = "Escolha a pasta do jogo " + $manifest.game.title
  if ($dialog.ShowDialog() -ne "OK") { Write-Host "Cancelado."; exit 1 }
  $GameRoot = $dialog.SelectedPath
}
$backup = Join-Path $GameRoot $manifest.backup_folder
New-Item -ItemType Directory -Force -Path $backup | Out-Null
$installed = 0
foreach ($file in $manifest.files) {
  $target = Join-Path $GameRoot ($file.path -replace "/", "\")
  $saved = Join-Path $backup ($file.path -replace "/", "\")
  if (-not (Test-Path -LiteralPath $target)) { Write-Warning "Não encontrado no jogo: $($file.path)"; continue }
  if (-not (Test-Path -LiteralPath $saved)) {
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash.ToLower()
    if ($hash -ne $file.original_sha256) { Write-Warning "O original mudou (atualização do jogo?): $($file.path). Pulando."; continue }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $saved) | Out-Null
    Copy-Item -LiteralPath $target -Destination $saved
  }
  Copy-Item -LiteralPath (Join-Path $pack ("arquivos\" + ($file.path -replace "/", "\"))) -Destination $target -Force
  $installed++
}
@{ pack_id = $manifest.pack_id; installed_at = (Get-Date).ToString("o"); files = $installed } |
  ConvertTo-Json | Set-Content -Encoding UTF8 (Join-Path $backup "dubsync-instalado.json")
Write-Host "Dublagem instalada: $installed arquivo(s). Originais guardados em $backup"
'''
        restore = r'''# DubSync - devolve os arquivos de voz originais do jogo.
param([string]$GameRoot = "")
$ErrorActionPreference = "Stop"
$pack = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifest = Get-Content -Raw -Encoding UTF8 (Join-Path $pack "manifest.json") | ConvertFrom-Json
if (-not $GameRoot) { $GameRoot = $manifest.game.default_install_root }
$backup = Join-Path $GameRoot $manifest.backup_folder
if (-not (Test-Path -LiteralPath $backup)) { Write-Host "Nenhum original guardado em $backup."; exit 0 }
$restored = 0
Get-ChildItem -LiteralPath $backup -Recurse -File | Where-Object { $_.Name -ne "dubsync-instalado.json" } | ForEach-Object {
  $relative = $_.FullName.Substring($backup.Length).TrimStart("\")
  Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $GameRoot $relative) -Force
  $restored++
}
Remove-Item -LiteralPath (Join-Path $backup "dubsync-instalado.json") -ErrorAction SilentlyContinue
Write-Host "Originais restaurados: $restored arquivo(s)."
'''
        (root / "instalar.ps1").write_text(install, encoding="utf-8-sig")
        (root / "restaurar.ps1").write_text(restore, encoding="utf-8-sig")
        for name, script in (("Instalar dublagem.bat", "instalar.ps1"), ("Restaurar originais.bat", "restaurar.ps1")):
            (root / name).write_text(f'@echo off\r\npowershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0{script}"\r\npause\r\n',
                                     encoding="ascii")
        (root / "LEIA-ME.txt").write_text(
            f"Dublagem DubSync - {manifest['game']['title']} ({manifest['language']})\r\n\r\n"
            f"{manifest['lines']} fala(s) em {len(manifest['files'])} arquivo(s) de voz.\r\n"
            "1. Dê dois cliques em 'Instalar dublagem.bat'. Os originais ficam em "
            f"{BACKUP_DIR} dentro da pasta do jogo.\r\n"
            "2. Para voltar ao áudio original, use 'Restaurar originais.bat'.\r\n", encoding="utf-8-sig")

    # ---------------- install / restore ----------------

    def _latest(self, slug: str) -> dict | None:
        path = self.packs_root(slug) / "latest.json"
        try:
            return json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None

    def status(self, project_id: str) -> dict:
        with self.store.Session() as db:
            project = db.get(DubbingProject, project_id)
            profile = db.scalar(select(GameProfile).where(GameProfile.project_id == project_id,
                                                          GameProfile.profile_key == "primary"))
        if project is None:
            raise VoicePackError("project_not_found", "Projeto não encontrado.", 404)
        latest = self._latest(project.slug)
        installed = None
        if profile and profile.install_root:
            state = _read_state(Path(profile.install_root))
            if isinstance(state.get("dubs"), dict):
                dub = state["dubs"].get(dub_id(project.slug, profile.language or project.dub_language))
                if dub:
                    installed = {"pack_id": dub.get("version"), "installed_at": dub.get("installed_at"), "files": dub.get("files", 0)}
            elif state:
                installed = state
        try:
            pending = sum(len(clip["cues"]) for clip in self._context(project_id)["clips"])
        except VoicePackError:
            pending = 0
        return {"latest": latest, "installed": installed, "approved_linked_lines": pending}

    def install(self, project_id: str) -> dict:
        context = self._context(project_id)
        latest = self._latest(context["project"]["slug"])
        if not latest:
            raise VoicePackError("no_pack", "Gere o pacote de vozes antes de instalar.", 409)
        pack = Path(latest["directory"])
        manifest = json.loads((pack / "manifest.json").read_text(encoding="utf-8"))
        root = Path(context["profile"]["install_root"])
        backup = root / BACKUP_DIR
        installed, skipped, hashes = 0, [], {}
        for item in manifest["files"]:
            target = root / item["path"]
            saved = backup / item["path"]
            if not target.is_file():
                skipped.append(f"{item['path']}: não existe no jogo")
                continue
            if not saved.is_file():
                if _sha256(target) != item["original_sha256"]:
                    skipped.append(f"{item['path']}: o original mudou (atualização do jogo?)")
                    continue
                saved.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(target, saved)
            shutil.copy2(pack / "arquivos" / item["path"], target)
            hashes[item["path"]] = item["sha256"]
            installed += 1
        summary = {"installed_at": _now(), "files": installed}
        state = _read_state(root)
        dubs = state["dubs"] if isinstance(state.get("dubs"), dict) else {}
        dubs[dub_id(context["project"]["slug"], manifest["language"])] = {"version": manifest["pack_id"], **summary, "hashes": hashes}
        state = {"pack_id": manifest["pack_id"], **summary, "dubs": dubs}
        backup.mkdir(parents=True, exist_ok=True)
        (backup / STATE_FILE).write_text(json.dumps(state, ensure_ascii=False), encoding="utf-8")
        return {"installed": installed, "skipped": skipped, "backup": str(backup), "status": self.status(project_id)}

    def restore(self, project_id: str) -> dict:
        context = self._context(project_id)
        root = Path(context["profile"]["install_root"])
        backup = root / BACKUP_DIR
        restored = 0
        if backup.is_dir():
            for saved in backup.rglob("*"):
                if saved.is_file() and saved.name != STATE_FILE:
                    target = root / saved.relative_to(backup)
                    target.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(saved, target)
                    restored += 1
            (backup / STATE_FILE).unlink(missing_ok=True)
        return {"restored": restored, "backup": str(backup), "status": self.status(project_id)}

    def zip_path(self, project_id: str) -> Path:
        with self.store.Session() as db:
            project = db.get(DubbingProject, project_id)
        latest = self._latest(project.slug) if project else None
        if not latest or not Path(latest["zip"]).is_file():
            raise VoicePackError("no_pack", "Gere o pacote de vozes primeiro.", 404)
        return Path(latest["zip"])
