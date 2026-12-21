from __future__ import annotations

import argparse
import ctypes
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path, PurePosixPath


APP_ROOT = Path(__file__).resolve().parents[1]
DATA_ROOT = APP_ROOT / ".data"
DATABASE_PATH = DATA_ROOT / "dubsync.sqlite3"
RUNTIME_ROOT = DATA_ROOT / "projects" / "replaced" / "runtime"
TAKE_AUDIO_ROOT = DATA_ROOT / "projects" / "replaced" / "dubbing" / "audio"
LOG_ROOT = DATA_ROOT / "logs"
STATUS_PATH = LOG_ROOT / "media-maintenance-status.json"
LOG_PATH = LOG_ROOT / "media-maintenance.log"
MANIFEST_PATH = LOG_ROOT / "media-maintenance-manifest.jsonl"
PAUSE_PATH = LOG_ROOT / "media-maintenance.pause"
STOP_PATH = LOG_ROOT / "media-maintenance.stop"
PID_PATH = LOG_ROOT / "media-maintenance.pid"
LOCK_PATH = LOG_ROOT / "media-maintenance.lock"

IDLE_PRIORITY_CLASS = 0x00000040
CREATE_NO_WINDOW = 0x08000000
DETACHED_PROCESS = 0x00000008
PROCESS_SET_INFORMATION = 0x0200


