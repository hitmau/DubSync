from __future__ import annotations

import uuid
import re
import secrets
import json
import os
import shutil
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from sqlalchemy import and_, case, create_engine, delete, func, inspect, or_, select, text
from sqlalchemy.orm import sessionmaker
from rapidfuzz.fuzz import ratio, token_set_ratio

from ..events.dedup import equivalent_observation, same_live_subtitle
from ..events.dialogue_matching import best_dialogue_match
from ..events.normalize import normalize_text
from ..events.replacements import clean_replacement_rules
from ..projects.context import scoped_project_id
from .models import (
    AudioTake, AudioTakeReview, Base, CaptureLink, DialogueLine, DialogueOccurrence,
    CaptureTraversal, DubbingCharacter, DubbingProject, EventRecord, FineSweepRun,
    ProjectTextReplacementSettings, ReviewRecord, RoiCharacterRecord, RuntimeTestItem,
    ProjectVideoRecord, SessionRecord, TimelineMarker, TtsJob,
)


ROI_CHARACTER_COLORS = (
    "#E8596E", "#F08C46", "#E8B93B", "#78C85A", "#27B985", "#29B9AE",
    "#32A9D4", "#4B8EE8", "#706BE8", "#9B68E8", "#C65BCB", "#E05BA4",
    "#FF725E", "#D3A12C", "#62BD80", "#55AFD0", "#788CE8", "#AC78D2",
    "#DE7692", "#99B440", "#26A5A1", "#E5842B", "#5875BD", "#BB5F67",
)


def _next_roi_character_color(used: set[str]) -> str:
    normalized = {str(color or "").upper() for color in used}
    available = [color for color in ROI_CHARACTER_COLORS if color not in normalized]
    if available:
        return secrets.choice(available)
    while True:
        color = f"#{secrets.randbelow(0x1000000):06X}"
        if color not in normalized:
            return color


def utc_now() -> datetime:
    return datetime.now(timezone.utc)


