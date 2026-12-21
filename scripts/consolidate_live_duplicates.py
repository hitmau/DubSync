"""Audit or consolidate repeated Captura Real subtitles without deleting records."""

from __future__ import annotations

import argparse
import json
import sqlite3
from datetime import datetime
from pathlib import Path

from Dupsync.database.store import DubSyncStore


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apply", action="store_true", help="Back up the database and mark duplicates as merged")
    parser.add_argument("--project-id", help="Limit the audit or consolidation to one project")
    args = parser.parse_args()
    db_path = Path(__file__).resolve().parents[1] / ".data" / "dubsync.sqlite3"
    if not db_path.is_file():
        raise SystemExit(f"Database not found: {db_path}")

    store = DubSyncStore(db_path)
    try:
        preview = store.consolidate_real_capture_duplicates(args.project_id, dry_run=True)
        if not args.apply:
            print(json.dumps({"preview": preview}, ensure_ascii=False))
            return
        with store.Session() as db:
            active = db.execute(sqlite3_active_sessions()).scalar_one()
        if active:
            raise SystemExit(f"{active} capture session(s) active; stop or pause safely before consolidation")
        backup_dir = db_path.parent / "backups"
        backup_dir.mkdir(parents=True, exist_ok=True)
        backup_path = backup_dir / f"dubsync-before-live-dedup-{datetime.now():%Y%m%d-%H%M%S}.sqlite3"
        source = sqlite3.connect(f"file:{db_path.as_posix()}?mode=ro", uri=True)
        destination = sqlite3.connect(backup_path)
        try:
            source.backup(destination)
        finally:
            destination.close()
            source.close()
        applied = store.consolidate_real_capture_duplicates(args.project_id, dry_run=False)
        print(json.dumps({"preview": preview, "applied": applied, "backup": str(backup_path)},
                         ensure_ascii=False))
    finally:
        store.engine.dispose()


def sqlite3_active_sessions():
    from sqlalchemy import text
    return text("SELECT count(*) FROM capture_sessions WHERE state IN "
                "('queued','preparing','running','processing','pausing','stopping')")


if __name__ == "__main__":
    main()