def _now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def _write_status(state: dict) -> None:
    LOG_ROOT.mkdir(parents=True, exist_ok=True)
    temporary = STATUS_PATH.with_suffix(".tmp")
    temporary.write_text(json.dumps(state, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(temporary, STATUS_PATH)


def _log(message: str) -> None:
    LOG_ROOT.mkdir(parents=True, exist_ok=True)
    line = f"{_now()} {message}"
    with LOG_PATH.open("a", encoding="utf-8") as stream:
        stream.write(line + "\n")
    print(line, flush=True)


def _manifest(event: dict) -> None:
    LOG_ROOT.mkdir(parents=True, exist_ok=True)
    with MANIFEST_PATH.open("a", encoding="utf-8") as stream:
        stream.write(json.dumps({"at": _now(), **event}, ensure_ascii=False) + "\n")


def _set_priority_idle() -> None:
    if os.name != "nt":
        return
    try:
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(PROCESS_SET_INFORMATION, False, os.getpid())
        if handle:
            kernel32.SetPriorityClass(handle, IDLE_PRIORITY_CLASS)
            kernel32.CloseHandle(handle)
    except Exception:
        pass


def _worker_running() -> bool:
    try:
        pid = int(PID_PATH.read_text(encoding="ascii").strip())
        if pid <= 0:
            return False
        os.kill(pid, 0)
        return True
    except (OSError, ValueError):
        return False


def start_detached() -> int:
    LOG_ROOT.mkdir(parents=True, exist_ok=True)
    lock_is_fresh = LOCK_PATH.exists() and time.time() - LOCK_PATH.stat().st_mtime < 30
    if _worker_running() or lock_is_fresh:
        pid = PID_PATH.read_text(encoding="ascii").strip() if PID_PATH.exists() else "iniciando"
        print(f"Manutenção já está em execução. PID {pid}.")
        return 0
    LOCK_PATH.unlink(missing_ok=True)
    PAUSE_PATH.unlink(missing_ok=True)
    STOP_PATH.unlink(missing_ok=True)
    flags = DETACHED_PROCESS | CREATE_NO_WINDOW | IDLE_PRIORITY_CLASS if os.name == "nt" else 0
    with LOG_PATH.open("ab") as output:
        child = subprocess.Popen(
            [sys.executable, str(Path(__file__).resolve()), "--worker"],
            cwd=APP_ROOT,
            stdin=subprocess.DEVNULL,
            stdout=output,
            stderr=subprocess.STDOUT,
            creationflags=flags,
            close_fds=True,
        )
    print(f"Manutenção iniciada em segundo plano. PID {child.pid}.")
    print(f"Status: {STATUS_PATH}")
    print(f"Log: {LOG_PATH}")
    return 0


def _backup_database() -> Path:
    backup_dir = DATA_ROOT / "backups"
    backup_dir.mkdir(parents=True, exist_ok=True)
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    destination = backup_dir / f"dubsync-before-media-maintenance-{stamp}.sqlite3"
    source_connection = sqlite3.connect(DATABASE_PATH, timeout=30)
    backup_connection = sqlite3.connect(destination)
    try:
        source_connection.backup(backup_connection)
    finally:
        backup_connection.close()
        source_connection.close()
    return destination


def _db_connect(readonly: bool = False) -> sqlite3.Connection:
    if readonly:
        connection = sqlite3.connect(f"file:{DATABASE_PATH.as_posix()}?mode=ro", uri=True, timeout=30)
    else:
        connection = sqlite3.connect(DATABASE_PATH, timeout=30)
    connection.row_factory = sqlite3.Row
    connection.execute("PRAGMA busy_timeout=30000")
    return connection


def _inside_data_root(relative: str) -> Path | None:
    value = str(relative or "").strip()
    if not value or "\\" in value or ":" in value:
        return None
    candidate = PurePosixPath(value)
    if candidate.is_absolute() or any(part in {"", ".", ".."} for part in candidate.parts):
        return None
    root = DATA_ROOT.resolve()
    path = (root / Path(*candidate.parts)).resolve(strict=False)
    return path if path.is_relative_to(root) else None


def _active_package_ids(connection: sqlite3.Connection) -> set[str]:
    active: set[str] = set()
    rows = connection.execute(
        "SELECT install_root FROM game_profiles WHERE project_id = ? AND install_root IS NOT NULL",
        ("replaced",),
    ).fetchall()
    for row in rows:
        install_root = Path(str(row["install_root"] or ""))
        pointer = install_root / "BepInEx" / "plugins" / "DubSync.ReplacedProbe" / "active-package.json"
        try:
            payload = json.loads(pointer.read_text(encoding="utf-8-sig"))
            package_id = str(payload.get("directory") or "").strip()
            if package_id.startswith("PKG_"):
                active.add(package_id)
        except (OSError, ValueError, json.JSONDecodeError):
            continue
    return active


def _package_plan(connection: sqlite3.Connection) -> dict:
    rows = connection.execute(
        """SELECT rp.package_id, rp.package_version, rp.package_path, rp.status,
                  rp.created_at, rp.game_profile_id
           FROM runtime_packages rp
           JOIN game_profiles gp ON gp.game_profile_id = rp.game_profile_id
           WHERE gp.project_id = ? AND rp.package_path LIKE ?
           ORDER BY rp.created_at DESC""",
        ("replaced", "projects/replaced/runtime/%"),
    ).fetchall()
    package_rows = [dict(row) for row in rows]
    if not package_rows:
        raise RuntimeError("O banco não contém pacotes de runtime do projeto REPLACED.")

    latest_ids: set[str] = set()
    latest_per_profile: dict[str, int] = {}
    for row in package_rows:
        profile_id = str(row["game_profile_id"])
        position = latest_per_profile.get(profile_id, 0)
        if position < 2:
            latest_ids.add(str(row["package_id"]))
            latest_per_profile[profile_id] = position + 1

    test_ids = {
        str(row[0]) for row in connection.execute(
            "SELECT DISTINCT package_id FROM runtime_test_runs WHERE package_id IS NOT NULL"
        ).fetchall()
    }
    active_ids = _active_package_ids(connection)
    protected_ids = latest_ids | test_ids | active_ids
    for row in package_rows:
        if not str(row["package_version"]).lower().startswith("auto-"):
            protected_ids.add(str(row["package_id"]))

    delete_rows = [
        row for row in package_rows
        if str(row["package_version"]).lower().startswith("auto-")
        and str(row["package_id"]) not in protected_ids
    ]
    path_to_id = {str(row["package_path"]): str(row["package_id"]) for row in package_rows}
    known_bases = {
        Path(str(row["package_path"])).stem for row in package_rows
    }
    protected_bases = {
        Path(str(row["package_path"])).stem for row in package_rows
        if str(row["package_id"]) in protected_ids
    }

    zip_candidates = []
    for row in delete_rows:
        path = _inside_data_root(str(row["package_path"]))
        if path and path.parent.resolve() == RUNTIME_ROOT.resolve() and path.is_file() and not path.is_symlink():
            zip_candidates.append({
                "package_id": str(row["package_id"]), "package_version": str(row["package_version"]),
                "path": path, "relative_path": path.relative_to(DATA_ROOT).as_posix(),
                "bytes": path.stat().st_size, "status": str(row["status"]),
            })

    orphan_zips = []
    if RUNTIME_ROOT.is_dir():
        for path in RUNTIME_ROOT.glob("package_auto-*.zip"):
            if path.stem in known_bases or path.stem in protected_bases or path.is_symlink():
                continue
            try:
                if path.resolve().parent == RUNTIME_ROOT.resolve() and path.is_file():
                    orphan_zips.append({
                        "path": path, "relative_path": path.relative_to(DATA_ROOT).as_posix(),
                        "bytes": path.stat().st_size,
                    })
            except OSError:
                continue

    return {
        "rows": package_rows,
        "delete_rows": delete_rows,
        "zip_candidates": zip_candidates,
        "orphan_zips": orphan_zips,
        "protected_ids": sorted(protected_ids),
        "protected_bases": protected_bases,
        "path_to_id": path_to_id,
    }


def _pause_or_stop(state: dict) -> bool:
    while PAUSE_PATH.exists() and not STOP_PATH.exists():
        state["state"] = "paused"
        state["updated_at"] = _now()
        _write_status(state)
        time.sleep(5)
    return STOP_PATH.exists()


def _wait_for_dubbing_pause(state: dict) -> bool:
    while not STOP_PATH.exists():
        try:
            with _db_connect(readonly=True) as connection:
                active = connection.execute(
                    "SELECT COUNT(*) FROM tts_jobs WHERE status = 'generating'"
                ).fetchone()[0]
        except sqlite3.Error:
            active = 1
        if active == 0 and (DATA_ROOT / ".omnivoice-stopped").exists():
            return False
        state["state"] = "waiting"
        state["phase"] = "aguardando_pausa_da_dublagem"
        state["active_tts_jobs"] = int(active)
        state["updated_at"] = _now()
        _write_status(state)
        time.sleep(10)
    return True


def _delete_old_packages(plan: dict, state: dict) -> None:
    zip_candidates = list(plan["zip_candidates"])
    orphan_zips = list(plan["orphan_zips"])
    total = len(zip_candidates) + len(orphan_zips)
    state.update({"phase": "limpando_zips_antigos", "archive_total": total,
                  "archive_processed": 0, "archive_removed": 0,
                  "archive_bytes_removed": 0, "state": "running"})
    if not total:
        return

    for item in zip_candidates:
        if _pause_or_stop(state):
            return
        path: Path = item["path"]
        _manifest({"action": "remove_runtime_zip", "relative_path": item["relative_path"],
                   "package_id": item["package_id"], "package_version": item["package_version"],
                   "bytes": item["bytes"], "reason": "old automatic package; latest, active, tests and named releases retained"})
        try:
            path.unlink(missing_ok=True)
            if item["status"] == "ready":
                with _db_connect() as connection:
                    connection.execute("BEGIN IMMEDIATE")
                    connection.execute(
                        "UPDATE runtime_packages SET status = 'stale' WHERE package_id = ? AND status = 'ready'",
                        (item["package_id"],),
                    )
                    connection.commit()
            state["archive_removed"] += 1
            state["archive_bytes_removed"] += int(item["bytes"])
            _log(f"ZIP removido: {item['relative_path']}")
        except OSError as error:
            state.setdefault("errors", []).append(f"{item['relative_path']}: {error}")
            _log(f"Falha ao remover ZIP {item['relative_path']}: {error}")
        state["archive_processed"] += 1
        state["updated_at"] = _now()
        _write_status(state)

    for item in orphan_zips:
        if _pause_or_stop(state):
            return
        path: Path = item["path"]
        _manifest({"action": "remove_orphan_runtime_zip", "relative_path": item["relative_path"],
                   "bytes": item["bytes"], "reason": "no runtime_packages row; not downloadable by the project"})
        try:
            path.unlink(missing_ok=True)
            state["archive_removed"] += 1
            state["archive_bytes_removed"] += int(item["bytes"])
            _log(f"ZIP órfão removido: {item['relative_path']}")
        except OSError as error:
            state.setdefault("errors", []).append(f"{item['relative_path']}: {error}")
            _log(f"Falha ao remover ZIP órfão {item['relative_path']}: {error}")
        state["archive_processed"] += 1
        state["updated_at"] = _now()
        _write_status(state)


def _directory_candidates(plan: dict) -> list[Path]:
    if not RUNTIME_ROOT.is_dir():
        return []
    known_bases = {Path(str(row["package_path"])).stem for row in plan["rows"]}
    orphan_bases = {item["path"].stem for item in plan["orphan_zips"]}
    candidates: list[Path] = []
    root = RUNTIME_ROOT.resolve()
    for path in RUNTIME_ROOT.iterdir():
        if not path.is_dir() or path.is_symlink() or path.name.endswith(".tmp"):
            continue
        try:
            resolved = path.resolve(strict=True)
            if resolved.parent != root:
                continue
            if path.name in known_bases or path.name in orphan_bases:
                candidates.append(path)
        except OSError:
            continue
    return candidates


def _remove_extracted_directories(plan: dict, state: dict) -> None:
    candidates = _directory_candidates(plan)
    state.update({"phase": "removendo_pacotes_extraidos", "directory_total": len(candidates),
                  "directory_processed": 0, "directory_removed": 0, "state": "running"})
    root = RUNTIME_ROOT.resolve()
    for path in candidates:
        if _pause_or_stop(state):
            return
        try:
            resolved = path.resolve(strict=True)
            if resolved.parent != root or not resolved.is_dir() or resolved.is_symlink():
                state.setdefault("errors", []).append(f"Pasta fora da raiz segura: {path}")
                continue
            sibling_zip = path.with_suffix(".zip")
            package_base = path.name
            package_path_row = next((row for row in plan["rows"]
                                     if Path(str(row["package_path"])).stem == package_base), None)
            # A package tree is disposable when its ZIP is preserved or its DB row
            # is in the explicit old-archive cleanup plan.
            zip_is_safe = sibling_zip.is_file() or package_path_row is not None or package_base in {
                item["path"].stem for item in plan["orphan_zips"]
            }
            if not zip_is_safe:
                continue
            _manifest({"action": "remove_extracted_runtime_directory",
                       "relative_path": path.relative_to(DATA_ROOT).as_posix(),
                       "zip_preserved": sibling_zip.is_file(),
                       "reason": "derived build tree; downloadable ZIP or retained DB record is the source of truth"})
            shutil.rmtree(path)
            state["directory_removed"] += 1
            _log(f"Pasta extraída removida: {path.relative_to(DATA_ROOT).as_posix()}")
        except OSError as error:
            state.setdefault("errors", []).append(f"{path}: {error}")
            _log(f"Falha ao remover pasta {path}: {error}")
        finally:
            state["directory_processed"] += 1
            state["updated_at"] = _now()
            _write_status(state)


def _probe_audio(path: Path) -> dict:
    result = subprocess.run(
        ["ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries",
         "stream=codec_name,sample_rate,channels:format=duration,size", "-of", "json", str(path)],
        check=True, capture_output=True, text=True, timeout=60,
    )
    payload = json.loads(result.stdout or "{}")
    streams = payload.get("streams") or []
    if not streams:
        raise RuntimeError("arquivo sem faixa de áudio")
    return {"stream": streams[0], "format": payload.get("format") or {}}


def _encode_flac(source: Path, destination: Path) -> None:
    subprocess.run(
        ["ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-i", str(source),
         "-map", "0:a:0", "-vn", "-c:a", "flac", "-compression_level", "8", "-f", "flac", str(destination)],
        check=True, capture_output=True, text=True, timeout=180,
        creationflags=(CREATE_NO_WINDOW | IDLE_PRIORITY_CLASS) if os.name == "nt" else 0,
    )
    source_info = _probe_audio(source)
    target_info = _probe_audio(destination)
    if target_info["stream"].get("codec_name") != "flac":
        raise RuntimeError("o arquivo de saída não é FLAC")
    for field in ("sample_rate", "channels"):
        if str(source_info["stream"].get(field)) != str(target_info["stream"].get(field)):
            raise RuntimeError(f"o FLAC alterou {field}")
    source_duration = float(source_info["format"].get("duration") or 0)
    target_duration = float(target_info["format"].get("duration") or 0)
    if source_duration <= 0 or abs(source_duration - target_duration) > 0.02:
        raise RuntimeError("a duração do FLAC difere do WAV original")
    subprocess.run(
        ["ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-i", str(destination),
         "-map", "0:a:0", "-f", "null", "-"],
        check=True, capture_output=True, text=True, timeout=180,
        creationflags=(CREATE_NO_WINDOW | IDLE_PRIORITY_CLASS) if os.name == "nt" else 0,
    )


def _audio_rows(connection: sqlite3.Connection) -> list[dict]:
    rows = connection.execute(
        "SELECT take_id, audio_master_path FROM audio_takes WHERE audio_master_path IS NOT NULL"
    ).fetchall()
    prefix = "projects/replaced/dubbing/audio/"
    return [dict(row) for row in rows
            if str(row["audio_master_path"]).replace("\\", "/").startswith(prefix)
            and str(row["audio_master_path"]).lower().endswith(".wav")]


def _compress_master_audio(state: dict) -> None:
    with _db_connect(readonly=True) as connection:
        rows = _audio_rows(connection)
    state.update({"phase": "comprimindo_masters_sem_perda", "audio_total": len(rows),
                  "audio_processed": 0, "audio_compressed": 0, "audio_kept_wav": 0,
                  "audio_bytes_saved": 0, "state": "running"})
    source_root = TAKE_AUDIO_ROOT.resolve()
    connection = _db_connect()
    try:
        for item in rows:
            if _pause_or_stop(state):
                return
            if _wait_for_dubbing_pause(state):
                return
            relative = str(item["audio_master_path"]).replace("\\", "/")
            source = _inside_data_root(relative)
            if not source or not source.is_file() or source.is_symlink():
                state.setdefault("errors", []).append(f"WAV master ausente ou inválido: {relative}")
                state["audio_processed"] += 1
                _write_status(state)
                continue
            if not source.resolve().is_relative_to(source_root):
                state.setdefault("errors", []).append(f"WAV fora da pasta de takes: {relative}")
                state["audio_processed"] += 1
                _write_status(state)
                continue

            destination = source.with_suffix(".flac")
            temporary = source.with_name(f"{source.stem}.compressing.flac")
            original_bytes = source.stat().st_size
            try:
                _encode_flac(source, temporary)
                compressed_bytes = temporary.stat().st_size
                if compressed_bytes >= original_bytes:
                    temporary.unlink(missing_ok=True)
                    state["audio_kept_wav"] += 1
                    _manifest({"action": "kept_wav", "relative_path": relative,
                               "source_bytes": original_bytes, "reason": "FLAC was not smaller"})
                else:
                    os.replace(temporary, destination)
                    new_relative = destination.relative_to(DATA_ROOT).as_posix()
                    connection.execute("BEGIN IMMEDIATE")
                    cursor = connection.execute(
                        "UPDATE audio_takes SET audio_master_path = ? WHERE take_id = ? AND audio_master_path = ?",
                        (new_relative, item["take_id"], item["audio_master_path"]),
                    )
                    if cursor.rowcount != 1:
                        connection.rollback()
                        destination.unlink(missing_ok=True)
                        raise RuntimeError("o caminho do take mudou durante a conversão; WAV mantido")
                    connection.commit()
                    source.unlink(missing_ok=True)
                    state["audio_compressed"] += 1
                    state["audio_bytes_saved"] += original_bytes - compressed_bytes
                    _manifest({"action": "converted_wav_to_flac", "take_id": item["take_id"],
                               "old_path": relative, "new_path": new_relative,
                               "source_bytes": original_bytes, "flac_bytes": compressed_bytes,
                               "lossless": True})
                    _log(f"Master convertido sem perda: {relative} -> {new_relative}")
            except Exception as error:
                temporary.unlink(missing_ok=True)
                state.setdefault("errors", []).append(f"{relative}: {type(error).__name__}: {error}")
                _log(f"Falha na conversão de {relative}; WAV preservado: {error}")
            finally:
                state["audio_processed"] += 1
                state["updated_at"] = _now()
                _write_status(state)
    finally:
        connection.close()


def run_worker() -> int:
    LOG_ROOT.mkdir(parents=True, exist_ok=True)
    try:
        descriptor = os.open(LOCK_PATH, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        os.write(descriptor, str(os.getpid()).encode("ascii"))
        os.close(descriptor)
    except FileExistsError:
        if _worker_running():
            return 0
        LOCK_PATH.unlink(missing_ok=True)
        return run_worker()

    _set_priority_idle()
    PID_PATH.write_text(str(os.getpid()), encoding="ascii")
    free_before = shutil.disk_usage(DATA_ROOT).free
    state = {
        "state": "running", "phase": "preparando", "pid": os.getpid(),
        "started_at": _now(), "updated_at": _now(), "free_bytes_before": free_before,
        "archive_total": 0, "archive_processed": 0, "archive_removed": 0,
        "directory_total": 0, "directory_processed": 0, "directory_removed": 0,
        "audio_total": 0, "audio_processed": 0, "audio_compressed": 0,
        "audio_kept_wav": 0, "audio_bytes_saved": 0, "errors": [],
    }
    _write_status(state)
    _manifest({"action": "run_started", "pid": os.getpid(), "project": "replaced"})
    try:
        if _wait_for_dubbing_pause(state):
            state["state"] = "stopped"
            return 0
        backup_path = _backup_database()
        state["database_backup"] = str(backup_path)
        _log(f"Backup SQLite criado: {backup_path}")
        with _db_connect() as connection:
            plan = _package_plan(connection)
            rows_to_stale = [item for item in plan["zip_candidates"] if item["status"] == "ready"]
            if rows_to_stale:
                connection.execute("BEGIN IMMEDIATE")
                connection.executemany(
                    "UPDATE runtime_packages SET status = 'stale' WHERE package_id = ? AND status = 'ready'",
                    [(item["package_id"],) for item in rows_to_stale],
                )
                connection.commit()
        state["packages_kept"] = len(plan["protected_ids"])
        state["packages_archived"] = len(plan["zip_candidates"])
        state["orphan_archives"] = len(plan["orphan_zips"])
        state["archive_bytes_planned"] = sum(item["bytes"] for item in plan["zip_candidates"] + plan["orphan_zips"])
        _manifest({"action": "cleanup_plan", "packages_kept": state["packages_kept"],
                   "archives_to_remove": state["packages_archived"], "orphan_archives": state["orphan_archives"],
                   "archive_bytes": state["archive_bytes_planned"],
                   "retention": "active game package, latest two, all test-referenced and named packages"})
        _log(f"Plano: {state['packages_archived']} ZIPs antigos e {state['orphan_archives']} órfãos; "
             f"mantidos {state['packages_kept']} pacotes protegidos.")

        _delete_old_packages(plan, state)
        if STOP_PATH.exists():
            state["state"] = "stopped"
            return 0
        _remove_extracted_directories(plan, state)
        if STOP_PATH.exists():
            state["state"] = "stopped"
            return 0
        _compress_master_audio(state)
        state["state"] = "complete" if not state.get("errors") else "complete_with_errors"
        state["phase"] = "concluido"
        state["finished_at"] = _now()
        state["free_bytes_after"] = shutil.disk_usage(DATA_ROOT).free
        state["space_reclaimed_bytes"] = state["free_bytes_after"] - free_before
        state["updated_at"] = _now()
        _manifest({"action": "run_finished", "state": state["state"],
                   "space_reclaimed_bytes": state["space_reclaimed_bytes"],
                   "audio_bytes_saved": state["audio_bytes_saved"],
                   "packages_archives_removed": state["archive_removed"],
                   "directories_removed": state["directory_removed"]})
        _write_status(state)
        _log(f"Manutenção finalizada: {state['space_reclaimed_bytes'] / (1024 ** 3):.2f} GiB liberados.")
        return 0
    except Exception as error:
        state["state"] = "failed"
        state["error"] = f"{type(error).__name__}: {error}"
        state["updated_at"] = _now()
        _write_status(state)
        _log(f"ERRO: {state['error']}")
        return 1
    finally:
        PID_PATH.unlink(missing_ok=True)
        LOCK_PATH.unlink(missing_ok=True)


def show_status() -> int:
    try:
        print(STATUS_PATH.read_text(encoding="utf-8"))
        return 0
    except OSError:
        print("Ainda não há status. Inicie com --start.")
        return 1


def show_plan() -> int:
    if not DATABASE_PATH.is_file() or not RUNTIME_ROOT.is_dir():
        print("Projeto REPLACED ou banco de dados não encontrado.")
        return 1
    with _db_connect(readonly=True) as connection:
        plan = _package_plan(connection)
        audio_count = len(_audio_rows(connection))
    directories = _directory_candidates(plan)
    print(json.dumps({
        "project": "replaced",
        "runtime_root": str(RUNTIME_ROOT.resolve()),
        "registered_packages": len(plan["rows"]),
        "protected_packages": len(plan["protected_ids"]),
        "old_automatic_zips": len(plan["zip_candidates"]),
        "old_automatic_zip_gib": round(sum(item["bytes"] for item in plan["zip_candidates"]) / (1024 ** 3), 2),
        "orphan_automatic_zips": len(plan["orphan_zips"]),
        "orphan_zip_mib": round(sum(item["bytes"] for item in plan["orphan_zips"]) / (1024 ** 2), 2),
        "extracted_directories": len(directories),
        "wav_masters_to_check": audio_count,
        "zip_retention": "active game package, latest two, test-referenced packages, named releases",
    }, ensure_ascii=False, indent=2))
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Limpa pacotes de runtime redundantes e comprime masters sem perda.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--start", action="store_true", help="inicia o trabalho em segundo plano, com prioridade baixa")
    mode.add_argument("--worker", action="store_true", help=argparse.SUPPRESS)
    mode.add_argument("--status", action="store_true", help="mostra o progresso atual")
    mode.add_argument("--plan", action="store_true", help="mostra o que será removido sem alterar arquivos")
    mode.add_argument("--pause", action="store_true", help="pausa após a operação em andamento")
    mode.add_argument("--resume", action="store_true", help="retoma uma manutenção pausada")
    mode.add_argument("--stop", action="store_true", help="encerra com segurança após a operação em andamento")
    args = parser.parse_args()
    if args.worker:
        return run_worker()
    if args.status:
        return show_status()
    if args.plan:
        return show_plan()
    if args.pause:
        LOG_ROOT.mkdir(parents=True, exist_ok=True)
        PAUSE_PATH.write_text("pause\n", encoding="ascii")
        print("Pausa solicitada; a operação atual será concluída primeiro.")
        return 0
    if args.resume:
        PAUSE_PATH.unlink(missing_ok=True)
        print("Manutenção retomada.")
        return 0
    if args.stop:
        LOG_ROOT.mkdir(parents=True, exist_ok=True)
        STOP_PATH.write_text("stop\n", encoding="ascii")
        PAUSE_PATH.unlink(missing_ok=True)
        print("Encerramento solicitado; o WAV atual será preservado até a conversão terminar.")
        return 0
    return start_detached()


if __name__ == "__main__":
    raise SystemExit(main())