class DubSyncStore:
    # The live game source pauses its source clock while the app is stopped. A
    # short allowance covers detector stabilization after resume while keeping
    # a later, repeated line from reconnecting to an older occurrence.
    _MAX_RUNTIME_RESUME_GAP_SECONDS = 3.0

    def __init__(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        self.engine = create_engine(f"sqlite:///{path.as_posix()}", connect_args={"check_same_thread": False})
        self.Session = sessionmaker(self.engine, expire_on_commit=False)
        Base.metadata.create_all(self.engine)
        self._migrate_schema()
        self.sessions_root = path.parent / "sessions"

    def _migrate_schema(self) -> None:
        columns = {column["name"] for column in inspect(self.engine).get_columns("dialogue_events")}
        character_columns = {column["name"] for column in inspect(self.engine).get_columns("roi_characters")}
        with self.engine.begin() as connection:
            if "alias" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN alias VARCHAR(120) NOT NULL DEFAULT ''"))
            if "color" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN color VARCHAR(7) NOT NULL DEFAULT ''"))
            if "processed_text" not in columns:
                connection.execute(text("ALTER TABLE dialogue_events ADD COLUMN processed_text TEXT"))
            if "character_profile_id" not in columns:
                connection.execute(text("ALTER TABLE dialogue_events ADD COLUMN character_profile_id VARCHAR(36)"))
            if "region_id" not in columns:
                connection.execute(text("ALTER TABLE dialogue_events ADD COLUMN region_id VARCHAR(96)"))
            if "sample_mp3_path" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN sample_mp3_path TEXT"))
            if "sample_mp3_name" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN sample_mp3_name VARCHAR(260)"))
            if "sample_mp3_bytes" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN sample_mp3_bytes INTEGER NOT NULL DEFAULT 0"))
            if "photo_path" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN photo_path TEXT"))
            if "photo_name" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN photo_name VARCHAR(260)"))
            if "photo_mime" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN photo_mime VARCHAR(80)"))
            if "photo_bytes" not in character_columns:
                connection.execute(text("ALTER TABLE roi_characters ADD COLUMN photo_bytes INTEGER NOT NULL DEFAULT 0"))
            character_rows = connection.execute(text(
                "SELECT character_id, project_id, color FROM roi_characters ORDER BY project_id, created_at, name"
            )).mappings().all()
            used_colors: dict[str, set[str]] = {}
            for character in character_rows:
                project_id = str(character["project_id"] or "replaced")
                color = str(character["color"] or "").upper()
                if re.fullmatch(r"#[0-9A-F]{6}", color):
                    used_colors.setdefault(project_id, set()).add(color)
            for character in character_rows:
                project_id = str(character["project_id"] or "replaced")
                color = str(character["color"] or "").upper()
                if not re.fullmatch(r"#[0-9A-F]{6}", color):
                    project_colors = used_colors.setdefault(project_id, set())
                    color = _next_roi_character_color(project_colors)
                    project_colors.add(color)
                    connection.execute(text("UPDATE roi_characters SET color=:color WHERE character_id=:character_id"),
                                       {"color": color, "character_id": character["character_id"]})
            connection.execute(text("UPDATE fine_sweep_runs SET state='interrupted', "
                                    "error='Servidor reiniciado durante o pente fino.' "
                                    "WHERE state='running'"))
            current_version = int(connection.exec_driver_sql("PRAGMA user_version").scalar_one())
            if current_version > 12:
                raise RuntimeError(f"Schema DubSync v{current_version} é mais novo que esta aplicação (v12).")
            if current_version < 2:
                tables = set(inspect(self.engine).get_table_names())
                required = {"capture_sessions", "dialogue_events", "review_history", "roi_characters",
                            "timeline_markers", "fine_sweep_runs"}
                if not required.issubset(tables):
                    missing = ", ".join(sorted(required - tables))
                    raise RuntimeError(f"Schema legado incompleto; tabelas ausentes: {missing}.")
                applied = {int(value) for value in connection.execute(
                    text("SELECT version FROM schema_migrations")).scalars().all()}
                now = utc_now()
                if 1 not in applied:
                    connection.execute(text(
                        "INSERT INTO schema_migrations(version, name, applied_at) "
                        "VALUES (1, 'fase1_legacy_baseline', :applied_at)"),
                        {"applied_at": now})
                if 2 not in applied:
                    connection.execute(text(
                        "INSERT INTO schema_migrations(version, name, applied_at) "
                        "VALUES (2, 'fase2_dubbing_additive', :applied_at)"),
                        {"applied_at": now})
                connection.exec_driver_sql("PRAGMA user_version=2")
                current_version = 2
            if current_version < 3:
                columns_by_table = {
                    table: {column["name"] for column in inspect(self.engine).get_columns(table)}
                    for table in ("characters", "voice_profiles", "audio_takes")
                }
                additions = {
                    "characters": {"default_voice_profile_id": "VARCHAR(48)"},
                    "voice_profiles": {
                        "preset_key": "VARCHAR(160)",
                        "generation_settings_json": "JSON NOT NULL DEFAULT '{}'",
                        "active": "BOOLEAN NOT NULL DEFAULT 1",
                    },
                    "audio_takes": {"generation_settings_json": "JSON NOT NULL DEFAULT '{}'"},
                }
                for table, fields in additions.items():
                    for name, definition in fields.items():
                        if name not in columns_by_table[table]:
                            connection.execute(text(f"ALTER TABLE {table} ADD COLUMN {name} {definition}"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version, name, applied_at) "
                    "VALUES (3, 'omnivoice_local_profiles', :applied_at)"),
                    {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=3")
                current_version = 3
            if current_version < 4:
                additions = {
                    "capture_sessions": {"project_id": "VARCHAR(64) NOT NULL DEFAULT 'replaced'"},
                    "roi_characters": {"project_id": "VARCHAR(64) NOT NULL DEFAULT 'replaced'"},
                    "projects": {
                        "original_language": "VARCHAR(16) NOT NULL DEFAULT 'und'",
                        "capture_language": "VARCHAR(16) NOT NULL DEFAULT 'pt'",
                        "platform": "VARCHAR(80) NOT NULL DEFAULT ''",
                        "narrative_type": "VARCHAR(24) NOT NULL DEFAULT 'unknown'",
                        "status": "VARCHAR(24) NOT NULL DEFAULT 'active'",
                        "cover_path": "TEXT",
                        "notes": "TEXT NOT NULL DEFAULT ''",
                        "last_opened_at": "DATETIME",
                    },
                }
                for table, fields in additions.items():
                    existing = {column["name"] for column in inspect(self.engine).get_columns(table)}
                    for name, definition in fields.items():
                        if name not in existing:
                            connection.execute(text(f"ALTER TABLE {table} ADD COLUMN {name} {definition}"))
                connection.execute(text(
                    "UPDATE projects SET capture_language=source_language "
                    "WHERE capture_language IS NULL OR capture_language=''"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO projects "
                    "(project_id,name,slug,game_title,game_version,source_language,dub_language,created_at,updated_at,"
                    "original_language,capture_language,platform,narrative_type,status,cover_path,notes,last_opened_at) "
                    "VALUES ('replaced','REPLACED','replaced','REPLACED',NULL,'pt','pt-BR',:now,:now,'und','pt','','unknown',"
                    "'active',NULL,'',NULL)"), {"now": utc_now()})
                connection.execute(text("CREATE INDEX IF NOT EXISTS ix_capture_sessions_project_id ON capture_sessions(project_id)"))
                connection.execute(text("CREATE INDEX IF NOT EXISTS ix_roi_characters_project_id ON roi_characters(project_id)"))
                connection.execute(text("CREATE INDEX IF NOT EXISTS ix_projects_status ON projects(status)"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (4,'fase0_project_hub',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=4")
                current_version = 4
            if current_version < 5:
                job_columns = {column["name"] for column in inspect(self.engine).get_columns("tts_jobs")}
                if "batch_id" not in job_columns:
                    connection.execute(text("ALTER TABLE tts_jobs ADD COLUMN batch_id VARCHAR(48)"))
                if "batch_mode" not in job_columns:
                    connection.execute(text("ALTER TABLE tts_jobs ADD COLUMN batch_mode VARCHAR(20) NOT NULL DEFAULT 'individual'"))
                connection.execute(text("CREATE INDEX IF NOT EXISTS ix_tts_jobs_batch_id ON tts_jobs(batch_id)"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (5,'dubbing_batch_tracking',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=5")
                current_version = 5
            if current_version < 6:
                columns = {column["name"] for column in inspect(self.engine).get_columns("voice_profiles")}
                if "preview_text" not in columns:
                    connection.execute(text("ALTER TABLE voice_profiles ADD COLUMN preview_text TEXT NOT NULL DEFAULT ''"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (6,'voice_profile_preview_text',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=6")
                current_version = 6
            if current_version < 7:
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (7,'fase3_game_plugin_runtime_foundation',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=7")
                current_version = 7
            if current_version < 8:
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (8,'persistent_voice_design_candidates',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=8")
                current_version = 8
            if current_version < 9:
                profile_columns = {column["name"] for column in inspect(self.engine).get_columns("voice_profiles")}
                if "default_direction" not in profile_columns:
                    connection.execute(text(
                        "ALTER TABLE voice_profiles ADD COLUMN default_direction TEXT NOT NULL DEFAULT ''"))
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (9,'voice_profile_default_direction',:applied_at)"), {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=9")
                current_version = 9
            if current_version < 10:
                session_columns = {column["name"] for column in inspect(self.engine).get_columns("capture_sessions")}
                if "project_video_id" not in session_columns:
                    connection.execute(text(
                        "ALTER TABLE capture_sessions ADD COLUMN project_video_id VARCHAR(48) "
                        "REFERENCES project_videos(project_video_id)"))
                connection.execute(text(
                    "CREATE INDEX IF NOT EXISTS ix_capture_sessions_project_video_id "
                    "ON capture_sessions(project_video_id)"))
                self._backfill_project_videos(connection)
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (10,'persistent_project_video_sequence',:applied_at)"),
                    {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=10")
                current_version = 10
            if current_version < 11:
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (11,'gtav_audio_asset_inventory',:applied_at)"),
                    {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=11")
                current_version = 11
            if current_version < 12:
                connection.execute(text(
                    "INSERT OR IGNORE INTO schema_migrations(version,name,applied_at) "
                    "VALUES (12,'gtav_audio_rel_record_inventory',:applied_at)"),
                    {"applied_at": utc_now()})
                connection.exec_driver_sql("PRAGMA user_version=12")

    @staticmethod
    def _legacy_video_identity(source_type: str, source_uri: str, config: dict) -> tuple[str, str]:
        video_id = str(config.get("video_id") or "").strip()
        url = str((config.get("source_origin") or {}).get("url") or config.get("url") or
                  (source_uri if source_type == "youtube" else ""))
        if not video_id and url:
            parsed = urlparse(url)
            video_id = (parse_qs(parsed.query).get("v") or [""])[0]
            if not video_id and parsed.hostname in {"youtu.be", "www.youtu.be"}:
                video_id = parsed.path.strip("/").split("/")[0]
        if video_id:
            return f"youtube:{video_id}", url or source_uri
        path = str(config.get("downloaded_path") or config.get("path") or
                   (source_uri if source_type == "file" else "")).strip()
        if path:
            try:
                path = os.path.normcase(str(Path(path).expanduser().resolve(strict=False)))
            except (OSError, RuntimeError):
                path = os.path.normcase(os.path.abspath(path))
            return f"file:{path}", path
        return f"session:{source_uri}", source_uri

    def _backfill_project_videos(self, connection) -> None:
        """Create ordered video rows for legacy capture chains without rewriting event data."""
        rows = connection.execute(text(
            "SELECT session_id, project_id, source_type, source_uri, source_start, requested_duration, "
            "state, config_json, created_at FROM capture_sessions "
            "WHERE source_type IN ('file','youtube') ORDER BY project_id, created_at, session_id"
        )).mappings().all()
        by_project: dict[str, list[dict]] = {}
        for raw in rows:
            try:
                config = raw["config_json"] if isinstance(raw["config_json"], dict) else json.loads(raw["config_json"] or "{}")
            except (TypeError, json.JSONDecodeError):
                config = {}
            item = dict(raw)
            item["config_json"] = config if isinstance(config, dict) else {}
            by_project.setdefault(str(item["project_id"] or "replaced"), []).append(item)

        for project_id, project_rows in by_project.items():
            by_id = {item["session_id"]: item for item in project_rows}
            children: dict[str, list[dict]] = {}
            roots: list[dict] = []
            for item in project_rows:
                parent_id = str(item["config_json"].get("previous_session_id") or "")
                if parent_id in by_id:
                    children.setdefault(parent_id, []).append(item)
                else:
                    roots.append(item)
            for group in children.values():
                group.sort(key=lambda item: (str(item.get("created_at") or ""), item["session_id"]))
            roots.sort(key=lambda item: (str(item.get("created_at") or ""), item["session_id"]))
            next_order = 1
            visited: set[str] = set()

            for root in roots:
                chain: list[dict] = []
                current = root
                while current and current["session_id"] not in visited:
                    chain.append(current)
                    visited.add(current["session_id"])
                    candidates = [child for child in children.get(current["session_id"], [])
                                  if child["session_id"] not in visited]
                    current = candidates[-1] if candidates else None
                sectors: list[dict] = []
                for item in chain:
                    config = item["config_json"]
                    identity, source_uri = self._legacy_video_identity(
                        item["source_type"], item["source_uri"], config)
                    if sectors and sectors[-1]["source_key"] == identity:
                        sector = sectors[-1]
                        sector["sessions"].append(item)
                        sector["duration"] = max(sector["duration"], float(config.get("video_duration") or 0))
                        continue
                    sectors.append({
                        "source_key": identity, "source_uri": source_uri,
                        "source_type": item["source_type"], "sessions": [item],
                        "duration": float(config.get("video_duration") or 0),
                        "block_duration": float(config.get("block_duration_requested") or 1200),
                    })
                for sector_index, sector in enumerate(sectors, start=1):
                    sessions = sector["sessions"]
                    first = sessions[0]
                    first_config = first["config_json"]
                    title = str(first_config.get("video_title") or "").strip()
                    if not title:
                        title = Path(sector["source_uri"]).stem if sector["source_type"] == "file" else sector["source_uri"]
                    video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                    status = "complete" if all(item["state"] == "complete" for item in sessions) else "ready"
                    connection.execute(text(
                        "INSERT INTO project_videos (project_video_id,project_id,sequence_number,title,source_type,"
                        "source_uri,source_key,duration_seconds,block_duration_seconds,first_session_id,status,"
                        "metadata_json,created_at,updated_at) VALUES (:id,:project,:sequence,:title,:source_type,"
                        ":source_uri,:source_key,:duration,:block_duration,:first_session,:status,:metadata,:created,:updated)"
                    ), {"id": video_id, "project": project_id, "sequence": next_order, "title": title[:240],
                        "source_type": sector["source_type"], "source_uri": sector["source_uri"],
                        "source_key": sector["source_key"], "duration": sector["duration"] or None,
                        "block_duration": sector["block_duration"], "first_session": first["session_id"],
                        "status": status, "metadata": json.dumps({"legacy_backfill": True,
                                                                     "sector_index": sector_index}),
                        "created": first["created_at"], "updated": first["created_at"]})
                    for session in sessions:
                        connection.execute(text(
                            "UPDATE capture_sessions SET project_video_id=:video_id WHERE session_id=:session_id"
                        ), {"video_id": video_id, "session_id": session["session_id"]})
                    next_order += 1

                final_sector = sectors[-1] if sectors else None
                if not final_sector:
                    continue
                last_session = final_sector["sessions"][0]
                pending = last_session["config_json"].get("planned_next_video") or {}
                pending_path = str(pending.get("path") or "").strip()
                if pending_path:
                    pending_key, source_uri = self._legacy_video_identity("file", pending_path, pending)
                    video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                    connection.execute(text(
                        "INSERT INTO project_videos (project_video_id,project_id,sequence_number,title,source_type,"
                        "source_uri,source_key,duration_seconds,block_duration_seconds,first_session_id,status,"
                        "metadata_json,created_at,updated_at) VALUES (:id,:project,:sequence,:title,'file',:source_uri,"
                        ":source_key,:duration,:block_duration,NULL,'planned',:metadata,:created,:updated)"
                    ), {"id": video_id, "project": project_id, "sequence": next_order,
                        "title": Path(source_uri).stem[:240], "source_uri": source_uri, "source_key": pending_key,
                        "duration": float(pending.get("duration") or 0) or None,
                        "block_duration": float(pending.get("block_duration_seconds") or 1200),
                        "metadata": json.dumps({"legacy_backfill": True, "planned": True}),
                        "created": root["created_at"], "updated": root["created_at"]})
                    next_order += 1

            # Dangling/orphaned legacy chains remain represented rather than disappearing.
            for item in project_rows:
                if item["session_id"] in visited:
                    continue
                identity, source_uri = self._legacy_video_identity(
                    item["source_type"], item["source_uri"], item["config_json"])
                video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                title = str(item["config_json"].get("video_title") or Path(source_uri).stem or source_uri)
                connection.execute(text(
                    "INSERT INTO project_videos (project_video_id,project_id,sequence_number,title,source_type,"
                    "source_uri,source_key,duration_seconds,block_duration_seconds,first_session_id,status,"
                    "metadata_json,created_at,updated_at) VALUES (:id,:project,:sequence,:title,:source_type,"
                    ":source_uri,:source_key,:duration,:block_duration,:first_session,'ready',:metadata,:created,:updated)"
                ), {"id": video_id, "project": project_id, "sequence": next_order, "title": title[:240],
                    "source_type": item["source_type"], "source_uri": source_uri, "source_key": identity,
                    "duration": float(item["config_json"].get("video_duration") or 0) or None,
                    "block_duration": float(item["config_json"].get("block_duration_requested") or 1200),
                    "first_session": item["session_id"], "metadata": json.dumps({"legacy_backfill": True}),
                    "created": item["created_at"], "updated": item["created_at"]})
                connection.execute(text(
                    "UPDATE capture_sessions SET project_video_id=:video_id WHERE session_id=:session_id"
                ), {"video_id": video_id, "session_id": item["session_id"]})
                next_order += 1

    def create_fine_sweep(self, session_id: str) -> dict:
        with self.Session.begin() as db:
            if db.get(SessionRecord, session_id) is None:
                raise KeyError(session_id)
            previous = db.scalar(select(FineSweepRun).where(
                FineSweepRun.session_id == session_id,
                FineSweepRun.state == "running").order_by(FineSweepRun.created_at.desc()))
            if previous:
                raise ValueError("Já existe um pente fino em andamento para este bloco.")
            row = FineSweepRun(run_id=str(uuid.uuid4()), session_id=session_id,
                               state="running", progress_percent=0, checked_frames=0,
                               ocr_calls=0, findings_json=[], created_at=utc_now())
            db.add(row)
            return {column.name: getattr(row, column.name) for column in FineSweepRun.__table__.columns}

    def update_fine_sweep(self, run_id: str, **changes) -> dict:
        with self.Session.begin() as db:
            row = db.get(FineSweepRun, run_id)
            if row is None:
                raise KeyError(run_id)
            for key in ("state", "progress_percent", "current_source_time", "checked_frames",
                        "ocr_calls", "findings_json", "error", "completed_at"):
                if key in changes:
                    setattr(row, key, changes[key])
            return {column.name: getattr(row, column.name) for column in FineSweepRun.__table__.columns}

    def latest_fine_sweep(self, session_id: str) -> dict | None:
        with self.Session() as db:
            row = db.scalar(select(FineSweepRun).where(FineSweepRun.session_id == session_id)
                            .order_by(FineSweepRun.created_at.desc()).limit(1))
            return ({column.name: getattr(row, column.name) for column in FineSweepRun.__table__.columns}
                    if row else None)

    def roi_characters(self, roi_id: str, active_only: bool = True) -> list[dict]:
        with self.Session() as db:
            statement = select(RoiCharacterRecord).where(RoiCharacterRecord.roi_id == roi_id)
            project_id = scoped_project_id()
            if project_id:
                statement = statement.where(RoiCharacterRecord.project_id == project_id)
            if active_only:
                statement = statement.where(RoiCharacterRecord.active.is_(True))
            rows = db.scalars(statement.order_by(RoiCharacterRecord.created_at, RoiCharacterRecord.name)).all()
            return [{column.name: getattr(row, column.name) for column in RoiCharacterRecord.__table__.columns}
                    for row in rows]

    def roi_character_colors(self) -> list[dict]:
        """Return only identity/color fields for active characters in this project."""
        with self.Session() as db:
            statement = select(RoiCharacterRecord).where(RoiCharacterRecord.active.is_(True))
            project_id = scoped_project_id()
            if project_id:
                statement = statement.where(RoiCharacterRecord.project_id == project_id)
            rows = db.scalars(statement.order_by(RoiCharacterRecord.created_at, RoiCharacterRecord.name)).all()
            return [{key: getattr(row, key) for key in ("character_id", "project_id", "roi_id", "name", "alias", "color")}
                    for row in rows]

    @staticmethod
    def _roi_character_linked_events(db, profile: RoiCharacterRecord,
                                     sessions: list[SessionRecord] | None = None) -> list[EventRecord]:
        linked_names = {normalize_text(value) for value in (profile.name, profile.alias or "") if value}
        sessions = sessions if sessions is not None else db.scalars(select(SessionRecord).where(
            SessionRecord.project_id == profile.project_id,
        )).all()
        sessions_by_id = {session.session_id: session for session in sessions}
        sessions_with_roi = {
            session.session_id for session in sessions
            if any(isinstance(region, dict) and str(region.get("roi_id") or "").strip() == profile.roi_id
                   for region in (session.config_json or {}).get("regions", []))
        }
        events = db.scalars(select(EventRecord).join(
            SessionRecord, SessionRecord.session_id == EventRecord.session_id,
        ).where(SessionRecord.project_id == profile.project_id)).all()
        return [event for event in events if event.session_id in sessions_by_id and (
            event.character_profile_id == profile.character_id
            or (
                normalize_text(event.character or "") in linked_names
                and (event.region_id == profile.roi_id
                     or (not event.region_id and event.session_id in sessions_with_roi))
            )
        )]

    @classmethod
    def _roi_character_linked_caption_count(cls, db, profile: RoiCharacterRecord) -> int:
        return len(cls._roi_character_linked_events(db, profile))

    def roi_character_usage(self, character_id: str) -> dict | None:
        with self.Session() as db:
            statement = select(RoiCharacterRecord).where(RoiCharacterRecord.character_id == character_id)
            project_id = scoped_project_id()
            if project_id:
                statement = statement.where(RoiCharacterRecord.project_id == project_id)
            profile = db.scalar(statement)
            if profile is None:
                return None
            sessions = db.scalars(select(SessionRecord).where(
                SessionRecord.project_id == profile.project_id,
            ).order_by(SessionRecord.created_at, SessionRecord.session_id)).all()
            sessions_by_id = {session.session_id: session for session in sessions}
            videos = db.scalars(select(ProjectVideoRecord).where(
                ProjectVideoRecord.project_id == profile.project_id,
            ).order_by(ProjectVideoRecord.sequence_number, ProjectVideoRecord.created_at)).all()
            videos_by_id = {video.project_video_id: video for video in videos}
            sessions_by_video: dict[str, list[SessionRecord]] = {}
            for session in sessions:
                video_id = session.project_video_id
                if not video_id:
                    video_id = f"legacy:{session.session_id}"
                sessions_by_video.setdefault(video_id, []).append(session)
            block_by_session: dict[str, int] = {}
            for video_id, video_sessions in sessions_by_video.items():
                for fallback_index, session in enumerate(video_sessions, start=1):
                    try:
                        block_index = int((session.config_json or {}).get("block_index") or fallback_index)
                    except (TypeError, ValueError):
                        block_index = fallback_index
                    block_by_session[session.session_id] = max(1, block_index)

            grouped: dict[tuple[str, int], int] = {}
            for event in self._roi_character_linked_events(db, profile, sessions):
                session = sessions_by_id[event.session_id]
                video_key = session.project_video_id or f"legacy:{session.session_id}"
                block_index = block_by_session.get(session.session_id, 1)
                key = (video_key, block_index)
                grouped[key] = grouped.get(key, 0) + 1

            captions_by_video = []
            for video_id, block_index in sorted(
                grouped, key=lambda item: (
                    videos_by_id[item[0]].sequence_number if item[0] in videos_by_id else 10**9,
                    item[0], item[1],
                )
            ):
                video = videos_by_id.get(video_id)
                video_sessions = sessions_by_video.get(video_id, [])
                if video:
                    title = video.title or f"Vídeo {video.sequence_number}"
                elif video_sessions:
                    session = video_sessions[0]
                    title = str((session.config_json or {}).get("video_title") or "").strip()
                    if not title and session.source_type == "game":
                        created = session.created_at
                        title = f"Captura Real · {created:%d/%m/%Y %H:%M}" if created else "Captura Real"
                    elif not title:
                        title = Path(session.source_uri).stem or "Vídeo sem identificação"
                else:
                    title = "Vídeo sem identificação"
                existing = next((item for item in captions_by_video if item["video_id"] == video_id), None)
                if existing is None:
                    existing = {"video_id": video_id, "title": title, "blocks": []}
                    captions_by_video.append(existing)
                existing["blocks"].append({
                    "block_index": block_index,
                    "linked_captions": grouped[(video_id, block_index)],
                })
            return {
                "character_id": profile.character_id,
                "linked_captions": sum(grouped.values()),
                "videos": captions_by_video,
            }

    def ensure_roi_character(self, roi_id: str, name: str, notes: str) -> dict:
        """Return an existing normalized name or create a speaker OCR profile once."""
        clean_name = " ".join(str(name or "").split())[:120]
        if not roi_id or not normalize_text(clean_name):
            raise ValueError("Informe a ROI e o nome detectado para criar o personagem.")
        now = utc_now()
        with self.Session.begin() as db:
            row = self._ensure_roi_character_record(db, roi_id, clean_name, notes, now)
            return {column.name: getattr(row, column.name)
                    for column in RoiCharacterRecord.__table__.columns}

    @staticmethod
    def _ensure_roi_character_record(db, roi_id: str, name: str, notes: str,
                                     now: datetime | None = None,
                                     project_id: str | None = None) -> RoiCharacterRecord:
        clean_name = " ".join(str(name or "").split())[:120]
        normalized = normalize_text(clean_name)
        if not roi_id or not normalized:
            raise ValueError("Informe a ROI e o nome detectado para criar o personagem.")
        timestamp = now or utc_now()
        owning_project = project_id or scoped_project_id() or "replaced"
        profiles = db.scalars(select(RoiCharacterRecord).where(
            RoiCharacterRecord.roi_id == roi_id,
            RoiCharacterRecord.project_id == owning_project,
        )).all()
        matched = None
        for profile in profiles:
            existing_names = [normalize_text(profile.name), normalize_text(profile.alias or "")]
            scores = [max(ratio(normalized, existing_name), token_set_ratio(normalized, existing_name))
                      for existing_name in existing_names if existing_name]
            if scores and max(scores) >= 82:
                matched = profile
                break
        if matched:
            if not matched.active:
                matched.active = True
                matched.updated_at = timestamp
            return matched
        used_colors = set(db.scalars(select(RoiCharacterRecord.color).where(
            RoiCharacterRecord.project_id == owning_project,
        )).all())
        row = RoiCharacterRecord(
            character_id=str(uuid.uuid4()), project_id=owning_project,
            roi_id=roi_id, name=clean_name,
            color=_next_roi_character_color(used_colors), notes=str(notes or "")[:2000],
            active=True, created_at=timestamp, updated_at=timestamp,
        )
        db.add(row)
        db.flush()
        return row

    @staticmethod
    def _character_field_note(event: EventRecord) -> str:
        return ("Encontrado no campo Personagem (opcional) do "
                f"evento #{event.sequence}, em {float(event.start_time):.3f} s. "
                "Confira se o valor corresponde ao nome do personagem. "
                "  MP3 ou WAV de referência pode ser anexado manualmente depois.")

    @staticmethod
    def _clean_character_name(value: object) -> str:
        return " ".join(str(value or "").split())[:120]

    @classmethod
    def _is_character_name(cls, value: object) -> bool:
        normalized = normalize_text(cls._clean_character_name(value))
        return bool(normalized) and normalized not in {
            "desconhecido", "desconhecida", "unknown", "none", "null", "n a",
        }

    @staticmethod
    def _single_session_roi_id(db, session_id: str) -> str | None:
        session = db.get(SessionRecord, session_id)
        regions = (session.config_json or {}).get("regions", []) if session else []
        roi_ids = {str(item.get("roi_id") or "").strip()
                   for item in regions if isinstance(item, dict) and str(item.get("roi_id") or "").strip()}
        return next(iter(roi_ids)) if len(roi_ids) == 1 else None

    def sync_roi_characters_from_events(self, roi_id: str) -> dict:
        """Create missing ROI profiles from names already shown in event review fields."""
        if not roi_id:
            raise ValueError("Informe uma ROI para sincronizar os personagens.")
        now = utc_now()
        created = 0
        with self.Session.begin() as db:
            existing_profile_ids = set(db.scalars(select(RoiCharacterRecord.character_id).where(
                RoiCharacterRecord.roi_id == roi_id,
                RoiCharacterRecord.project_id == (scoped_project_id() or "replaced"),
            )).all())
            events = db.scalars(select(EventRecord).join(
                SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                SessionRecord.project_id == (scoped_project_id() or "replaced"),
                or_(EventRecord.region_id == roi_id, EventRecord.region_id.is_(None)),
                EventRecord.review_status != "merged",
                EventRecord.character.is_not(None),
            ).order_by(EventRecord.start_time, EventRecord.sequence)).all()
            for event in events:
                event_roi_id = event.region_id or self._single_session_roi_id(db, event.session_id)
                if event_roi_id != roi_id:
                    continue
                character_name = self._clean_character_name(event.character)
                if not self._is_character_name(character_name):
                    continue
                profile = self._ensure_roi_character_record(
                    db, roi_id, character_name, self._character_field_note(event), now,
                )
                effective_name = profile.alias or profile.name
                if profile.character_id not in existing_profile_ids:
                    created += 1
                    existing_profile_ids.add(profile.character_id)
                if (event.region_id != roi_id or event.character_profile_id != profile.character_id
                        or event.character != effective_name):
                    event.region_id = roi_id
                    event.character_profile_id = profile.character_id
                    event.character = effective_name
                    event.updated_at = now
            characters = db.scalars(select(RoiCharacterRecord).where(
                RoiCharacterRecord.roi_id == roi_id,
                RoiCharacterRecord.project_id == (scoped_project_id() or "replaced"),
                RoiCharacterRecord.active.is_(True),
            ).order_by(RoiCharacterRecord.created_at, RoiCharacterRecord.name)).all()
            items = [{column.name: getattr(row, column.name)
                      for column in RoiCharacterRecord.__table__.columns} for row in characters]
        return {"created": created, "characters": items}

    def save_roi_characters(self, roi_id: str, characters: list[dict]) -> list[dict]:
        now = utc_now()
        ids: set[str] = set()
        with self.Session.begin() as db:
            for item in characters:
                character_id = str(item["character_id"])
                ids.add(character_id)
                row = db.get(RoiCharacterRecord, character_id)
                project_id = scoped_project_id() or "replaced"
                if row and (row.roi_id != roi_id or row.project_id != project_id):
                    raise ValueError("Este personagem pertence a outra ROI.")
                if row is None:
                    requested_color = str(item.get("color") or "").strip().upper()
                    if requested_color and not re.fullmatch(r"#[0-9A-F]{6}", requested_color):
                        raise ValueError("A cor do personagem deve ser um hexadecimal como #58A6FF.")
                    used_colors = set(db.scalars(select(RoiCharacterRecord.color).where(
                        RoiCharacterRecord.project_id == project_id,
                    )).all())
                    row = RoiCharacterRecord(character_id=character_id, project_id=project_id, roi_id=roi_id,
                                             name=str(item["name"])[:120],
                                             alias=str(item.get("alias", "") or "").strip()[:120],
                                             color=requested_color or _next_roi_character_color(used_colors),
                                             notes=str(item.get("notes", ""))[:2000],
                                             active=True, created_at=now, updated_at=now)
                    db.add(row)
                    previous_name, previous_alias = "", ""
                else:
                    requested_color = str(item.get("color") or "").strip().upper()
                    if requested_color and not re.fullmatch(r"#[0-9A-F]{6}", requested_color):
                        raise ValueError("A cor do personagem deve ser um hexadecimal como #58A6FF.")
                    previous_name, previous_alias = row.name, row.alias or ""
                    row.name = str(item["name"])[:120]
                    row.alias = str(item.get("alias", "") or "").strip()[:120]
                    if requested_color:
                        row.color = requested_color
                    row.notes = str(item.get("notes", ""))[:2000]
                    row.active = True
                    row.updated_at = now
                    effective_name = row.alias or row.name
                    linked_events = db.scalars(select(EventRecord).join(
                        SessionRecord, SessionRecord.session_id == EventRecord.session_id,
                    ).where(
                        SessionRecord.project_id == project_id,
                        EventRecord.character_profile_id == row.character_id,
                    )).all()
                    for event in linked_events:
                        if event.character != effective_name:
                            event.character = effective_name
                            event.updated_at = now
                    dubbing_character = db.scalar(select(DubbingCharacter).where(
                        DubbingCharacter.project_id == project_id,
                        DubbingCharacter.legacy_character_profile_id == row.character_id,
                    ))
                    if dubbing_character:
                        dubbing_character.name = row.name[:120]
                        dubbing_character.display_name = effective_name[:120]
                        dubbing_character.active = True
                        dubbing_character.updated_at = now
            prior = db.scalars(select(RoiCharacterRecord).where(
                RoiCharacterRecord.roi_id == roi_id,
                RoiCharacterRecord.project_id == (scoped_project_id() or "replaced"),
            )).all()
            for row in prior:
                if row.character_id not in ids and row.active:
                    linked_captions = self._roi_character_linked_caption_count(db, row)
                    if linked_captions:
                        raise ValueError(
                            f"Não é possível excluir {row.name}: há {linked_captions} legenda(s) vinculada(s) a este personagem. "
                            "Remova ou reatribua essas legendas antes de excluir o personagem."
                        )
                    row.active = False
                    row.updated_at = now
                    dubbing_character = db.scalar(select(DubbingCharacter).where(
                        DubbingCharacter.project_id == row.project_id,
                        DubbingCharacter.legacy_character_profile_id == row.character_id,
                    ))
                    if dubbing_character:
                        dubbing_character.active = False
                        dubbing_character.updated_at = now
        return self.roi_characters(roi_id)

    def update_character_sample(self, character_id: str, path: str, filename: str, size: int) -> dict:
        with self.Session.begin() as db:
            row = db.get(RoiCharacterRecord, character_id)
            if not row or (scoped_project_id() and row.project_id != scoped_project_id()):
                raise KeyError(character_id)
            row.sample_mp4_path = path
            row.sample_mp4_name = filename[:260]
            row.sample_mp4_bytes = int(size)
            row.updated_at = utc_now()
            return {column.name: getattr(row, column.name) for column in RoiCharacterRecord.__table__.columns}

    def update_character_mp3(self, character_id: str, path: str, filename: str, size: int) -> dict:
        with self.Session.begin() as db:
            row = db.get(RoiCharacterRecord, character_id)
            if not row or (scoped_project_id() and row.project_id != scoped_project_id()):
                raise KeyError(character_id)
            row.sample_mp3_path = path
            row.sample_mp3_name = filename[:260]
            row.sample_mp3_bytes = int(size)
            row.updated_at = utc_now()
            return {column.name: getattr(row, column.name) for column in RoiCharacterRecord.__table__.columns}

    def update_character_photo(self, character_id: str, path: str, filename: str,
                               mime_type: str, size: int) -> dict:
        with self.Session.begin() as db:
            row = db.get(RoiCharacterRecord, character_id)
            if not row or (scoped_project_id() and row.project_id != scoped_project_id()):
                raise KeyError(character_id)
            row.photo_path = path
            row.photo_name = filename[:260]
            row.photo_mime = mime_type[:80]
            row.photo_bytes = int(size)
            row.updated_at = utc_now()
            return {column.name: getattr(row, column.name) for column in RoiCharacterRecord.__table__.columns}

    def roi_character(self, character_id: str) -> dict | None:
        with self.Session() as db:
            row = db.get(RoiCharacterRecord, character_id)
            if row and scoped_project_id() and row.project_id != scoped_project_id():
                row = None
            return ({column.name: getattr(row, column.name) for column in RoiCharacterRecord.__table__.columns}
                    if row else None)

    def create_session(self, session_id: str, source_type: str, source_uri: str, source_start: float,
                       duration: float, language: str, config: dict, state: str = "preparing",
                       project_video_id: str | None = None,
                       new_real_analysis: bool = False) -> str | None:
        project_id = scoped_project_id() or "replaced"
        with self.Session.begin() as db:
            if new_real_analysis:
                if source_type != "game":
                    raise ValueError("Uma análise de Captura Real exige uma sessão de jogo.")
                if db.get(DubbingProject, project_id) is None:
                    raise KeyError(project_id)
                next_number = int(db.scalar(select(func.max(ProjectVideoRecord.sequence_number)).where(
                    ProjectVideoRecord.project_id == project_id
                )) or 0) + 1
                capture_number = int(db.scalar(select(func.count(ProjectVideoRecord.project_video_id)).where(
                    ProjectVideoRecord.project_id == project_id,
                    ProjectVideoRecord.source_type == "game",
                )) or 0) + 1
                started_at = datetime.now().astimezone()
                project_video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                db.add(ProjectVideoRecord(
                    project_video_id=project_video_id, project_id=project_id,
                    sequence_number=next_number,
                    title=f"Captura real {capture_number} - {started_at:%d/%m/%Y %H:%M}",
                    source_type="game", source_uri=source_uri,
                    source_key=f"game-capture:{session_id}", duration_seconds=None,
                    block_duration_seconds=1200, first_session_id=session_id,
                    status="preparing", metadata_json={"started_at": started_at.isoformat()},
                    created_at=utc_now(), updated_at=utc_now(),
                ))
            if not project_video_id and source_type in {"file", "youtube"}:
                source_key, canonical_uri = self._legacy_video_identity(source_type, source_uri, config or {})
                existing = db.scalar(select(ProjectVideoRecord).where(
                    ProjectVideoRecord.project_id == project_id,
                    ProjectVideoRecord.source_key == source_key,
                ).order_by(ProjectVideoRecord.sequence_number).limit(1))
                if existing:
                    project_video_id = existing.project_video_id
                else:
                    next_number = int(db.scalar(select(func.max(ProjectVideoRecord.sequence_number)).where(
                        ProjectVideoRecord.project_id == project_id
                    )) or 0) + 1
                    project_video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                    title = str((config or {}).get("video_title") or "").strip()
                    if not title:
                        title = Path(canonical_uri).stem if source_type == "file" else canonical_uri
                    db.add(ProjectVideoRecord(
                        project_video_id=project_video_id, project_id=project_id,
                        sequence_number=next_number, title=title[:240], source_type=source_type,
                        source_uri=canonical_uri, source_key=source_key[:512],
                        duration_seconds=float((config or {}).get("video_duration") or 0) or None,
                        block_duration_seconds=float((config or {}).get("block_duration_requested") or duration or 1200),
                        first_session_id=session_id, status="preparing" if state in {"queued", "downloading", "preparing"} else "ready",
                        metadata_json={}, created_at=utc_now(), updated_at=utc_now(),
                    ))
            db.add(SessionRecord(session_id=session_id, source_type=source_type, source_uri=source_uri,
                                 project_id=project_id,
                                 project_video_id=project_video_id,
                                 source_start=source_start, requested_duration=duration, language=language,
                                 state=state, config_json=config, created_at=utc_now()))
            if project_video_id:
                video = db.get(ProjectVideoRecord, project_video_id)
                if video and video.project_id == project_id:
                    if not video.first_session_id:
                        video.first_session_id = session_id
                    video.status = "preparing" if state in {"queued", "downloading", "preparing"} else "ready"
                    video.updated_at = utc_now()
        return project_video_id

    def project_videos(self, project_id: str | None = None) -> list[dict]:
        selected_project = project_id or scoped_project_id() or "replaced"
        with self.Session() as db:
            rows = db.scalars(select(ProjectVideoRecord).where(
                ProjectVideoRecord.project_id == selected_project
            ).order_by(ProjectVideoRecord.sequence_number, ProjectVideoRecord.created_at)).all()
            return [{column.name: getattr(row, column.name) for column in ProjectVideoRecord.__table__.columns}
                    for row in rows]

    def backfill_real_capture_analyses(self) -> int:
        """Attach older game sessions with captions to selectable project entries."""
        created = 0
        with self.Session.begin() as db:
            sessions = db.scalars(
                select(SessionRecord).where(
                    SessionRecord.source_type == "game",
                    SessionRecord.project_video_id.is_(None),
                    select(EventRecord.event_id).where(
                        EventRecord.session_id == SessionRecord.session_id).exists(),
                ).order_by(SessionRecord.project_id, SessionRecord.created_at,
                           SessionRecord.session_id)
            ).all()
            next_sequence: dict[str, int] = {}
            next_capture_number: dict[str, int] = {}
            for session in sessions:
                project_id = session.project_id
                if db.get(DubbingProject, project_id) is None:
                    continue
                if project_id not in next_sequence:
                    next_sequence[project_id] = int(db.scalar(
                        select(func.max(ProjectVideoRecord.sequence_number)).where(
                            ProjectVideoRecord.project_id == project_id)) or 0)
                    next_capture_number[project_id] = int(db.scalar(
                        select(func.count(ProjectVideoRecord.project_video_id)).where(
                            ProjectVideoRecord.project_id == project_id,
                            ProjectVideoRecord.source_type == "game")) or 0)
                next_sequence[project_id] += 1
                next_capture_number[project_id] += 1
                started_at = session.created_at.replace(tzinfo=timezone.utc).astimezone() \
                    if session.created_at.tzinfo is None else session.created_at.astimezone()
                video_id = "VID_" + uuid.uuid4().hex[:20].upper()
                db.add(ProjectVideoRecord(
                    project_video_id=video_id, project_id=project_id,
                    sequence_number=next_sequence[project_id],
                    title=f"Captura real {next_capture_number[project_id]} - {started_at:%d/%m/%Y %H:%M}",
                    source_type="game", source_uri=session.source_uri,
                    source_key=f"game-capture:{session.session_id}",
                    duration_seconds=None, block_duration_seconds=1200,
                    first_session_id=session.session_id, status="ready",
                    metadata_json={"started_at": started_at.isoformat(), "legacy_session": True},
                    created_at=utc_now(), updated_at=utc_now(),
                ))
                session.project_video_id = video_id
                created += 1
        return created

    def project_video(self, project_video_id: str, project_id: str | None = None) -> dict | None:
        selected_project = project_id or scoped_project_id()
        with self.Session() as db:
            row = db.get(ProjectVideoRecord, project_video_id)
            if row and selected_project and row.project_id != selected_project:
                row = None
            return ({column.name: getattr(row, column.name) for column in ProjectVideoRecord.__table__.columns}
                    if row else None)

    def create_project_video(self, project_id: str, source_type: str, source_uri: str,
                             source_key: str, title: str = "", duration_seconds: float | None = None,
                             block_duration_seconds: float = 1200, status: str = "planned",
                             metadata: dict | None = None) -> dict:
        now = utc_now()
        video_id = "VID_" + uuid.uuid4().hex[:20].upper()
        with self.Session.begin() as db:
            if db.get(DubbingProject, project_id) is None:
                raise KeyError(project_id)
            next_number = int(db.scalar(select(func.max(ProjectVideoRecord.sequence_number)).where(
                ProjectVideoRecord.project_id == project_id
            )) or 0) + 1
            row = ProjectVideoRecord(
                project_video_id=video_id, project_id=project_id, sequence_number=next_number,
                title=str(title or "").strip()[:240], source_type=source_type,
                source_uri=str(source_uri or "").strip(), source_key=str(source_key or "")[:512],
                duration_seconds=duration_seconds, block_duration_seconds=float(block_duration_seconds),
                first_session_id=None, status=status, metadata_json=metadata or {},
                created_at=now, updated_at=now,
            )
            db.add(row)
        return self.project_video(video_id, project_id) or {}

    def update_project_video(self, project_video_id: str, changes: dict,
                             project_id: str | None = None) -> dict | None:
        allowed = {"title", "source_uri", "source_key", "duration_seconds", "block_duration_seconds",
                   "first_session_id", "status", "metadata_json"}
        with self.Session.begin() as db:
            row = db.get(ProjectVideoRecord, project_video_id)
            selected_project = project_id or scoped_project_id()
            if not row or (selected_project and row.project_id != selected_project):
                return None
            for key, value in changes.items():
                if key in allowed:
                    setattr(row, key, value)
            row.updated_at = utc_now()
        return self.project_video(project_video_id, project_id)

    def delete_project_video(self, project_video_id: str, project_id: str | None = None) -> bool:
        with self.Session.begin() as db:
            row = db.get(ProjectVideoRecord, project_video_id)
            selected_project = project_id or scoped_project_id()
            if not row or (selected_project and row.project_id != selected_project):
                return False
            if db.scalar(select(SessionRecord.session_id).where(
                SessionRecord.project_video_id == project_video_id
            ).limit(1)):
                return False
            db.delete(row)
            return True

    def delete_project_video_with_data(self, project_video_id: str, project_id: str) -> dict:
        """Remove a project part and its capture data, but never the user's source video."""
        active_states = {"queued", "downloading", "preparing", "running", "processing",
                         "pausing", "paused", "stopping"}
        with self.Session() as db:
            video = db.get(ProjectVideoRecord, project_video_id)
            if video is None or video.project_id != project_id:
                raise KeyError(project_video_id)
            sessions = db.scalars(select(SessionRecord).where(
                SessionRecord.project_id == project_id,
                SessionRecord.project_video_id == project_video_id,
            ).order_by(SessionRecord.created_at.desc(), SessionRecord.session_id.desc())).all()
            if any(session.state in active_states for session in sessions):
                raise ValueError("Encerre a captura ou o download desta parte antes de excluí-la.")
            session_ids = [session.session_id for session in sessions]
            video_library = (Path(__file__).resolve().parents[1] / "videos").resolve()
            downloaded_files = set()
            for session in sessions:
                if session.source_type != "youtube":
                    continue
                downloaded_path = (session.config_json or {}).get("downloaded_path")
                if downloaded_path:
                    candidate = Path(downloaded_path).resolve()
                    if candidate.parent == video_library:
                        downloaded_files.add(candidate)
            if session_ids and db.scalar(select(FineSweepRun.run_id).where(
                FineSweepRun.session_id.in_(session_ids), FineSweepRun.state == "running",
            ).limit(1)):
                raise ValueError("Aguarde o pente fino desta parte terminar antes de excluí-la.")
            if session_ids and db.scalar(select(TtsJob.job_id).join(
                AudioTake, AudioTake.take_id == TtsJob.take_id,
            ).join(CaptureLink, CaptureLink.occurrence_id == AudioTake.occurrence_id).where(
                CaptureLink.session_id.in_(session_ids), TtsJob.status == "generating",
            ).limit(1)):
                raise ValueError("Há uma dublagem em geração nesta parte. Aguarde a fila antes de excluí-la.")
            session_dirs = [self._session_asset_dir_for_row(session) for session in sessions]

        removed = []
        for session_id in session_ids:
            removed.append(self.delete_capture_session(session_id))
        if not self.delete_project_video(project_video_id, project_id):
            raise RuntimeError("A parte ainda possui sessões vinculadas; atualize e tente novamente.")

        data_root = self.sessions_root.parent.resolve()
        projects_root = (data_root / "projects").resolve()
        sessions_root = self.sessions_root.resolve()
        cleanup_errors = []
        for directory in session_dirs:
            if not (directory.is_relative_to(projects_root) or directory.is_relative_to(sessions_root)):
                continue
            try:
                if directory.is_dir():
                    shutil.rmtree(directory)
            except OSError as exc:
                cleanup_errors.append(f"{directory.name}: {exc}")
        deleted_video_files = 0
        with self.Session() as db:
            remaining_paths = {
                str(Path(path).resolve())
                for session in db.scalars(select(SessionRecord)).all()
                for path in ((session.config_json or {}).get("downloaded_path"),)
                if path
            }
            remaining_paths.update(
                str(Path(video.source_uri).resolve())
                for video in db.scalars(select(ProjectVideoRecord).where(
                    ProjectVideoRecord.source_type == "file")).all()
                if video.source_uri
            )
        for path in downloaded_files:
            if str(path) in remaining_paths:
                continue
            try:
                path.unlink(missing_ok=True)
                Path(str(path) + ".json").unlink(missing_ok=True)
                deleted_video_files += 1
            except OSError as exc:
                cleanup_errors.append(f"{path.name}: {exc}")
        return {
            "deleted": True,
            "project_video_id": project_video_id,
            "deleted_sessions": len(removed),
            "deleted_events": sum(item["deleted_events"] for item in removed),
            "deleted_occurrences": sum(item["deleted_occurrences"] for item in removed),
            "deleted_takes": sum(item["deleted_takes"] for item in removed),
            "deleted_video_files": deleted_video_files,
            "cleanup_errors": cleanup_errors,
        }

    def ensure_project_video(self, source_type: str, source_uri: str, config: dict,
                             block_duration_seconds: float = 1200) -> str:
        project_id = scoped_project_id() or "replaced"
        source_key, canonical_uri = self._legacy_video_identity(source_type, source_uri, config)
        with self.Session.begin() as db:
            existing = db.scalar(select(ProjectVideoRecord).where(
                ProjectVideoRecord.project_id == project_id,
                ProjectVideoRecord.source_key == source_key,
            ).order_by(ProjectVideoRecord.sequence_number).limit(1))
            if existing:
                if not existing.first_session_id:
                    existing.status = "ready"
                    existing.first_session_id = None
                return existing.project_video_id
            next_number = int(db.scalar(select(func.max(ProjectVideoRecord.sequence_number)).where(
                ProjectVideoRecord.project_id == project_id
            )) or 0) + 1
            video_id = "VID_" + uuid.uuid4().hex[:20].upper()
            title = str(config.get("video_title") or "").strip()
            if not title:
                title = Path(canonical_uri).stem if source_type == "file" else canonical_uri
            duration = float(config.get("video_duration") or 0) or None
            block_duration = float(config.get("block_duration_requested") or block_duration_seconds)
            db.add(ProjectVideoRecord(
                project_video_id=video_id, project_id=project_id, sequence_number=next_number,
                title=title[:240], source_type=source_type, source_uri=canonical_uri,
                source_key=source_key[:512], duration_seconds=duration,
                block_duration_seconds=block_duration, first_session_id=None,
                status="preparing" if source_type == "youtube" else "ready",
                metadata_json={}, created_at=utc_now(), updated_at=utc_now(),
            ))
            return video_id

    def set_session_state(self, session_id: str, state: str, error: str | None = None) -> None:
        with self.Session.begin() as db:
            row = db.get(SessionRecord, session_id)
            if row:
                row.state = state
                row.error = error
                if state in {"complete", "failed", "stopped"}:
                    row.completed_at = utc_now()
                else:
                    row.completed_at = None

    def update_session_config(self, session_id: str, config: dict) -> None:
        with self.Session.begin() as db:
            row = db.get(SessionRecord, session_id)
            if row:
                row.config_json = config

    @staticmethod
    def _runtime_resume_candidate_rows(db, session_id: str, candidate_ids: set[str]) -> list[EventRecord]:
        if not candidate_ids:
            return []
        rows = db.scalars(select(EventRecord).where(
            EventRecord.session_id == session_id,
            EventRecord.event_id.in_(candidate_ids),
            EventRecord.region_id.is_not(None),
            EventRecord.review_status.not_in(["discarded", "merged"]),
            EventRecord.merged_into.is_(None),
        )).all()
        return [row for row in rows if row.end_time is None or row.truncated]

    def persist_runtime_checkpoint(self, session_id: str, checkpoint: dict,
                                   candidate_event_ids: list[str] | None = None) -> dict:
        """Save a live-capture checkpoint and its still-reconcilable open events."""
        result = dict(checkpoint)
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None:
                raise KeyError(session_id)
            previous = dict((session.config_json or {}).get("runtime_checkpoint") or {})
            requested_ids = (set(map(str, candidate_event_ids)) if candidate_event_ids is not None else
                             set(map(str, previous.get("interrupted_event_ids") or [])))
            open_rows = db.scalars(select(EventRecord).where(
                EventRecord.session_id == session_id, EventRecord.end_time.is_(None),
                EventRecord.region_id.is_not(None), EventRecord.review_status.not_in(["discarded", "merged"]),
                EventRecord.merged_into.is_(None),
            )).all()
            requested_ids.update(row.event_id for row in open_rows)
            candidates = self._runtime_resume_candidate_rows(db, session_id, requested_ids)
            result["interrupted_event_ids"] = sorted(row.event_id for row in candidates)
            config = dict(session.config_json or {})
            config["runtime_checkpoint"] = result
            session.config_json = config
            duration = max(1.0, float(result.get("source_time") or 0.0) + 1.0)
            if duration > float(session.requested_duration or 0):
                session.requested_duration = duration
                config["duration"] = duration
                session.config_json = config
        return result

    def prepare_runtime_resume(self, session_id: str, config: dict, checkpoint: dict) -> dict:
        """Atomically preserve interrupted dialogue IDs and close their open rows at the cursor."""
        result = dict(checkpoint)
        cursor = max(0.0, float(result.get("source_time") or 0.0))
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None:
                raise KeyError(session_id)
            previous = dict((session.config_json or {}).get("runtime_checkpoint") or {})
            requested_ids = set(map(str, result.get("interrupted_event_ids") if
                                    "interrupted_event_ids" in result else
                                    previous.get("interrupted_event_ids") or []))
            open_rows = db.scalars(select(EventRecord).where(
                EventRecord.session_id == session_id, EventRecord.end_time.is_(None),
                EventRecord.review_status != "merged", EventRecord.merged_into.is_(None),
            )).all()
            candidate_open_rows = [row for row in open_rows if row.region_id and
                                   row.review_status not in {"discarded", "merged"}]
            requested_ids.update(row.event_id for row in candidate_open_rows)
            candidates = self._runtime_resume_candidate_rows(db, session_id, requested_ids)
            result["interrupted_event_ids"] = sorted(row.event_id for row in candidates)
            for row in open_rows:
                row.end_time = max(float(row.start_time), cursor)
                row.truncated = True
                row.updated_at = utc_now()
            updated_config = dict(config)
            updated_config["runtime_checkpoint"] = result
            session.config_json = updated_config
            duration = max(1.0, cursor + 1.0)
            if duration > float(session.requested_duration or 0):
                session.requested_duration = duration
                updated_config["duration"] = duration
                session.config_json = updated_config
        return result

    def save_runtime_resume_candidates(self, session_id: str, candidate_event_ids: list[str]) -> list[str]:
        """Persist candidate consumption immediately, before the next periodic checkpoint."""
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None:
                raise KeyError(session_id)
            config = dict(session.config_json or {})
            checkpoint = dict(config.get("runtime_checkpoint") or {})
            if checkpoint.get("version") != 1:
                return []
            requested_ids = set(map(str, candidate_event_ids or []))
            open_rows = db.scalars(select(EventRecord).where(
                EventRecord.session_id == session_id, EventRecord.end_time.is_(None),
                EventRecord.region_id.is_not(None), EventRecord.review_status.not_in(["discarded", "merged"]),
                EventRecord.merged_into.is_(None),
            )).all()
            requested_ids.update(row.event_id for row in open_rows)
            candidates = self._runtime_resume_candidate_rows(db, session_id, requested_ids)
            ids = sorted(row.event_id for row in candidates)
            checkpoint["interrupted_event_ids"] = ids
            config["runtime_checkpoint"] = checkpoint
            session.config_json = config
            return ids

    @staticmethod
    def _same_interrupted_event(row: EventRecord, draft: dict) -> bool:
        if not row.region_id or str(row.region_id) != str(draft.get("region_id") or ""):
            return False
        if row.end_time is not None:
            resume_gap = float(draft.get("start_time") or 0.0) - float(row.end_time)
            if not -0.35 <= resume_gap <= DubSyncStore._MAX_RUNTIME_RESUME_GAP_SECONDS:
                return False
        old_text = normalize_text(row.original_text or row.processed_text or "")
        new_text = normalize_text(draft.get("original_text") or draft.get("processed_text") or "")
        if not old_text or not new_text:
            return False
        similarity = ratio(old_text, new_text)
        if similarity < 94:
            return False
        old_box = tuple(row.bbox_json or ())
        new_box = tuple(draft.get("bbox_json", draft.get("bbox", ())) or ())
        if len(old_box) < 4 or len(new_box) < 4:
            return False
        ax, ay, aw, ah = map(float, old_box[:4])
        bx, by, bw, bh = map(float, new_box[:4])
        if (abs(ax - bx) > max(20.0, min(aw, bw) * 0.15) or
                abs(ay - by) > max(14.0, min(ah, bh) * 0.25) or
                not 0.55 <= aw / max(1.0, bw) <= 1.8 or
                not 0.55 <= ah / max(1.0, bh) <= 1.8):
            return False
        old_hash = str(row.text_phash or "")
        new_hash = str(draft.get("text_phash") or "")
        if old_hash and new_hash and len(old_hash) == len(new_hash):
            try:
                distance = (int(old_hash, 16) ^ int(new_hash, 16)).bit_count()
            except ValueError:
                distance = 64
            if distance <= 12:
                return True
        return similarity >= 99

    def reconnect_interrupted_event(self, session_id: str, candidate_event_ids: list[str],
                                    draft: dict) -> str | None:
        """Reopen only an explicitly checkpointed event with matching ROI and OCR evidence."""
        candidate_ids = list(dict.fromkeys(map(str, candidate_event_ids or [])))
        if not candidate_ids:
            return None
        now = utc_now()
        with self.Session.begin() as db:
            rows = db.scalars(select(EventRecord).where(
                EventRecord.session_id == session_id,
                EventRecord.event_id.in_(candidate_ids),
                EventRecord.review_status.not_in(["discarded", "merged"]),
                EventRecord.merged_into.is_(None),
            )).all()
            by_id = {row.event_id: row for row in rows}
            row = next((by_id[event_id] for event_id in candidate_ids if event_id in by_id and
                        (by_id[event_id].end_time is None or by_id[event_id].truncated) and
                        self._same_interrupted_event(by_id[event_id], draft)), None)
            if row is None:
                return None

            old_observations = list(row.ocr_observations_json or [])
            observed_keys = {(item.get("source_time"), item.get("frame_id"), item.get("kind"), item.get("text"))
                             for item in old_observations if isinstance(item, dict)}
            for item in draft.get("ocr_observations_json", draft.get("ocr_observations", [])) or []:
                if not isinstance(item, dict):
                    continue
                key = (item.get("source_time"), item.get("frame_id"), item.get("kind"), item.get("text"))
                if key not in observed_keys:
                    old_observations.append(dict(item))
                    observed_keys.add(key)

            old_assets = list(row.assets_json or [])
            for asset in old_assets:
                if isinstance(asset, dict) and asset.get("kind") in {"end", "post_250"}:
                    asset["kind"] = f"interruption_{asset['kind']}"
            old_paths = {str(item.get("path")) for item in old_assets if isinstance(item, dict) and item.get("path")}
            old_kinds = {str(item.get("kind")) for item in old_assets if isinstance(item, dict)}
            resumed_assets = list(draft.get("assets") or [])
            if draft.get("crop_path"):
                resumed_assets.append({"kind": "resume_crop_original", "path": draft["crop_path"],
                                       "image_role": "original_crop",
                                       "source_time": float(draft.get("start_time") or 0.0)})
            for asset in resumed_assets:
                if not isinstance(asset, dict) or not asset.get("path") or str(asset["path"]) in old_paths:
                    continue
                item = dict(asset)
                if str(item.get("kind") or "") in old_kinds:
                    item["kind"] = f"resume_{item['kind']}"
                old_assets.append(item)
                old_paths.add(str(item["path"]))
                old_kinds.add(str(item.get("kind") or ""))

            is_better = float(draft.get("confidence") or 0.0) >= float(row.confidence or 0.0)
            row.end_time = None
            row.truncated = False
            row.end_frame_path = None
            row.ocr_observations_json = old_observations
            row.assets_json = old_assets
            if is_better:
                row.original_text = str(draft.get("original_text") or row.original_text)
                row.processed_text = str(draft.get("processed_text") or row.processed_text or row.original_text)
                row.normalized_text = str(draft.get("normalized_text") or normalize_text(row.processed_text))
                row.confidence = float(draft.get("confidence") or row.confidence)
                row.bbox_json = list(draft.get("bbox_json", draft.get("bbox", row.bbox_json)) or row.bbox_json)
                row.text_phash = draft.get("text_phash") or row.text_phash
                row.best_frame_path = row.best_frame_path or draft.get("best_frame_path")
                row.character = row.character or draft.get("character")
                row.character_profile_id = row.character_profile_id or draft.get("character_profile_id")
            row.start_frame_path = row.start_frame_path or draft.get("start_frame_path")
            row.before_frame_path = row.before_frame_path or draft.get("before_frame_path")
            row.crop_path = row.crop_path or draft.get("crop_path")
            row.updated_at = now
            return row.event_id

    def extend_session_duration(self, session_id: str, duration: float) -> None:
        """Grow an open-ended live session timeline without changing earlier capture times."""
        with self.Session.begin() as db:
            row = db.get(SessionRecord, session_id)
            if row and float(duration) > float(row.requested_duration or 0):
                row.requested_duration = float(duration)
                config = dict(row.config_json or {})
                config["duration"] = float(duration)
                row.config_json = config

    def session(self, session_id: str) -> dict | None:
        with self.Session() as db:
            statement = select(SessionRecord).where(SessionRecord.session_id == session_id)
            project_id = scoped_project_id()
            if project_id:
                statement = statement.where(SessionRecord.project_id == project_id)
            row = db.scalar(statement)
            if not row:
                return None
            return {column.name: getattr(row, column.name) for column in SessionRecord.__table__.columns}

    def sessions(self, limit: int = 25) -> list[dict]:
        with self.Session() as db:
            statement = select(SessionRecord)
            project_id = scoped_project_id()
            if project_id:
                statement = statement.where(SessionRecord.project_id == project_id)
            rows = db.scalars(statement.order_by(SessionRecord.created_at.desc()).limit(limit)).all()
            return [{column.name: getattr(row, column.name) for column in SessionRecord.__table__.columns} for row in rows]

    def project_text_replacements(self, project_id: str | None = None) -> list[dict[str, str]]:
        active_project_id = project_id or scoped_project_id()
        if not active_project_id:
            return []
        with self.Session() as db:
            row = db.get(ProjectTextReplacementSettings, active_project_id)
            return [dict(item) for item in (row.rules_json or [])] if row else []

    def save_project_text_replacements(self, rules: object,
                                       project_id: str | None = None) -> list[dict[str, str]]:
        active_project_id = project_id or scoped_project_id()
        if not active_project_id:
            raise ValueError("Abra um projeto antes de salvar as regras OCR.")
        cleaned = clean_replacement_rules(rules)
        with self.Session.begin() as db:
            if db.get(DubbingProject, active_project_id) is None:
                raise KeyError(active_project_id)
            row = db.get(ProjectTextReplacementSettings, active_project_id)
            if row is None:
                db.add(ProjectTextReplacementSettings(project_id=active_project_id,
                                                      rules_json=cleaned, updated_at=utc_now()))
            else:
                row.rules_json = cleaned
                row.updated_at = utc_now()
        return cleaned

    def session_text_replacements(self, session_id: str) -> list[dict[str, str]]:
        with self.Session() as db:
            session = db.get(SessionRecord, session_id)
            if session is None:
                return []
            row = db.get(ProjectTextReplacementSettings, session.project_id)
            return [dict(item) for item in (row.rules_json or [])] if row else []

    def session_asset_dir(self, session_id: str) -> Path:
        """Resolve a capture directory for a session, including legacy sessions in .data/sessions."""
        with self.Session() as db:
            row = db.get(SessionRecord, session_id)
        return self._session_asset_dir_for_row(row) if row else (self.sessions_root / session_id).resolve()

    def _session_asset_dir_for_row(self, row: SessionRecord) -> Path:
        asset_root = str((row.config_json or {}).get("asset_root") or "")
        if not asset_root:
            return (self.sessions_root / row.session_id).resolve()
        data_root = self.sessions_root.parent.resolve()
        candidate = (data_root / Path(asset_root)).resolve()
        if not candidate.is_relative_to((data_root / "projects").resolve()) or candidate.name != row.session_id:
            raise ValueError("O caminho de assets da sessão não pertence a um projeto.")
        return candidate

    def markers(self, session_id: str) -> list[dict]:
        with self.Session() as db:
            rows = db.scalars(select(TimelineMarker).where(
                TimelineMarker.session_id == session_id
            ).order_by(TimelineMarker.source_time, TimelineMarker.created_at)).all()
            return [{column.name: getattr(row, column.name) for column in TimelineMarker.__table__.columns}
                    for row in rows]

    def add_marker(self, session_id: str, source_time: float, kind: str, label: str) -> dict:
        marker = TimelineMarker(marker_id=str(uuid.uuid4()), session_id=session_id,
                                source_time=float(source_time), kind=kind, label=label[:160],
                                created_at=utc_now())
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if not session or (scoped_project_id() and session.project_id != scoped_project_id()):
                raise KeyError(session_id)
            db.add(marker)
        return {column.name: getattr(marker, column.name) for column in TimelineMarker.__table__.columns}

    def delete_marker(self, marker_id: str) -> bool:
        with self.Session.begin() as db:
            marker = db.get(TimelineMarker, marker_id)
            if marker is None:
                return False
            db.delete(marker)
            return True

    def add_event(self, session_id: str, draft: dict, replace_scope: dict | None = None,
                  exclude_event_ids: list[str] | None = None) -> tuple[str, bool]:
        now = utc_now()
        bbox = draft.get("bbox_json", draft.get("bbox", []))
        if replace_scope:
            self._replace_file_events(replace_scope, float(draft["start_time"]), tuple(bbox),
                                      draft.get("region_id"), session_id)
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None or (scoped_project_id() and session.project_id != scoped_project_id()):
                raise KeyError(session_id)
            profile_id = draft.get("character_profile_id")
            character_name = self._clean_character_name(draft.get("character"))
            region_id = draft.get("region_id")
            effective_character_name = character_name
            if region_id and self._is_character_name(character_name):
                note = ("Encontrado no campo Personagem (opcional) de um evento desta ROI, "
                        f"em {float(draft['start_time']):.3f} s. Confira se o valor corresponde "
                "ao nome do personagem. Um arquivo MP3 ou WAV de referência pode ser anexado manualmente depois.")
                profile = self._ensure_roi_character_record(db, region_id, character_name, note, now,
                                                            session.project_id)
                effective_character_name = profile.alias or profile.name
                draft["character"] = effective_character_name
                profile_id = profile.character_id
                draft["character_profile_id"] = profile_id
            elif not self._is_character_name(character_name):
                profile_id = None
                draft["character_profile_id"] = None
            existing_statement = select(EventRecord).where(
                EventRecord.session_id == session_id,
                EventRecord.review_status.not_in(["discarded", "merged"]),
                EventRecord.merged_into.is_(None),
            )
            if exclude_event_ids:
                existing_statement = existing_statement.where(
                    EventRecord.event_id.not_in(set(map(str, exclude_event_ids))))
            existing = (db.scalars(existing_statement.order_by(EventRecord.start_time.desc()).limit(16)).all()
                        if session.source_type != "game" else [])
            for row in existing:
                gap = float(draft["start_time"]) - float(row.end_time or row.start_time)
                if equivalent_observation(draft.get("processed_text", draft["original_text"]),
                                          row.processed_text or row.original_text,
                                          tuple(bbox), tuple(row.bbox_json),
                                          draft["text_phash"], row.text_phash or "", gap):
                    if profile_id and row.region_id == region_id and (
                            row.character_profile_id == profile_id
                            or normalize_text(row.character or "") == normalize_text(effective_character_name)):
                        row.character_profile_id = profile_id
                        row.character = effective_character_name
                        row.updated_at = now
                    return row.event_id, True
            if session.source_type == "game":
                # Live OCR can briefly lose a still-visible subtitle (or stall while
                # processing a frame). The next reading of that same ROI must not
                # create another event until a different subtitle has appeared.
                previous = db.scalar(select(EventRecord).where(
                    EventRecord.session_id == session_id,
                    EventRecord.region_id == region_id,
                    EventRecord.merged_into.is_(None),
                ).order_by(EventRecord.sequence.desc()).limit(1))
                if previous is not None:
                    if same_live_subtitle(
                        draft.get("processed_text") or draft["original_text"],
                        previous.processed_text or previous.original_text,
                        draft.get("text_phash"), previous.text_phash,
                    ):
                        return previous.event_id, True
            last = db.scalar(select(EventRecord.sequence).where(EventRecord.session_id == session_id)
                             .order_by(EventRecord.sequence.desc()).limit(1)) or 0
            event_id = str(uuid.uuid4())
            db.add(EventRecord(event_id=event_id, session_id=session_id, sequence=int(last) + 1,
                               segment_id=draft.get("segment_id", ""), start_time=float(draft["start_time"]),
                               end_time=None, original_text=draft["original_text"],
                               processed_text=draft.get("processed_text", draft["original_text"]),
                               character=draft.get("character"),
                               character_profile_id=profile_id,
                               region_id=draft.get("region_id"),
                               ocr_observations_json=draft.get("ocr_observations", []),
                               normalized_text=draft["normalized_text"], confidence=float(draft["confidence"]),
                               bbox_json=bbox, crop_path=draft.get("crop_path"),
                               start_frame_path=draft.get("start_frame_path"),
                               before_frame_path=draft.get("before_frame_path"),
                               best_frame_path=draft.get("best_frame_path"),
                               end_frame_path=draft.get("end_frame_path"),
                               assets_json=draft.get("assets", []),
                               processing_variants_json=draft.get("processing_variants", []),
                               text_phash=draft.get("text_phash"), context_phash=draft.get("context_phash"),
                               timing_quality=draft.get("timing_quality", "exact_pts"),
                               timing_error_ms=float(draft.get("timing_error_ms", 0)),
                               captured_at=draft.get("captured_at"), frame_id=int(draft.get("frame_id", 0)),
                               created_at=now, updated_at=now))
            return event_id, False

    def add_manual_event(self, session_id: str, text_value: str, start_time: float,
                        end_time: float, character: str | None = None,
                        assets: list[dict] | None = None, frame_id: int = 0,
                        ocr_observation: dict | None = None) -> dict:
        """Persist a reviewer-authored dialogue without presenting it as OCR output."""
        now = utc_now()
        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None:
                raise KeyError(session_id)
            last = db.scalar(select(EventRecord.sequence).where(EventRecord.session_id == session_id)
                             .order_by(EventRecord.sequence.desc()).limit(1)) or 0
            event_id = str(uuid.uuid4())
            final_text = text_value.strip()
            evidence = dict(ocr_observation or {})
            original = str(evidence.get("raw_text") or final_text).strip()
            asset_list = assets or []
            for asset in evidence.get("image_assets") or []:
                if isinstance(asset, dict) and asset not in asset_list:
                    asset_list.append(asset)
            start_path = next((item["path"] for item in asset_list if item.get("kind") == "start"), None)
            confidence = float(evidence.get("confidence", 1.0)) if evidence else 1.0
            event_bbox = evidence.get("bbox") if isinstance(evidence.get("bbox"), list) else []
            event_frame_id = int(evidence.get("frame_id", frame_id)) if evidence else int(frame_id)
            timing_quality = str(evidence.get("timing_quality") or "exact_pts") if evidence else "manual"
            region_id = evidence.get("region_id") if evidence else None
            character_name = self._clean_character_name(character)
            character_profile_id = None
            if region_id and self._is_character_name(character_name):
                note = ("Associado ao criar manualmente um diálogo após OCR do nome do personagem em "
                        f"{float(evidence.get('source_time', start_time)):.3f} s.")
                profile = self._ensure_roi_character_record(
                    db, region_id, character_name, note, now, session.project_id,
                )
                character_name = profile.alias or profile.name
                character_profile_id = profile.character_id
            observation = ({
                "source": "manual_dialog_ocr",
                "text": original,
                "processed_text": str(evidence.get("processed_text") or final_text),
                "confidence": confidence,
                "source_time": evidence.get("source_time", start_time),
                "frame_id": event_frame_id,
                "timing_quality": timing_quality,
                "timing_error_ms": float(evidence.get("timing_error_ms") or 0),
                "bbox": event_bbox,
                "region_id": evidence.get("region_id"),
                "region_name": evidence.get("region_name"),
                "speaker": evidence.get("speaker"),
                "image_assets": evidence.get("image_assets") or [],
            } if evidence else {"source": "manual", "text": final_text, "confidence": None})
            row = EventRecord(
                event_id=event_id, session_id=session_id, sequence=int(last) + 1,
                segment_id="manual_ocr" if evidence else "manual",
                start_time=float(start_time), end_time=float(end_time),
                original_text=original,
                processed_text=final_text,
                ocr_observations_json=[observation],
                normalized_text=normalize_text(final_text), confidence=confidence, bbox_json=event_bbox,
                start_frame_path=start_path, best_frame_path=start_path,
                assets_json=asset_list, character=character_name or None,
                character_profile_id=character_profile_id, region_id=region_id,
                review_status="pending", truncated=False, timing_quality=timing_quality,
                timing_error_ms=float(evidence.get("timing_error_ms") or 0) if evidence else 0.0,
                frame_id=event_frame_id, created_at=now, updated_at=now,
            )
            db.add(row)
            db.add(ReviewRecord(event_id=event_id, action="manual_create",
                                details_json={"start_time": start_time, "end_time": end_time,
                                              "text": original}, created_at=now))
            return {column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}

    @staticmethod
    def _same_box(first: tuple, second: tuple) -> bool:
        if len(first) < 4 or len(second) < 4:
            return True
        ax, ay, aw, ah = map(float, first[:4])
        bx, by, bw, bh = map(float, second[:4])
        intersection = max(0.0, min(ax + aw, bx + bw) - max(ax, bx)) * max(0.0, min(ay + ah, by + bh) - max(ay, by))
        smaller = min(max(1.0, aw * ah), max(1.0, bw * bh))
        return intersection / smaller >= .18

    def _replace_file_events(self, scope: dict, start_time: float, bbox: tuple,
                             region_id: str | None, current_session_id: str) -> None:
        source_path = str(Path(scope["source_path"]).resolve(strict=False)).casefold()
        range_start, range_end = float(scope["start"]), float(scope["end"])
        removed_files: list[tuple[str, list[str]]] = []
        with self.Session.begin() as db:
            current_session = db.get(SessionRecord, current_session_id)
            if current_session is None:
                return
            sessions = db.scalars(select(SessionRecord).where(
                SessionRecord.project_id == current_session.project_id,
                SessionRecord.session_id != current_session_id,
            )).all()
            matching_sessions = []
            for session in sessions:
                config = session.config_json or {}
                candidate = config.get("downloaded_path") or config.get("path") or session.source_uri
                if not candidate:
                    continue
                if str(Path(candidate).resolve(strict=False)).casefold() == source_path:
                    matching_sessions.append(session.session_id)
            if not matching_sessions:
                return
            candidates = db.scalars(select(EventRecord).where(
                EventRecord.session_id.in_(matching_sessions),
                EventRecord.start_time >= range_start,
                EventRecord.start_time < range_end,
            )).all()
            matching_by_session: dict[str, list[EventRecord]] = {}
            for event in candidates:
                # A new OCR pass must not erase a reviewer-approved dialogue,
                # its correction, review history, or linked dubbing work.
                if event.review_status in {"accepted", "corrected"} or event.corrected_text:
                    continue
                if abs(float(event.start_time) - start_time) > 1.25:
                    continue
                if region_id and event.region_id and event.region_id != region_id:
                    continue
                if not region_id or not event.region_id:
                    if not self._same_box(tuple(event.bbox_json or ()), bbox):
                        continue
                matching_by_session.setdefault(event.session_id, []).append(event)
            selected = []
            for items in matching_by_session.values():
                nearest = min(abs(float(item.start_time) - start_time) for item in items)
                # Remove duplicate records from earlier reruns of this same occurrence,
                # while retaining a nearby but distinct line from that session.
                selected.extend(item for item in items
                                if abs(float(item.start_time) - start_time) <= nearest + 0.15)
            for event in selected:
                paths = []
                if event.crop_path:
                    paths.append(event.crop_path)
                for key in ("start_frame_path", "before_frame_path", "best_frame_path", "end_frame_path"):
                    if getattr(event, key):
                        paths.append(getattr(event, key))
                paths.extend(asset.get("path", "") for asset in (event.assets_json or []) if asset.get("path"))
                db.query(ReviewRecord).filter(ReviewRecord.event_id == event.event_id).delete(synchronize_session=False)
                db.delete(event)
                removed_files.append((event.session_id, paths))
        if removed_files:
            remaining = self.events()
            referenced: set[tuple[str, str]] = set()
            for event in remaining:
                references = [event.get(key) for key in ("crop_path", "start_frame_path", "before_frame_path", "best_frame_path", "end_frame_path")]
                references.extend(asset.get("path") for asset in (event.get("assets_json") or []))
                referenced.update((event["session_id"], value) for value in references if value)
            for old_session_id, paths in removed_files:
                session_dir = self.session_asset_dir(old_session_id)
                for relative in set(paths):
                    if (old_session_id, relative) in referenced:
                        continue
                    path = (session_dir / relative).resolve()
                    if path.is_relative_to(session_dir) and path.is_file():
                        path.unlink(missing_ok=True)

    def finish_event(self, event_id: str, end_time: float, truncated: bool = False,
                     ocr_update: dict | None = None) -> None:
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if row and row.merged_into is None:
                row.end_time = max(row.start_time, float(row.end_time or row.start_time), float(end_time))
                row.truncated = bool(truncated)
                if ocr_update:
                    for key in ("original_text", "processed_text", "normalized_text", "confidence", "bbox_json",
                                "ocr_observations_json", "text_phash", "crop_path",
                                "best_frame_path", "assets_json"):
                        if key in ocr_update:
                            setattr(row, key, ocr_update[key])
                row.updated_at = utc_now()

    def add_event_assets(self, event_id: str, assets: list[dict]) -> None:
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if row:
                row.assets_json = assets
                row.end_frame_path = next((item["path"] for item in assets if item["kind"] == "end"), None)
                row.updated_at = utc_now()

    def set_split_assets(self, first_id: str, second_id: str,
                         first_assets: list[dict], second_assets: list[dict],
                         second_crop_path: str) -> None:
        with self.Session.begin() as db:
            first = db.get(EventRecord, first_id)
            second = db.get(EventRecord, second_id)
            if not first or not second:
                raise KeyError(first_id if not first else second_id)
            first.assets_json = first_assets
            first.end_frame_path = next((item["path"] for item in first_assets if item["kind"] == "end"), None)
            second.assets_json = second_assets
            second.crop_path = second_crop_path
            second.start_frame_path = next((item["path"] for item in second_assets if item["kind"] == "start"), None)
            second.before_frame_path = next((item["path"] for item in second_assets if item["kind"] == "pre_250"), None)
            second.best_frame_path = next((item["path"] for item in second_assets if item["kind"] == "best"), None)
            second.end_frame_path = next((item["path"] for item in second_assets if item["kind"] == "end"), None)
            first.updated_at = second.updated_at = utc_now()

    def events(self, session_id: str | None = None, status: str | None = None,
               min_confidence: float | None = None, character: str | None = None,
               emotion: str | None = None) -> list[dict]:
        with self.Session() as db:
            statement = select(EventRecord).where(EventRecord.review_status != "merged")
            project_id = scoped_project_id()
            if project_id:
                statement = statement.join(SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                    SessionRecord.project_id == project_id)
            if session_id:
                statement = statement.where(EventRecord.session_id == session_id)
            if status == "low-confidence":
                statement = statement.where(EventRecord.review_status == "pending",
                                           EventRecord.confidence < 0.68)
            elif status:
                statement = statement.where(EventRecord.review_status == status)
            if min_confidence is not None:
                statement = statement.where(EventRecord.confidence >= min_confidence)
            if character == "__none__":
                statement = statement.where(or_(EventRecord.character.is_(None), EventRecord.character == ""))
            elif character is not None:
                statement = statement.where(EventRecord.character == character)
            if emotion == "__none__":
                statement = statement.where(or_(EventRecord.emotion.is_(None), EventRecord.emotion == ""))
            elif emotion is not None:
                statement = statement.where(EventRecord.emotion == emotion)
            rows = db.scalars(statement.order_by(EventRecord.start_time, EventRecord.sequence)).all()
            return [{column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}
                    for row in rows]

    def match_dialogue_catalog(self, ocr_text: str, project_id: str,
                               character_hint: str | None = None) -> dict | None:
        """Suggest the closest routed dialogue in one project; never writes data."""
        if not str(ocr_text or "").strip() or not str(project_id or "").strip():
            return None
        grouped: dict[str, dict] = {}
        with self.Session() as db:
            rows = db.execute(
                select(DialogueLine, DubbingCharacter, DialogueOccurrence.occurrence_id)
                .join(DialogueOccurrence, DialogueOccurrence.line_id == DialogueLine.line_id)
                .outerjoin(DubbingCharacter, DubbingCharacter.character_id == DialogueLine.character_id)
                .where(DialogueLine.project_id == str(project_id))
                .order_by(DialogueLine.line_id, DialogueOccurrence.created_at,
                          DialogueOccurrence.occurrence_id)
            ).all()
            for line, character, occurrence_id in rows:
                candidate = grouped.get(line.line_id)
                if candidate is None:
                    aliases = character.aliases_json if character and isinstance(character.aliases_json, list) else []
                    candidate = {
                        "line_id": line.line_id,
                        "source_text": line.source_text,
                        "dub_text": line.dub_text,
                        "character": (character.display_name or character.name) if character else "",
                        "character_aliases": [character.name, *aliases] if character else [],
                        "occurrence_count": 0,
                        "occurrence_ids": [],
                    }
                    grouped[line.line_id] = candidate
                candidate["occurrence_count"] += 1
                if len(candidate["occurrence_ids"]) < 5:
                    candidate["occurrence_ids"].append(occurrence_id)
        return best_dialogue_match(ocr_text, grouped.values(), character_hint)

    def event_occurrence_ids(self, event_ids: list[str]) -> dict[str, list[str]]:
        ids = list(dict.fromkeys(str(event_id) for event_id in event_ids if event_id))
        result = {event_id: [] for event_id in ids}
        if not ids:
            return result
        with self.Session() as db:
            # Keep the IN list below SQLite's bind-parameter limit for large projects.
            for start in range(0, len(ids), 400):
                chunk = ids[start:start + 400]
                rows = db.execute(
                    select(CaptureLink.event_id, DialogueOccurrence.occurrence_id)
                    .join(DialogueOccurrence, DialogueOccurrence.occurrence_id == CaptureLink.occurrence_id)
                    .where(CaptureLink.event_id.in_(chunk))
                    .order_by(CaptureLink.event_id, CaptureLink.created_at)
                ).all()
                for event_id, occurrence_id in rows:
                    values = result.setdefault(event_id, [])
                    if occurrence_id not in values:
                        values.append(occurrence_id)
        return result

    def event_game_trigger_ids(self, event_ids: list[str]) -> dict[str, list[str]]:
        """Expose game IDs only when a captured event is linked to game dialogue data."""
        ids = list(dict.fromkeys(str(event_id) for event_id in event_ids if event_id))
        result: dict[str, list[str]] = {event_id: [] for event_id in ids}
        if not ids:
            return result
        with self.Session() as db:
            for start in range(0, len(ids), 400):
                rows = db.execute(
                    select(CaptureLink.event_id, DialogueOccurrence.runtime_trigger_id)
                    .join(DialogueOccurrence, DialogueOccurrence.occurrence_id == CaptureLink.occurrence_id)
                    .where(CaptureLink.event_id.in_(ids[start:start + 400]),
                           DialogueOccurrence.runtime_trigger_id.is_not(None))
                ).all()
                for event_id, trigger_id in rows:
                    if trigger_id and trigger_id not in result[event_id]:
                        result[event_id].append(trigger_id)
        return result

    def event_filter_options(self, session_id: str | None = None) -> dict:
        with self.Session() as db:
            statement = select(EventRecord.character, EventRecord.emotion).where(
                EventRecord.review_status != "merged",
            )
            project_id = scoped_project_id()
            if project_id:
                statement = statement.join(SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                    SessionRecord.project_id == project_id)
            if session_id:
                statement = statement.where(EventRecord.session_id == session_id)
            rows = db.execute(statement).all()
        characters = sorted({str(character).strip() for character, _ in rows if character and str(character).strip()},
                            key=str.casefold)
        emotions = sorted({str(emotion).strip() for _, emotion in rows if emotion and str(emotion).strip()},
                          key=str.casefold)
        return {"characters": characters, "emotions": emotions,
                "has_unassigned_character": any(not character for character, _ in rows),
                "has_unassigned_emotion": any(not emotion for _, emotion in rows)}

    def event_status_summary(self, session_id: str | None = None) -> dict:
        """Count dialogue review states without depending on the current list filters."""
        green = func.coalesce(func.sum(case(
            (EventRecord.review_status.in_(("accepted", "corrected")), 1), else_=0)), 0)
        pending = func.coalesce(func.sum(case(
            ((EventRecord.review_status == "pending") & (EventRecord.confidence >= 0.68), 1), else_=0)), 0)
        low_confidence = func.coalesce(func.sum(case(
            ((EventRecord.review_status == "pending") & (EventRecord.confidence < 0.68), 1), else_=0)), 0)
        discarded = func.coalesce(func.sum(case(
            (EventRecord.review_status == "discarded", 1), else_=0)), 0)
        missing_character = func.coalesce(func.sum(case((and_(
            EventRecord.review_status != "discarded",
            or_(EventRecord.character.is_(None), func.trim(EventRecord.character) == ""),
        ), 1), else_=0)), 0)
        with self.Session() as db:
            statement = select(func.count(), green, pending, low_confidence, discarded,
                               missing_character).where(
                EventRecord.review_status != "merged")
            project_id = scoped_project_id()
            if project_id:
                statement = statement.join(SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                    SessionRecord.project_id == project_id)
            if session_id:
                statement = statement.where(EventRecord.session_id == session_id)
            total, green_count, pending_count, low_count, discarded_count, missing_character_count = \
                db.execute(statement).one()
            return {
                "total": int(total or 0),
                "green": int(green_count or 0),
                "pending": int(pending_count or 0),
                "low_confidence": int(low_count or 0),
                "discarded": int(discarded_count or 0),
                "missing_character": int(missing_character_count or 0),
            }

    @staticmethod
    def _replacement_rows(db):
        project_id = scoped_project_id()
        if not project_id:
            raise ValueError("Abra um projeto antes de substituir textos.")
        return db.scalars(select(EventRecord).join(
            SessionRecord, SessionRecord.session_id == EventRecord.session_id,
        ).where(
            SessionRecord.project_id == project_id,
            EventRecord.review_status.not_in(("discarded", "merged")),
            EventRecord.merged_into.is_(None),
        ).order_by(EventRecord.start_time, EventRecord.sequence)).all()

    @staticmethod
    def _replacement_text(event: EventRecord) -> str:
        if event.corrected_text is not None:
            return event.corrected_text
        return event.processed_text or event.original_text or ""

    def preview_project_text_replacement(self, find_text: str, replace_text: str) -> dict:
        if not find_text or not find_text.strip():
            raise ValueError("Informe o texto que deseja localizar.")
        matches = []
        occurrences = 0
        lines_by_id: dict[str, DialogueLine] = {}
        with self.Session() as db:
            rows = self._replacement_rows(db)
            for event in rows:
                before = self._replacement_text(event)
                count = before.count(find_text)
                after = before.replace(find_text, replace_text)
                if not count or after == before:
                    continue
                occurrences += count
                matches.append({
                    "event_id": event.event_id, "sequence": event.sequence,
                    "session_id": event.session_id, "start_time": event.start_time,
                    "before": before, "after": after, "occurrences": count,
                })
                links = db.scalars(select(CaptureLink).where(CaptureLink.event_id == event.event_id)).all()
                for link in links:
                    occurrence = db.get(DialogueOccurrence, link.occurrence_id)
                    line = db.get(DialogueLine, occurrence.line_id) if occurrence else None
                    if line and line.project_id == scoped_project_id() and find_text in (line.dub_text or ""):
                        lines_by_id[line.line_id] = line
            examples = matches[:8]
            return {
                "dialogues": len(matches), "occurrences": occurrences,
                "dubbing_lines": len(lines_by_id), "examples": examples,
                "total_dialogues": len(rows),
            }

    def replace_project_dialogue_text(self, find_text: str, replace_text: str) -> dict:
        if not find_text or not find_text.strip():
            raise ValueError("Informe o texto que deseja localizar.")
        now = utc_now()
        changed = 0
        occurrences = 0
        updated_lines: set[str] = set()
        with self.Session.begin() as db:
            rows = self._replacement_rows(db)
            for event in rows:
                before = self._replacement_text(event)
                count = before.count(find_text)
                after = before.replace(find_text, replace_text)
                if not count or after == before:
                    continue
                event.corrected_text = after
                event.review_status = "corrected"
                event.updated_at = now
                changed += 1
                occurrences += count
                db.add(ReviewRecord(
                    event_id=event.event_id, action="bulk_replace",
                    details_json={"find_text": find_text, "replace_text": replace_text,
                                  "occurrences": count}, created_at=now,
                ))
                links = db.scalars(select(CaptureLink).where(CaptureLink.event_id == event.event_id)).all()
                for link in links:
                    occurrence = db.get(DialogueOccurrence, link.occurrence_id)
                    line = db.get(DialogueLine, occurrence.line_id) if occurrence else None
                    if not line or line.project_id != scoped_project_id() or line.line_id in updated_lines:
                        continue
                    if find_text in (line.dub_text or ""):
                        line.dub_text = line.dub_text.replace(find_text, replace_text)
                        line.editorial_status = "corrected"
                        line.updated_at = now
                        updated_lines.add(line.line_id)
        return {"dialogues": changed, "occurrences": occurrences,
                "dubbing_lines": len(updated_lines)}

    def bulk_accept(self, event_ids: list[str]) -> int:
        return self._bulk_set_review_status(event_ids, "accepted", "bulk_accept")

    def bulk_discard(self, event_ids: list[str]) -> int:
        return self._bulk_set_review_status(event_ids, "discarded", "bulk_discard")

    def bulk_reopen(self, event_ids: list[str]) -> int:
        """Undo a review: the dialogue goes back to pending, keeping any corrected text."""
        return self._bulk_set_review_status(event_ids, "pending", "bulk_reopen")

    def _bulk_set_review_status(self, event_ids: list[str], status: str, action: str) -> int:
        unique_ids = list(dict.fromkeys(event_ids))
        if not unique_ids:
            raise ValueError("Selecione pelo menos um evento.")
        now = utc_now()
        with self.Session.begin() as db:
            rows = [db.get(EventRecord, event_id) for event_id in unique_ids]
            project_id = scoped_project_id()
            if project_id and any(row is not None and
                                  (session := db.get(SessionRecord, row.session_id)) is not None and
                                  session.project_id != project_id for row in rows):
                raise KeyError("dialogue event belongs to another project")
            if any(row is None for row in rows):
                missing = unique_ids[next(index for index, row in enumerate(rows) if row is None)]
                raise KeyError(missing)
            for row in rows:
                previous = row.review_status
                row.review_status = status
                row.updated_at = now
                db.add(ReviewRecord(event_id=row.event_id, action=action,
                                    details_json={"source": "event_list", "previous_status": previous},
                                    created_at=now))
        return len(unique_ids)

    def event(self, event_id: str) -> dict | None:
        with self.Session() as db:
            statement = select(EventRecord).where(EventRecord.event_id == event_id)
            project_id = scoped_project_id()
            if project_id:
                statement = statement.join(SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                    SessionRecord.project_id == project_id)
            row = db.scalar(statement)
            return ({column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}
                    if row else None)

    @staticmethod
    def _event_asset_paths(row: EventRecord) -> set[str]:
        paths = {str(value) for value in (row.crop_path, row.start_frame_path, row.before_frame_path,
                                          row.best_frame_path, row.end_frame_path) if value}
        for asset in row.assets_json or []:
            if isinstance(asset, dict) and asset.get("path"):
                paths.add(str(asset["path"]))
        return paths

    def _remaining_event_asset_paths(self) -> set[Path]:
        with self.Session() as db:
            rows = db.scalars(select(EventRecord)).all()
            references = [(row.session_id, value) for row in rows
                          for value in self._event_asset_paths(row)]
        resolved: set[Path] = set()
        for session_id, value in references:
            try:
                raw = Path(value)
                session_root = self.session_asset_dir(session_id)
                candidate = raw.resolve(strict=False) if raw.is_absolute() else (session_root / raw).resolve(strict=False)
                resolved.add(candidate)
            except (OSError, RuntimeError, ValueError):
                continue
        return resolved

    def permanently_delete_event(self, event_id: str) -> dict:
        """Delete one dialogue and its now-unshared review/dubbing records and files."""
        event_paths: set[str] = set()
        take_paths: set[str] = set()
        session_id = ""
        session_root = self.sessions_root
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if not row:
                raise KeyError(event_id)
            session_id = row.session_id
            session = db.get(SessionRecord, session_id)
            if session:
                session_root = self._session_asset_dir_for_row(session)
            event_paths = self._event_asset_paths(row)

            # If the selected event was a merged result, restore its source entries as separate dialogs.
            merged_sources = db.scalars(select(EventRecord).where(EventRecord.merged_into == event_id)).all()
            for source in merged_sources:
                source.merged_into = None
                source.review_status = "pending"
                source.updated_at = utc_now()

            links = db.scalars(select(CaptureLink).where(CaptureLink.event_id == event_id)).all()
            occurrence_ids = list(dict.fromkeys(link.occurrence_id for link in links))
            db.execute(delete(CaptureLink).where(CaptureLink.event_id == event_id))

            for occurrence_id in occurrence_ids:
                still_linked = db.scalar(select(CaptureLink.capture_link_id).where(
                    CaptureLink.occurrence_id == occurrence_id,
                ).limit(1))
                if still_linked:
                    continue
                takes = db.scalars(select(AudioTake).where(
                    AudioTake.occurrence_id == occurrence_id,
                )).all()
                take_ids = [take.take_id for take in takes]
                jobs = db.scalars(select(TtsJob).where(TtsJob.take_id.in_(take_ids or [""]))).all()
                if any(job.status == "generating" for job in jobs):
                    raise ValueError("A fala tem um take em geração. Cancele ou aguarde a fila antes de excluí-la definitivamente.")
                for take in takes:
                    take_paths.update(path for path in (take.audio_master_path, take.audio_preview_path) if path)
                self._preserve_runtime_test_references(db, occurrence_id, take_ids)
                db.execute(delete(TtsJob).where(TtsJob.take_id.in_(take_ids or [""])))
                db.execute(delete(AudioTakeReview).where(AudioTakeReview.occurrence_id == occurrence_id))
                db.execute(delete(AudioTake).where(AudioTake.occurrence_id == occurrence_id))
                occurrence = db.get(DialogueOccurrence, occurrence_id)
                if occurrence:
                    line_id = occurrence.line_id
                    db.delete(occurrence)
                    remaining_occurrence = db.scalar(select(DialogueOccurrence.occurrence_id).where(
                        DialogueOccurrence.line_id == line_id,
                    ).limit(1))
                    if not remaining_occurrence:
                        line = db.get(DialogueLine, line_id)
                        if line:
                            db.delete(line)

            db.execute(delete(ReviewRecord).where(ReviewRecord.event_id == event_id))
            for run in db.scalars(select(FineSweepRun)).all():
                findings = run.findings_json or []
                filtered = [item for item in findings if not isinstance(item, dict)
                            or item.get("event_id") != event_id]
                if len(filtered) != len(findings):
                    run.findings_json = filtered
            db.delete(row)

        remaining_event_paths = self._remaining_event_asset_paths()
        for value in event_paths:
            try:
                raw = Path(value)
                path = raw.resolve(strict=False) if raw.is_absolute() else (session_root / raw).resolve(strict=False)
                if path.is_relative_to(session_root) and path not in remaining_event_paths:
                    path.unlink(missing_ok=True)
            except (OSError, RuntimeError, ValueError):
                continue

        with self.Session() as db:
            remaining_take_paths = {str(path) for take in db.scalars(select(AudioTake)).all()
                                    for path in (take.audio_master_path, take.audio_preview_path) if path}
        data_root = self.sessions_root.parent.resolve()
        for value in take_paths:
            try:
                relative = Path(value)
                path = relative.resolve(strict=False) if relative.is_absolute() else (data_root / relative).resolve(strict=False)
                if not path.is_relative_to(data_root):
                    continue
                normalized_value = path.relative_to(data_root).as_posix()
                if normalized_value not in remaining_take_paths:
                    path.unlink(missing_ok=True)
            except (OSError, RuntimeError, ValueError):
                continue
        return {"deleted": True, "event_id": event_id, "restored_merged_sources": len(merged_sources)}

    def permanently_delete_events(self, event_ids: list[str]) -> dict:
        """Atomically delete selected dialogues and their now-unshared dubbing data."""
        unique_ids = list(dict.fromkeys(str(value) for value in event_ids if value))
        if not unique_ids:
            raise ValueError("Selecione pelo menos um diálogo.")
        if len(unique_ids) > 5000:
            raise ValueError("A seleção excede o limite de 5.000 diálogos.")

        take_paths: set[str] = set()
        event_paths_by_session: dict[str, set[str]] = {}
        session_roots: dict[str, Path] = {}
        project_id = scoped_project_id()
        with self.Session.begin() as db:
            statement = select(EventRecord).where(EventRecord.event_id.in_(unique_ids))
            if project_id:
                statement = statement.join(SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                    SessionRecord.project_id == project_id,
                )
            rows = db.scalars(statement).all()
            rows_by_id = {row.event_id: row for row in rows}
            if len(rows_by_id) != len(unique_ids):
                missing = next((event_id for event_id in unique_ids if event_id not in rows_by_id), unique_ids[0])
                raise KeyError(missing)

            for row in rows:
                event_paths_by_session.setdefault(row.session_id, set()).update(self._event_asset_paths(row))
                session = db.get(SessionRecord, row.session_id)
                if session:
                    try:
                        session_roots[row.session_id] = self._session_asset_dir_for_row(session)
                    except (OSError, RuntimeError, ValueError):
                        session_roots[row.session_id] = self.sessions_root.resolve()
                else:
                    session_roots[row.session_id] = self.sessions_root.resolve()

            links = db.scalars(select(CaptureLink).where(CaptureLink.event_id.in_(unique_ids))).all()
            occurrence_ids = list(dict.fromkeys(link.occurrence_id for link in links))
            orphan_occurrence_ids = []
            for occurrence_id in occurrence_ids:
                outside_link = db.scalar(select(CaptureLink.capture_link_id).where(
                    CaptureLink.occurrence_id == occurrence_id,
                    CaptureLink.event_id.not_in(unique_ids),
                ).limit(1))
                if not outside_link:
                    orphan_occurrence_ids.append(occurrence_id)

            takes = db.scalars(select(AudioTake).where(
                AudioTake.occurrence_id.in_(orphan_occurrence_ids or [""]),
            )).all()
            take_ids = [take.take_id for take in takes]
            generating_job = db.scalar(select(TtsJob.job_id).where(
                TtsJob.take_id.in_(take_ids or [""]), TtsJob.status == "generating",
            ).limit(1))
            if generating_job:
                raise ValueError("Há uma dublagem em geração. Aguarde a fila antes de excluir os diálogos selecionados.")

            merged_sources = db.scalars(select(EventRecord).where(
                EventRecord.merged_into.in_(unique_ids),
                EventRecord.event_id.not_in(unique_ids),
            )).all()
            for source in merged_sources:
                source.merged_into = None
                source.review_status = "pending"
                source.updated_at = utc_now()
            for row in rows:
                if row.merged_into in unique_ids:
                    row.merged_into = None

            db.execute(delete(CaptureLink).where(CaptureLink.event_id.in_(unique_ids)))
            for occurrence_id in orphan_occurrence_ids:
                if db.scalar(select(CaptureLink.capture_link_id).where(
                    CaptureLink.occurrence_id == occurrence_id,
                ).limit(1)):
                    raise RuntimeError("As referências de captura mudaram durante a exclusão. Atualize e tente novamente.")

            current_takes = db.scalars(select(AudioTake).where(
                AudioTake.occurrence_id.in_(orphan_occurrence_ids or [""]),
            )).all()
            current_take_ids = [take.take_id for take in current_takes]
            take_paths = {path for take in current_takes
                          for path in (take.audio_master_path, take.audio_preview_path) if path}
            for occurrence_id in orphan_occurrence_ids:
                self._preserve_runtime_test_references(db, occurrence_id, current_take_ids)
            db.execute(delete(TtsJob).where(TtsJob.take_id.in_(current_take_ids or [""])))
            db.execute(delete(AudioTakeReview).where(or_(
                AudioTakeReview.occurrence_id.in_(orphan_occurrence_ids or [""]),
                AudioTakeReview.take_id.in_(current_take_ids or [""]),
            )))
            db.execute(delete(AudioTake).where(AudioTake.occurrence_id.in_(orphan_occurrence_ids or [""])))

            removed_line_ids = set()
            for occurrence_id in orphan_occurrence_ids:
                occurrence = db.get(DialogueOccurrence, occurrence_id)
                if occurrence:
                    removed_line_ids.add(occurrence.line_id)
                    db.delete(occurrence)
            for line_id in removed_line_ids:
                if not db.scalar(select(DialogueOccurrence.occurrence_id).where(
                    DialogueOccurrence.line_id == line_id,
                ).limit(1)):
                    line = db.get(DialogueLine, line_id)
                    if line:
                        db.delete(line)

            db.execute(delete(ReviewRecord).where(ReviewRecord.event_id.in_(unique_ids)))
            for run in db.scalars(select(FineSweepRun)).all():
                findings = run.findings_json or []
                filtered = [item for item in findings if not isinstance(item, dict)
                            or item.get("event_id") not in unique_ids]
                if len(filtered) != len(findings):
                    run.findings_json = filtered
            db.execute(delete(EventRecord).where(EventRecord.event_id.in_(unique_ids)))

            result = {
                "deleted": True,
                "deleted_events": len(unique_ids),
                "deleted_occurrences": len(orphan_occurrence_ids),
                "deleted_takes": len(current_takes),
                "preserved_shared_occurrences": len(occurrence_ids) - len(orphan_occurrence_ids),
                "restored_merged_sources": len(merged_sources),
            }
            if len(unique_ids) == 1:
                result["event_id"] = unique_ids[0]

        remaining_event_paths = self._remaining_event_asset_paths()
        for session_id, values in event_paths_by_session.items():
            session_root = session_roots.get(session_id, self.sessions_root.resolve())
            for value in values:
                try:
                    raw = Path(value)
                    path = raw.resolve(strict=False) if raw.is_absolute() else (session_root / raw).resolve(strict=False)
                    if path.is_relative_to(session_root) and path not in remaining_event_paths:
                        path.unlink(missing_ok=True)
                except (OSError, RuntimeError, ValueError):
                    continue

        with self.Session() as db:
            remaining_take_paths = {str(path) for take in db.scalars(select(AudioTake)).all()
                                    for path in (take.audio_master_path, take.audio_preview_path) if path}
        data_root = self.sessions_root.parent.resolve()
        for value in take_paths:
            try:
                relative = Path(value)
                path = relative.resolve(strict=False) if relative.is_absolute() else (data_root / relative).resolve(strict=False)
                if not path.is_relative_to(data_root):
                    continue
                if path.relative_to(data_root).as_posix() not in remaining_take_paths:
                    path.unlink(missing_ok=True)
            except (OSError, RuntimeError, ValueError):
                continue
        return result

    @staticmethod
    def _preserve_runtime_test_references(db, occurrence_id: str, take_ids: list[str]) -> None:
        take_id_set = set(take_ids)
        rows = db.scalars(select(RuntimeTestItem).where(or_(
            RuntimeTestItem.occurrence_id == occurrence_id,
            RuntimeTestItem.expected_take_id.in_(take_ids or [""]),
            RuntimeTestItem.played_take_id.in_(take_ids or [""]),
        ))).all()
        for row in rows:
            diagnostic = dict(row.diagnostic_json or {})
            removed = dict(diagnostic.get("removed_dialogue_references") or {})
            if row.occurrence_id == occurrence_id:
                removed["occurrence_id"] = row.occurrence_id
                row.occurrence_id = None
            if row.expected_take_id in take_id_set:
                removed["expected_take_id"] = row.expected_take_id
                row.expected_take_id = None
            if row.played_take_id in take_id_set:
                removed["played_take_id"] = row.played_take_id
                row.played_take_id = None
            diagnostic["removed_dialogue_references"] = removed
            row.diagnostic_json = diagnostic

    def delete_capture_session(self, session_id: str) -> dict:
        """Permanently delete one completed capture block, keeping shared dialogue data."""
        active_states = {"queued", "downloading", "preparing", "running", "processing", "paused", "stopping"}
        event_paths: set[str] = set()
        take_paths: set[str] = set()
        session_root = self.sessions_root.resolve()
        project_id = scoped_project_id()

        with self.Session.begin() as db:
            session = db.get(SessionRecord, session_id)
            if session is None or (project_id and session.project_id != project_id):
                raise KeyError(session_id)
            if session.state in active_states:
                raise ValueError("Este bloco ainda está em andamento. Aguarde o término ou pare a captura antes de excluí-lo.")

            children = db.scalars(select(SessionRecord).where(
                SessionRecord.project_id == session.project_id,
            )).all()
            direct_children = [item for item in children
                               if (item.config_json or {}).get("previous_session_id") == session_id]
            if any(item.state in active_states for item in direct_children):
                raise ValueError("Um bloco seguinte ainda está em andamento. Termine ou pare essa captura antes de excluir este bloco.")

            running_sweep = db.scalar(select(FineSweepRun.run_id).where(
                FineSweepRun.session_id == session_id, FineSweepRun.state == "running",
            ).limit(1))
            if running_sweep:
                raise ValueError("Aguarde o pente fino deste bloco terminar antes de excluí-lo.")

            try:
                session_root = self._session_asset_dir_for_row(session)
            except (OSError, RuntimeError, ValueError):
                session_root = self.sessions_root.resolve()

            events = db.scalars(select(EventRecord).where(
                EventRecord.session_id == session_id,
            )).all()
            event_ids = [event.event_id for event in events]
            event_id_set = set(event_ids)
            event_paths = {path for event in events for path in self._event_asset_paths(event)}
            links = db.scalars(select(CaptureLink).where(or_(
                CaptureLink.session_id == session_id,
                CaptureLink.event_id.in_(event_ids or [""]),
            ))).all()
            occurrence_ids = list(dict.fromkeys(link.occurrence_id for link in links))

            # Only data whose last capture link belongs to this block can be removed.
            orphan_occurrence_ids = []
            for occurrence_id in occurrence_ids:
                outside_link = db.scalar(select(CaptureLink.capture_link_id).where(
                    CaptureLink.occurrence_id == occurrence_id,
                    CaptureLink.session_id != session_id,
                    CaptureLink.event_id.not_in(event_ids or [""]),
                ).limit(1))
                if not outside_link:
                    orphan_occurrence_ids.append(occurrence_id)

            takes = db.scalars(select(AudioTake).where(
                AudioTake.occurrence_id.in_(orphan_occurrence_ids or [""]),
            )).all()
            take_ids = [take.take_id for take in takes]
            jobs = db.scalars(select(TtsJob).where(
                TtsJob.take_id.in_(take_ids or [""]),
            )).all()
            if any(job.status == "generating" for job in jobs):
                raise ValueError("Há uma dublagem em geração neste bloco. Aguarde a fila antes de excluí-lo.")

            parent_id = (session.config_json or {}).get("previous_session_id")
            for child in direct_children:
                config = dict(child.config_json or {})
                if parent_id:
                    config["previous_session_id"] = parent_id
                else:
                    config.pop("previous_session_id", None)
                child.config_json = config

            for event in events:
                if event.merged_into in event_id_set:
                    event.merged_into = None
                for source in db.scalars(select(EventRecord).where(
                    EventRecord.merged_into == event.event_id,
                    EventRecord.event_id.not_in(event_ids or [""]),
                )).all():
                    source.merged_into = None
                    source.review_status = "pending"
                    source.updated_at = utc_now()

            db.execute(delete(CaptureLink).where(or_(
                CaptureLink.session_id == session_id,
                CaptureLink.event_id.in_(event_ids or [""]),
            )))
            remaining_occurrence_ids = []
            for occurrence_id in orphan_occurrence_ids:
                still_linked = db.scalar(select(CaptureLink.capture_link_id).where(
                    CaptureLink.occurrence_id == occurrence_id,
                ).limit(1))
                if not still_linked:
                    remaining_occurrence_ids.append(occurrence_id)
            # Recheck after removing this block's links; a concurrent link may have appeared.
            if len(remaining_occurrence_ids) != len(orphan_occurrence_ids):
                raise RuntimeError("As referências de captura mudaram durante a exclusão. Atualize e tente novamente.")

            current_take_rows = db.scalars(select(AudioTake).where(
                AudioTake.occurrence_id.in_(remaining_occurrence_ids or [""]),
            )).all()
            current_take_ids = [take.take_id for take in current_take_rows]
            take_paths = {path for take in current_take_rows
                          for path in (take.audio_master_path, take.audio_preview_path) if path}
            removed_ready_takes = sum(take.status in {"generated", "publishing", "review", "ready", "approved"}
                                      for take in current_take_rows)
            for occurrence_id in remaining_occurrence_ids:
                self._preserve_runtime_test_references(db, occurrence_id, current_take_ids)
            db.execute(delete(TtsJob).where(TtsJob.take_id.in_(current_take_ids or [""])))
            db.execute(delete(AudioTakeReview).where(or_(
                AudioTakeReview.occurrence_id.in_(remaining_occurrence_ids or [""]),
                AudioTakeReview.take_id.in_(current_take_ids or [""]),
            )))
            db.execute(delete(AudioTake).where(AudioTake.occurrence_id.in_(remaining_occurrence_ids or [""])))

            removed_line_ids = set()
            for occurrence_id in remaining_occurrence_ids:
                occurrence = db.get(DialogueOccurrence, occurrence_id)
                if occurrence:
                    removed_line_ids.add(occurrence.line_id)
                    db.delete(occurrence)
            for line_id in removed_line_ids:
                if not db.scalar(select(DialogueOccurrence.occurrence_id).where(
                    DialogueOccurrence.line_id == line_id,
                ).limit(1)):
                    line = db.get(DialogueLine, line_id)
                    if line:
                        db.delete(line)

            db.execute(delete(ReviewRecord).where(ReviewRecord.event_id.in_(event_ids or [""])))
            db.execute(delete(EventRecord).where(EventRecord.event_id.in_(event_ids or [""])))
            db.execute(delete(FineSweepRun).where(FineSweepRun.session_id == session_id))
            db.execute(delete(TimelineMarker).where(TimelineMarker.session_id == session_id))
            db.execute(delete(CaptureTraversal).where(CaptureTraversal.session_id == session_id))
            db.delete(session)

            result = {
                "deleted": True,
                "session_id": session_id,
                "deleted_events": len(events),
                "deleted_occurrences": len(remaining_occurrence_ids),
                "deleted_takes": len(current_take_rows),
                "removed_ready_takes": int(removed_ready_takes),
                "preserved_shared_occurrences": len(occurrence_ids) - len(remaining_occurrence_ids),
                "relinked_following_blocks": len(direct_children),
            }

        remaining_event_paths = self._remaining_event_asset_paths()
        for value in event_paths:
            try:
                raw = Path(value)
                path = raw.resolve(strict=False) if raw.is_absolute() else (session_root / raw).resolve(strict=False)
                if path.is_relative_to(session_root) and path not in remaining_event_paths:
                    path.unlink(missing_ok=True)
            except (OSError, RuntimeError, ValueError):
                continue

        with self.Session() as db:
            remaining_take_paths = {str(path) for take in db.scalars(select(AudioTake)).all()
                                    for path in (take.audio_master_path, take.audio_preview_path) if path}
        data_root = self.sessions_root.parent.resolve()
        for value in take_paths:
            try:
                relative = Path(value)
                path = relative.resolve(strict=False) if relative.is_absolute() else (data_root / relative).resolve(strict=False)
                if not path.is_relative_to(data_root):
                    continue
                if path.relative_to(data_root).as_posix() not in remaining_take_paths:
                    path.unlink(missing_ok=True)
            except (OSError, RuntimeError, ValueError):
                continue
        return result

    def clear_session_events(self, session_id: str) -> int:
        """Remove only the selected block's events when its owner restarts it."""
        with self.Session() as db:
            session = db.get(SessionRecord, session_id)
            if session is None or (scoped_project_id() and session.project_id != scoped_project_id()):
                raise KeyError(session_id)
            event_ids = list(db.scalars(select(EventRecord.event_id).where(
                EventRecord.session_id == session_id,
            )).all())
            if event_ids and db.scalar(select(TtsJob.job_id).join(
                    AudioTake, AudioTake.take_id == TtsJob.take_id).join(
                    CaptureLink, CaptureLink.occurrence_id == AudioTake.occurrence_id).where(
                    CaptureLink.event_id.in_(event_ids), TtsJob.status == "generating").limit(1)):
                raise ValueError("Há uma dublagem em geração neste bloco. Aguarde ou cancele a fila antes de apagá-lo.")
        for event_id in event_ids:
            self.permanently_delete_event(event_id)
        return len(event_ids)

    def duplicate_event(self, event_id: str, start_time: float, end_time: float) -> dict:
        now = utc_now()
        with self.Session.begin() as db:
            source = db.get(EventRecord, event_id)
            if source is None:
                raise KeyError(event_id)
            if source.review_status == "merged":
                raise ValueError("Um evento unido não pode ser duplicado.")
            if end_time <= start_time:
                raise ValueError("O fim precisa ser posterior ao início.")
            sequence = (db.scalar(select(EventRecord.sequence).where(
                EventRecord.session_id == source.session_id).order_by(EventRecord.sequence.desc()).limit(1)) or 0) + 1
            new_id = str(uuid.uuid4())
            copied_text = source.corrected_text or source.processed_text or source.original_text
            reference_assets = [{**asset, "copied_from_event_id": event_id}
                                for asset in (source.assets_json or [])]
            row = EventRecord(
                event_id=new_id, session_id=source.session_id, sequence=sequence,
                segment_id="duplicate", start_time=start_time, end_time=end_time,
                original_text=copied_text, processed_text=copied_text,
                normalized_text=normalize_text(copied_text), corrected_text=None,
                ocr_observations_json=[{"source": "duplicate", "source_event_id": event_id,
                                        "text": copied_text, "source_time": start_time}],
                confidence=source.confidence, bbox_json=source.bbox_json,
                crop_path=source.crop_path, start_frame_path=source.start_frame_path,
                before_frame_path=source.before_frame_path, best_frame_path=source.best_frame_path,
                end_frame_path=source.end_frame_path, assets_json=reference_assets,
                processing_variants_json=[], text_phash=source.text_phash,
                context_phash=source.context_phash, character=source.character,
                character_profile_id=source.character_profile_id, region_id=source.region_id,
                emotion=source.emotion, review_status="pending", truncated=False,
                timing_quality="manual_duplicate", timing_error_ms=0.0,
                captured_at=None, frame_id=0, created_at=now, updated_at=now,
            )
            db.add(row)
            db.add(ReviewRecord(event_id=new_id, action="duplicate_from",
                                details_json={"source_event_id": event_id, "source_time": start_time},
                                created_at=now))
            return {column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}

    def add_ocr_retry(self, event_id: str, observation: dict) -> dict:
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if row is None:
                raise KeyError(event_id)
            row.ocr_observations_json = [*(row.ocr_observations_json or []), observation]
            row.updated_at = utc_now()
            db.add(ReviewRecord(event_id=event_id, action="retry_ocr",
                                details_json={"source_time": observation.get("source_time"),
                                              "text": observation.get("text"),
                                              "confidence": observation.get("confidence")},
                                created_at=row.updated_at))
            return {column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}

    def review(self, event_id: str, action: str, changes: dict | None = None) -> dict:
        changes = changes or {}
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if not row:
                raise KeyError(event_id)
            session = db.get(SessionRecord, row.session_id)
            project_id = session.project_id if session else (scoped_project_id() or "replaced")
            old_profile = None
            if "character" in changes:
                old_character_name = self._clean_character_name(row.character)
                old_roi_id = row.region_id or self._single_session_roi_id(db, row.session_id)
                if row.character_profile_id:
                    candidate = db.get(RoiCharacterRecord, row.character_profile_id)
                    if candidate and candidate.project_id == project_id:
                        old_profile = candidate
                if old_profile is None and old_roi_id and self._is_character_name(old_character_name):
                    # Older event rows may have a character name but no profile id.
                    # Resolve only an unambiguous exact name match in the same ROI.
                    matching_profiles = db.scalars(select(RoiCharacterRecord).where(
                        RoiCharacterRecord.project_id == project_id,
                        RoiCharacterRecord.roi_id == old_roi_id,
                    )).all()
                    exact_matches = [profile for profile in matching_profiles
                                     if normalize_text(profile.name) == normalize_text(old_character_name)
                                     or normalize_text(profile.alias or "") == normalize_text(old_character_name)]
                    if len(exact_matches) == 1:
                        old_profile = exact_matches[0]
            if action == "accept":
                row.review_status = "accepted"
            elif action == "discard":
                row.review_status = "discarded"
            if action in {"correct", "update", "accept"} and "corrected_text" in changes:
                row.corrected_text = changes.get("corrected_text", row.corrected_text)
                if action == "correct":
                    row.review_status = "corrected"
            for key in ("character", "emotion"):
                if key in changes:
                    setattr(row, key, str(changes[key])[:120] or None)
            if "character" in changes:
                character_name = self._clean_character_name(changes.get("character"))
                row.character = character_name or None
                event_roi_id = row.region_id or self._single_session_roi_id(db, row.session_id)
                if event_roi_id and self._is_character_name(character_name):
                    profile = self._ensure_roi_character_record(
                        db, event_roi_id, character_name, self._character_field_note(row), utc_now(),
                        project_id=project_id,
                    )
                    row.region_id = event_roi_id
                    row.character = profile.alias or profile.name
                    row.character_profile_id = profile.character_id
                else:
                    row.character_profile_id = None
                if old_profile and old_profile.character_id != row.character_profile_id:
                    other_events = db.scalars(select(EventRecord).join(
                        SessionRecord, SessionRecord.session_id == EventRecord.session_id,
                    ).where(
                        SessionRecord.project_id == project_id,
                        EventRecord.event_id != row.event_id,
                        EventRecord.merged_into.is_(None),
                        EventRecord.review_status != "merged",
                    )).all()
                    still_referenced = False
                    old_name_keys = {normalize_text(old_profile.name), normalize_text(old_profile.alias or "")}
                    for other in other_events:
                        if other.character_profile_id == old_profile.character_id:
                            still_referenced = True
                            break
                        # Preserve profiles referenced by legacy rows that have not
                        # yet received a character_profile_id during ROI sync.
                        if (other.character_profile_id is None
                                and normalize_text(self._clean_character_name(other.character)) in old_name_keys):
                            other_roi_id = other.region_id or self._single_session_roi_id(db, other.session_id)
                            if other_roi_id == old_profile.roi_id:
                                still_referenced = True
                                break
                    if not still_referenced:
                        old_profile.active = False
                        old_profile.updated_at = utc_now()
            for key in ("start_time", "end_time"):
                if key in changes and changes[key] is not None:
                    setattr(row, key, max(0.0, float(changes[key])))
            if "start_time" in changes or "end_time" in changes:
                # CaptureLink is the dubbing timeline's read model. Keep it in
                # lockstep with the event so timing edits in either screen are
                # immediately visible in the other one.
                links = db.scalars(select(CaptureLink).where(CaptureLink.event_id == row.event_id)).all()
                for link in links:
                    if "start_time" in changes and changes["start_time"] is not None:
                        link.source_start_time = row.start_time
                    if "end_time" in changes:
                        link.source_end_time = row.end_time
            if "bbox_json" in changes:
                row.bbox_json = [int(value) for value in changes["bbox_json"]]
            row.updated_at = utc_now()
            db.add(ReviewRecord(event_id=event_id, action=action, details_json=changes, created_at=utc_now()))
            return {column.name: getattr(row, column.name) for column in EventRecord.__table__.columns}

    def merge(self, event_ids: list[str], corrected_text: str | None = None) -> dict:
        if len(event_ids) < 2 or len(set(event_ids)) != len(event_ids):
            raise ValueError("Selecione pelo menos dois eventos distintos para unir.")
        now = utc_now()
        with self.Session.begin() as db:
            rows = [db.get(EventRecord, event_id) for event_id in event_ids]
            if any(row is None or row.merged_into or row.review_status == "discarded" for row in rows):
                raise ValueError("Há um evento inválido ou descartado na seleção.")
            if len({row.session_id for row in rows}) != 1:
                raise ValueError("Só é possível unir eventos da mesma sessão.")
            rows.sort(key=lambda row: row.start_time)
            if any(float(right.start_time) - float(left.end_time or left.start_time) > 30
                   for left, right in zip(rows, rows[1:])):
                raise ValueError("Só é possível unir eventos próximos no tempo.")
            primary = rows[0]
            primary.end_time = max(float(row.end_time or row.start_time) for row in rows)
            primary.corrected_text = corrected_text or " ".join(
                row.corrected_text or row.processed_text or row.original_text for row in rows)
            primary.processed_text = " ".join(row.processed_text or row.original_text for row in rows)
            primary.review_status = "corrected"
            primary.updated_at = now
            for row in rows[1:]:
                row.merged_into = primary.event_id
                row.review_status = "merged"
                row.updated_at = now
                db.add(ReviewRecord(event_id=row.event_id, action="merge", details_json={"merged_into": primary.event_id}, created_at=now))
            db.add(ReviewRecord(event_id=primary.event_id, action="merge", details_json={"merged_ids": event_ids}, created_at=now))
            return {column.name: getattr(primary, column.name) for column in EventRecord.__table__.columns}

    def consolidate_real_capture_duplicates(self, project_id: str | None = None,
                                            dry_run: bool = True) -> dict:
        """Hide consecutive repeat OCR events without deleting evidence or review history."""
        result = {"sessions": 0, "merged_events": 0, "skipped_conflicts": 0}
        now = utc_now()
        with self.Session.begin() as db:
            statement = select(SessionRecord).where(SessionRecord.source_type == "game")
            if project_id:
                statement = statement.where(SessionRecord.project_id == project_id)
            sessions = db.scalars(statement.order_by(SessionRecord.created_at)).all()
            for session in sessions:
                if session.state in {"queued", "preparing", "running", "processing", "pausing", "stopping"}:
                    continue
                rows = db.scalars(select(EventRecord).where(
                    EventRecord.session_id == session.session_id,
                    EventRecord.merged_into.is_(None),
                ).order_by(EventRecord.sequence)).all()
                if not rows:
                    continue
                result["sessions"] += 1
                last_by_region: dict[str | None, EventRecord] = {}
                for row in rows:
                    primary = last_by_region.get(row.region_id)
                    if primary is None or not same_live_subtitle(
                        row.processed_text or row.original_text,
                        primary.processed_text or primary.original_text,
                        row.text_phash, primary.text_phash,
                    ):
                        last_by_region[row.region_id] = row
                        continue
                    if ((row.character and primary.character and
                         normalize_text(row.character) != normalize_text(primary.character)) or
                        (row.emotion and primary.emotion and
                         normalize_text(row.emotion) != normalize_text(primary.emotion)) or
                        (row.corrected_text and primary.corrected_text and
                         normalize_text(row.corrected_text) != normalize_text(primary.corrected_text))):
                        result["skipped_conflicts"] += 1
                        last_by_region[row.region_id] = row
                        continue
                    result["merged_events"] += 1
                    if dry_run:
                        continue
                    primary.end_time = max(float(primary.end_time or primary.start_time),
                                           float(row.end_time or row.start_time))
                    if row.corrected_text and not primary.corrected_text:
                        primary.corrected_text = row.corrected_text
                    if row.review_status == "corrected" or primary.corrected_text:
                        primary.review_status = "corrected"
                    elif row.review_status == "accepted" and primary.review_status == "pending":
                        primary.review_status = "accepted"
                    primary.updated_at = now
                    old_status = row.review_status
                    row.merged_into = primary.event_id
                    row.review_status = "merged"
                    row.updated_at = now
                    db.add(ReviewRecord(
                        event_id=row.event_id, action="auto_merge_live_duplicate",
                        details_json={"merged_into": primary.event_id,
                                      "previous_status": old_status,
                                      "reason": "consecutive_live_ocr"}, created_at=now))
                    db.add(ReviewRecord(
                        event_id=primary.event_id, action="auto_merge_live_duplicate",
                        details_json={"source_event_id": row.event_id,
                                      "reason": "consecutive_live_ocr"}, created_at=now))
        return result

    def split(self, event_id: str, split_time: float,
              first_assets: list[dict] | None = None,
              second_assets: list[dict] | None = None,
              second_crop_path: str | None = None,
              second_metadata: dict | None = None) -> tuple[dict, dict]:
        now = utc_now()
        with self.Session.begin() as db:
            row = db.get(EventRecord, event_id)
            if not row:
                raise KeyError(event_id)
            end_time = row.end_time or row.start_time
            if not row.start_time < split_time < end_time:
                raise ValueError("O ponto de divisão precisa ficar entre início e fim do evento.")
            next_sequence = (db.scalar(select(EventRecord.sequence).where(EventRecord.session_id == row.session_id)
                                       .order_by(EventRecord.sequence.desc()).limit(1)) or 0) + 1
            original_end = row.end_time
            original_truncated = row.truncated
            row.end_time = float(split_time)
            row.truncated = False
            row.review_status = "pending"
            if first_assets is not None:
                row.assets_json = first_assets
                row.end_frame_path = next((item["path"] for item in first_assets if item["kind"] == "end"), None)
            row.updated_at = now
            second_id = str(uuid.uuid4())
            second = EventRecord(event_id=second_id, session_id=row.session_id, sequence=int(next_sequence),
                                 segment_id=row.segment_id, start_time=float(split_time), end_time=original_end,
                                 original_text=row.original_text, ocr_observations_json=row.ocr_observations_json,
                                 processed_text=row.processed_text,
                                 normalized_text=row.normalized_text,
                                 corrected_text=row.corrected_text, confidence=row.confidence,
                                 bbox_json=row.bbox_json, crop_path=second_crop_path or row.crop_path,
                                 start_frame_path=next((item["path"] for item in (second_assets or []) if item["kind"] == "start"), row.start_frame_path),
                                 before_frame_path=next((item["path"] for item in (second_assets or []) if item["kind"] == "pre_250"), row.start_frame_path),
                                 best_frame_path=next((item["path"] for item in (second_assets or []) if item["kind"] == "best"), row.best_frame_path),
                                 end_frame_path=next((item["path"] for item in (second_assets or []) if item["kind"] == "end"), row.end_frame_path),
                                 assets_json=second_assets if second_assets is not None else row.assets_json,
                                 processing_variants_json=row.processing_variants_json,
                                 text_phash=row.text_phash, context_phash=row.context_phash,
                                 character=row.character, emotion=row.emotion, review_status="pending",
                                 character_profile_id=row.character_profile_id, region_id=row.region_id,
                                 truncated=bool(original_truncated), timing_quality=row.timing_quality,
                                 timing_error_ms=row.timing_error_ms, captured_at=row.captured_at,
                                 frame_id=row.frame_id, created_at=now, updated_at=now)
            for key, value in (second_metadata or {}).items():
                if key in {"segment_id", "frame_id", "timing_quality", "timing_error_ms", "captured_at",
                           "text_phash", "context_phash"}:
                    setattr(second, key, value)
            db.add(second)
            db.add(ReviewRecord(event_id=event_id, action="split", details_json={"split_time": split_time, "new_event_id": second_id}, created_at=now))
            db.add(ReviewRecord(event_id=second_id, action="split_from", details_json={"source_event_id": event_id, "split_time": split_time}, created_at=now))
            return ({column.name: getattr(row, column.name) for column in EventRecord.__table__.columns},
                    {column.name: getattr(second, column.name) for column in EventRecord.__table__.columns})
