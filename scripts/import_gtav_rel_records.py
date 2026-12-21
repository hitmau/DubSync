"""Persist decoded GTA V REL audio records without extracting audio payloads."""
from __future__ import annotations

import argparse
import csv
import hashlib
import json
import sqlite3
import sys
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import func, select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (GameAudioAsset, GameAudioRelRecord,
    GameAudioScanRun, GameAudioStream)
from Dupsync.database.store import DubSyncStore


def normalize(value: str) -> str:
    return "/".join(part for part in str(value or "").replace("\\", "/").strip("/").split("/") if part).casefold()


def stable_id(scan_id: str, path: str, entry_index: int) -> str:
    raw = f"{scan_id}|{normalize(path)}|{entry_index}".encode("utf-8")
    return "GAR_" + hashlib.sha256(raw).hexdigest()[:20].upper()


def optional_int(value: str | None) -> int | None:
    value = str(value or "").strip()
    return int(value) if value else None


def hashes(value: str | None) -> list[str]:
    return [item.strip().upper() for item in str(value or "").split(";") if item.strip()]


def import_records(csv_path: Path, database_path: Path, scan_id: str,
                   metadata_csv: Path | None = None, errors_file: Path | None = None,
                   backup: bool = True) -> dict:
    if not csv_path.is_file() or not database_path.is_file():
        raise FileNotFoundError("CSV de REL ou banco do DubSync não encontrado")
    if backup:
        backup_path = database_path.parent / "backups" / (
            "before-gtav-rel-records-" + datetime.now().strftime("%Y%m%d-%H%M%S") + ".sqlite3")
        backup_path.parent.mkdir(parents=True, exist_ok=True)
        with sqlite3.connect(str(database_path)) as source, sqlite3.connect(str(backup_path)) as target:
            source.backup(target)
    else:
        backup_path = None

    store = DubSyncStore(database_path)
    now = datetime.now(timezone.utc)
    session = store.Session()
    try:
        assets = list(session.scalars(select(GameAudioAsset).where(
            GameAudioAsset.scan_id == scan_id,
            GameAudioAsset.extension == ".rel")))
        asset_by_path = {normalize(asset.relative_path.replace("::", "/")): asset for asset in assets}
        if not asset_by_path:
            raise ValueError(f"Nenhum ativo .rel no inventário {scan_id}")

        rows: list[GameAudioRelRecord] = []
        counts = Counter()
        per_asset_counts = Counter()
        files_seen = set()
        path_misses = Counter()
        if metadata_csv and metadata_csv.is_file():
            with metadata_csv.open(encoding="utf-8-sig", newline="") as stream:
                for row in csv.DictReader(stream):
                    logical_path = normalize(row.get("Path", ""))
                    asset = asset_by_path.get(logical_path)
                    if asset is None:
                        path_misses[logical_path] += 1
                    else:
                        files_seen.add(asset.asset_id)
        with csv_path.open(encoding="utf-8-sig", newline="") as stream:
            for row in csv.DictReader(stream):
                logical_path = normalize(row.get("Path", ""))
                asset = asset_by_path.get(logical_path)
                if asset is None:
                    path_misses[logical_path] += 1
                    continue
                entry_index = int(row.get("EntryIndex") or 0)
                record_kind = str(row.get("RecordKind") or "entry")
                rows.append(GameAudioRelRecord(
                    rel_record_id=stable_id(scan_id, logical_path, entry_index),
                    asset_id=asset.asset_id,
                    entry_index=entry_index,
                    entry_hash=str(row.get("EntryHash") or "").upper(),
                    rel_type=int(row.get("RelType") or 0),
                    type_id=optional_int(row.get("TypeId")),
                    record_kind=record_kind,
                    data_offset=int(row.get("DataOffset") or 0),
                    data_length=int(row.get("DataLength") or 0),
                    container_hash=(str(row.get("ContainerHash") or "").upper() or None),
                    file_hash=(str(row.get("FileHash") or "").upper() or None),
                    wave_slot_index=optional_int(row.get("WaveSlotIndex")),
                    duration_ms=optional_int(row.get("DurationMs")),
                    child_hashes_json=hashes(row.get("ChildHashes")),
                    hash_reference_json=hashes(row.get("HashReference")),
                    pack_reference_json=hashes(row.get("PackReference")),
                    created_at=now,
                ))
                files_seen.add(asset.asset_id)
                counts[record_kind] += 1
                per_asset_counts[asset.asset_id] += 1

        errors_by_asset = {}
        if errors_file and errors_file.is_file():
            for entry in errors_file.read_text(encoding="utf-8-sig").splitlines():
                if ": " not in entry:
                    continue
                logical_path, message = entry.rsplit(": ", 1)
                asset = asset_by_path.get(normalize(logical_path))
                if asset is not None and asset.asset_id not in files_seen:
                    errors_by_asset[asset.asset_id] = message

        for asset in assets:
            if asset.asset_id in files_seen:
                asset.parse_status = "parse_error" if asset.asset_id in errors_by_asset else "parsed"
                asset.parse_message = errors_by_asset.get(asset.asset_id,
                    "Conteúdo REL decodificado; entradas persistidas no inventário.")
                asset.metadata_json = {**(asset.metadata_json or {}),
                    "rel_records_imported": per_asset_counts[asset.asset_id],
                    "contents_decoded": asset.asset_id not in errors_by_asset}
            elif asset.asset_id in errors_by_asset:
                asset.parse_status = "parse_error"
                asset.parse_message = errors_by_asset[asset.asset_id]
                asset.metadata_json = {**(asset.metadata_json or {}), "contents_decoded": False}
        session.query(GameAudioRelRecord).filter(
            GameAudioRelRecord.asset_id.in_([asset.asset_id for asset in assets])).delete(synchronize_session=False)
        for start in range(0, len(rows), 1000):
            session.add_all(rows[start:start + 1000])
        session.flush()
        exact_stream_matches = session.scalar(select(func.count(func.distinct(GameAudioRelRecord.rel_record_id))
            ).join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioRelRecord.asset_id
            ).join(GameAudioStream, func.upper(GameAudioStream.stream_id) == GameAudioRelRecord.file_hash
            ).where(GameAudioAsset.scan_id == scan_id)) or 0
        run = session.get(GameAudioScanRun, scan_id)
        if run:
            summary = dict(run.summary_json or {})
            summary.update({
                "audio_rel_files_decoded": len(files_seen),
                "audio_rel_records": len(rows),
                "audio_rel_records_by_kind": dict(counts),
                "simple_sound_stream_id_matches": exact_stream_matches,
                "audio_rel_parse_errors": len(errors_by_asset),
                "audio_rel_parse_error_paths": [asset.relative_path for asset in assets
                    if asset.asset_id in errors_by_asset],
            })
            run.summary_json = summary
        session.commit()
        return {
            "scan_id": scan_id,
            "rel_assets": len(assets),
            "assets_with_records": len(files_seen),
            "assets_with_parse_errors": len(errors_by_asset),
            "records_imported": len(rows),
            "record_kinds": dict(counts),
            "simple_sound_stream_id_matches": exact_stream_matches,
            "unmatched_paths": len(path_misses),
            "unmatched_path_samples": list(path_misses)[:10],
            "backup": str(backup_path) if backup_path else None,
        }
    except Exception:
        session.rollback()
        raise
    finally:
        session.close()
        store.engine.dispose()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("csv", type=Path)
    parser.add_argument("--database", required=True, type=Path)
    parser.add_argument("--scan-id", required=True)
    parser.add_argument("--metadata", type=Path)
    parser.add_argument("--errors", type=Path)
    parser.add_argument("--no-backup", action="store_true")
    args = parser.parse_args()
    print(json.dumps(import_records(args.csv, args.database, args.scan_id,
                     args.metadata, args.errors, not args.no_backup),
                     ensure_ascii=False, indent=2))
