from __future__ import annotations

import base64
import binascii
import math
import os
import re
import shutil
import unicodedata
import uuid
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import func, select

from ..database.models import (
    AudioTake, CaptureLink, DialogueLine, DialogueOccurrence, DubbingCharacter,
    DubbingProject, EventRecord, GameBuild, GamePluginBinding, GameProfile,
    ProjectVideoRecord, RuntimePackage, SessionRecord, VoiceProfile, VoiceReferenceAsset,
)
from ..database.store import DubSyncStore
from .storage import ProjectStorage


PROJECT_STATUSES = {"active", "paused", "completed", "archived"}
NARRATIVE_TYPES = {"linear", "branching", "unknown"}
LANGUAGES = {"en", "pt", "pt-BR", "es", "fr", "de", "ja", "ko", "zh", "it", "ru"}
MAX_COVER_BYTES = 8 * 1024 * 1024
APPROVED_TAKE_STATUSES = ("ready", "approved")
GENERATED_TAKE_STATUSES = ("generated", "publishing", "review", "ready", "approved", "publish_error")


def _now() -> datetime:
    return datetime.now(timezone.utc)


def _slug(value: str) -> str:
    normalized = unicodedata.normalize("NFKD", value)
    ascii_value = normalized.encode("ascii", "ignore").decode("ascii").lower()
    return re.sub(r"-+", "-", re.sub(r"[^a-z0-9]+", "-", ascii_value)).strip("-")[:96]


def _project_dict(row: DubbingProject) -> dict:
    return {column.name: getattr(row, column.name) for column in row.__table__.columns}


class ProjectError(ValueError):
    pass


class ProjectService:
    def __init__(self, store: DubSyncStore, data_root: Path):
        self.store = store
        self.storage = ProjectStorage(data_root)

    @staticmethod
    def _failure_reason(error: str | None) -> str | None:
        message = str(error or "").strip()
        if not message:
            return None
        lowered = message.casefold()
        if "sign in to confirm" in lowered and "bot" in lowered:
            return ("O YouTube exigiu autenticação para confirmar que a solicitação não é automatizada; "
                    "o download sem autenticação foi recusado.")
        return message

    @staticmethod
    def _existing_file_bytes(paths, relative_roots: tuple[Path, ...] = (),
                             allowed_root: Path | None = None) -> int:
        total = 0
        seen: set[str] = set()
        safe_root = allowed_root.resolve() if allowed_root else None
        for raw_path in paths:
            value = str(raw_path or "").strip()
            if not value or "://" in value:
                continue
            candidate = Path(value).expanduser()
            candidates = [candidate] if candidate.is_absolute() else [root / candidate for root in relative_roots]
            for possible in candidates:
                try:
                    resolved = possible.resolve(strict=True)
                    if not resolved.is_file() or (safe_root and not resolved.is_relative_to(safe_root)):
                        continue
                    key = os.path.normcase(str(resolved))
                    if key in seen:
                        break
                    seen.add(key)
                    total += resolved.stat().st_size
                    break
                except (OSError, RuntimeError, ValueError):
                    continue
        return total

    def _project_storage_summary(self, project: DubbingProject, videos: list[ProjectVideoRecord],
                                 sessions: list[SessionRecord], db) -> dict:
        project_root = self.storage.project_root(project.slug)
        volume_root = project_root if project_root.exists() else self.storage.data_root
        try:
            disk = shutil.disk_usage(volume_root)
            disk_total, disk_free = int(disk.total), int(disk.free)
        except OSError:
            disk_total = disk_free = 0

        app_root = Path(__file__).resolve().parents[1]
        video_paths = [video.source_uri for video in videos if video.source_type == "file"]
        for session in sessions:
            config = session.config_json or {}
            video_paths.extend(config.get(key) for key in ("downloaded_path", "path", "video_path"))
        video_bytes = self._existing_file_bytes(
            video_paths, (app_root, self.storage.data_root, project_root)
        )

        audio_paths = [path for row in db.execute(
            select(AudioTake.audio_master_path, AudioTake.audio_preview_path)
            .join(DialogueLine, DialogueLine.line_id == AudioTake.line_id)
            .where(DialogueLine.project_id == project.project_id)
        ).all() for path in row]
        dubbing_bytes = self._existing_file_bytes(
            audio_paths, (self.storage.data_root,), allowed_root=self.storage.data_root
        )
        return {
            "project_root": str(project_root),
            "disk_total_bytes": disk_total,
            "disk_free_bytes": disk_free,
            "videos_bytes": video_bytes,
            "dubbing_bytes": dubbing_bytes,
        }

    def list_projects(self, status: str = "all", query: str = "", sort: str = "activity") -> list[dict]:
        with self.store.Session() as db:
            statement = select(DubbingProject)
            if status != "all":
                statement = statement.where(DubbingProject.status == status)
            text_query = query.strip().casefold()
            rows = db.scalars(statement).all()
            items = [self._summary(db, row) for row in rows
                     if not text_query or text_query in " ".join((row.name, row.game_title, row.slug)).casefold()]
        if sort == "name":
            items.sort(key=lambda item: item["name"].casefold())
        elif sort == "created":
            items.sort(key=lambda item: item["created_at"] or "", reverse=True)
        elif sort == "progress":
            items.sort(key=lambda item: item["summary"]["progress_percent"], reverse=True)
        else:
            items.sort(key=lambda item: item["summary"]["last_activity"] or "", reverse=True)
        return items

    def get_project(self, project_id: str) -> dict | None:
        with self.store.Session() as db:
            row = db.get(DubbingProject, project_id)
            return self._summary(db, row) if row else None

    def add_video(self, project_id: str, source_type: str, source_uri: str,
                  block_duration_seconds: float = 1200) -> dict:
        source_type = str(source_type or "").strip().lower()
        source_uri = str(source_uri or "").strip()
        if source_type not in {"file", "youtube"}:
            raise ProjectError("A parte precisa ser um arquivo local ou um vídeo do YouTube.")
        if not source_uri or not 60 <= float(block_duration_seconds) <= 14400:
            raise ProjectError("Informe a fonte e uma duração de bloco entre 1 e 240 minutos.")
        if not self.get_project(project_id):
            raise KeyError(project_id)
        metadata: dict = {}
        if source_type == "youtube":
            from ..capture.youtube_download import validate_youtube_url
            try:
                video_id = validate_youtube_url(source_uri)
            except ValueError as error:
                raise ProjectError(str(error)) from error
            source_key = f"youtube:{video_id}"
            title = f"Vídeo do YouTube · {video_id}"
            status, duration = "preparing", None
            metadata["video_id"] = video_id
        else:
            from ..capture.file_source import probe_video_duration
            try:
                path = Path(source_uri).expanduser().resolve(strict=True)
                if not path.is_file():
                    raise FileNotFoundError(str(path))
                duration = float(probe_video_duration(path))
            except (OSError, ValueError, RuntimeError) as error:
                raise ProjectError(f"Não foi possível abrir esse arquivo de vídeo: {error}") from error
            source_uri = str(path)
            source_key = "file:" + os.path.normcase(source_uri)
            title = path.stem
            status = "ready"
        return self.store.create_project_video(
            project_id, source_type, source_uri, source_key, title, duration,
            float(block_duration_seconds), status, metadata,
        )

    def project_video_progress(self, project_id: str) -> dict:
        with self.store.Session() as db:
            project = db.get(DubbingProject, project_id)
            if not project:
                raise KeyError(project_id)
            videos = db.scalars(select(ProjectVideoRecord).where(
                ProjectVideoRecord.project_id == project_id
            ).order_by(ProjectVideoRecord.sequence_number, ProjectVideoRecord.created_at)).all()
            sessions = db.scalars(select(SessionRecord).where(
                SessionRecord.project_id == project_id
            ).order_by(SessionRecord.created_at, SessionRecord.session_id)).all()
            video_sessions: dict[str, list[SessionRecord]] = {video.project_video_id: [] for video in videos}
            for session in sessions:
                if session.project_video_id in video_sessions:
                    video_sessions[session.project_video_id].append(session)

            event_by_session: dict[str, dict] = {}
            event_rows = db.execute(
                select(EventRecord.session_id, EventRecord.review_status, EventRecord.character,
                       EventRecord.character_profile_id)
                .join(SessionRecord, SessionRecord.session_id == EventRecord.session_id)
                .where(SessionRecord.project_id == project_id, EventRecord.review_status != "merged")
            ).all()
            for session_id, status, character, character_id in event_rows:
                value = event_by_session.setdefault(session_id, {
                    "total": 0, "confirmed": 0, "resolved": 0, "characters": set()
                })
                value["total"] += 1
                if status in {"accepted", "corrected"}:
                    value["confirmed"] += 1
                if status in {"accepted", "corrected", "discarded"}:
                    value["resolved"] += 1
                if character_id or character:
                    value["characters"].add(str(character_id or character))

            dubbing_by_session: dict[str, dict[str, set[str]]] = {}
            dubbing_rows = db.execute(
                select(CaptureLink.session_id, DialogueOccurrence.occurrence_id,
                       DialogueLine.editorial_status, AudioTake.status)
                .join(DialogueOccurrence, DialogueOccurrence.occurrence_id == CaptureLink.occurrence_id)
                .join(DialogueLine, DialogueLine.line_id == DialogueOccurrence.line_id)
                .outerjoin(AudioTake, AudioTake.occurrence_id == DialogueOccurrence.occurrence_id)
                .join(SessionRecord, SessionRecord.session_id == CaptureLink.session_id)
                .where(SessionRecord.project_id == project_id)
            ).all()
            for session_id, occurrence_id, editorial_status, take_status in dubbing_rows:
                if editorial_status not in {"accepted", "corrected"}:
                    continue
                values = dubbing_by_session.setdefault(session_id, {"eligible": set(), "approved": set()})
                values["eligible"].add(occurrence_id)
                if take_status == "approved":
                    values["approved"].add(occurrence_id)

            character_count = int(db.scalar(select(func.count(DubbingCharacter.character_id)).where(
                DubbingCharacter.project_id == project_id, DubbingCharacter.active.is_(True)
            )) or 0)

            video_items = []
            for video in videos:
                raw_sessions = video_sessions[video.project_video_id]
                blocks = []
                video_event_total = video_confirmed = video_resolved = 0
                video_characters: set[str] = set()
                video_eligible: set[str] = set()
                video_approved: set[str] = set()
                for session in raw_sessions:
                    events = event_by_session.get(session.session_id, {
                        "total": 0, "confirmed": 0, "resolved": 0, "characters": set()
                    })
                    dubbing = dubbing_by_session.get(session.session_id, {"eligible": set(), "approved": set()})
                    config = session.config_json or {}
                    start = float(session.source_start or 0)
                    duration = float(config.get("duration") or session.requested_duration or 0)
                    index = int(config.get("block_index") or 0)
                    if not index:
                        index = len(blocks) + 1
                    video_event_total += events["total"]
                    video_confirmed += events["confirmed"]
                    video_resolved += events["resolved"]
                    video_characters.update(events["characters"])
                    video_eligible.update(dubbing["eligible"])
                    video_approved.update(dubbing["approved"])
                    blocks.append({
                        "session_id": session.session_id, "index": index, "start_seconds": start,
                        "duration_seconds": duration, "state": session.state,
                        "capture_percent": 100.0 if session.state == "complete" else 0.0,
                        "events_total": events["total"], "confirmed_dialogues": events["confirmed"],
                        "confirmed_percent": round(events["confirmed"] * 100 / events["total"], 1)
                        if events["total"] else 0.0,
                        "resolved_dialogues": events["resolved"],
                        "dubbing_eligible": len(dubbing["eligible"]),
                        "dubbing_approved": len(dubbing["approved"]),
                        "dubbing_percent": round(len(dubbing["approved"]) * 100 / len(dubbing["eligible"]), 1)
                        if dubbing["eligible"] else 0.0,
                        "characters": len(events["characters"]),
                        "failure_reason": self._failure_reason(session.error) if session.state == "failed" else None,
                        "created_at": session.created_at.isoformat() if session.created_at else None,
                    })
                blocks.sort(key=lambda item: (item["index"], item["start_seconds"], item["created_at"] or ""))
                duration = float(video.duration_seconds or 0)
                if not duration:
                    duration = max((float((session.config_json or {}).get("video_duration") or 0)
                                    for session in raw_sessions), default=0.0)
                step = max(1.0, float(video.block_duration_seconds or 1200))
                expected_blocks = max(len(blocks), math.ceil(duration / step) if duration > 0 else len(blocks))
                completed_blocks = sum(block["state"] == "complete" for block in blocks)
                eligible = len(video_eligible)
                approved = len(video_approved)
                session_states = {session.state for session in raw_sessions}
                active_state_order = ("downloading", "queued", "preparing", "running", "processing",
                                      "pausing", "stopping")
                active_state = next((state for state in active_state_order if state in session_states), None)
                if active_state:
                    display_status = active_state
                elif expected_blocks and completed_blocks >= expected_blocks:
                    display_status = "complete"
                elif "paused" in session_states:
                    display_status = "paused"
                elif "failed" in session_states and completed_blocks == 0:
                    display_status = "failed"
                elif "stopped" in session_states and completed_blocks == 0:
                    display_status = "stopped"
                elif raw_sessions:
                    display_status = "partially_captured"
                else:
                    display_status = video.status
                video_items.append({
                    "project_video_id": video.project_video_id,
                    "sequence_number": video.sequence_number,
                    "label": f"Vídeo {video.sequence_number}",
                    "title": video.title,
                    "source_type": video.source_type,
                    "source_uri": video.source_uri,
                    "source_key": video.source_key,
                    "duration_seconds": duration or None,
                    "block_duration_seconds": step,
                    "status": display_status,
                    "blocks_total": expected_blocks,
                    "blocks_completed": completed_blocks,
                    "capture_percent": round(completed_blocks * 100 / expected_blocks, 1) if expected_blocks else 0.0,
                    "events_total": video_event_total,
                    "confirmed_dialogues": video_confirmed,
                    "confirmed_percent": round(video_confirmed * 100 / video_event_total, 1) if video_event_total else 0.0,
                    "resolved_dialogues": video_resolved,
                    "review_percent": round(video_resolved * 100 / video_event_total, 1) if video_event_total else 0.0,
                    "dubbing_eligible": eligible,
                    "dubbing_approved": approved,
                    "dubbing_percent": round(approved * 100 / eligible, 1) if eligible else 0.0,
                    "characters": len(video_characters),
                    "first_session_id": video.first_session_id,
                    "blocks": blocks,
                })

            storage_summary = self._project_storage_summary(project, videos, sessions, db)

        totals = {
            "videos_total": len(video_items),
            "videos_with_capture": sum(bool(item["blocks"]) for item in video_items),
            "blocks_total": sum(item["blocks_total"] for item in video_items),
            "blocks_completed": sum(item["blocks_completed"] for item in video_items),
            "events_total": sum(item["events_total"] for item in video_items),
            "confirmed_dialogues": sum(item["confirmed_dialogues"] for item in video_items),
            "resolved_dialogues": sum(item["resolved_dialogues"] for item in video_items),
            "dubbing_eligible": sum(item["dubbing_eligible"] for item in video_items),
            "dubbing_approved": sum(item["dubbing_approved"] for item in video_items),
            "characters": character_count,
        }
        totals["capture_percent"] = round(totals["blocks_completed"] * 100 / totals["blocks_total"], 1) \
            if totals["blocks_total"] else 0.0
        totals["confirmed_percent"] = round(totals["confirmed_dialogues"] * 100 / totals["events_total"], 1) \
            if totals["events_total"] else 0.0
        totals["review_percent"] = round(totals["resolved_dialogues"] * 100 / totals["events_total"], 1) \
            if totals["events_total"] else 0.0
        totals["dubbing_percent"] = round(totals["dubbing_approved"] * 100 / totals["dubbing_eligible"], 1) \
            if totals["dubbing_eligible"] else 0.0
        applicable = [totals[key] for key, denominator in (
            ("capture_percent", totals["blocks_total"]),
            ("confirmed_percent", totals["events_total"]),
            ("dubbing_percent", totals["dubbing_eligible"]),
        ) if denominator]
        totals["progress_percent"] = round(sum(applicable) / len(applicable), 1) if applicable else 0.0
        return {
            "project_id": project_id,
            "summary": totals,
            "videos": video_items,
            "storage": storage_summary,
        }

    def open_project(self, project_id: str) -> dict:
        with self.store.Session.begin() as db:
            row = db.get(DubbingProject, project_id)
            if not row:
                raise KeyError(project_id)
            if row.status == "archived":
                raise ProjectError("Restaure este projeto antes de abri-lo.")
            row.last_opened_at = _now()
            project = _project_dict(row)
        self.storage.ensure_project(project)
        return self.get_project(project_id) or project

    def create_project(self, body: dict) -> dict:
        name = " ".join(str(body.get("name") or "").split())
        game_title = " ".join(str(body.get("game_title") or "").split())
        if not name or not game_title:
            raise ProjectError("Preencha o nome do projeto e o título do jogo.")
        slug = _slug(str(body.get("slug") or name))
        if not slug:
            raise ProjectError("O slug precisa ter pelo menos uma letra ou número.")
        narrative = str(body.get("narrative_type") or "unknown")
        if narrative not in NARRATIVE_TYPES:
            raise ProjectError("Escolha narrativa linear, branching ou unknown.")
        original = str(body.get("original_language") or "en")
        capture = str(body.get("capture_language") or original)
        dubbing = str(body.get("dub_language") or "pt-BR")
        if any(len(value) > 16 or not re.fullmatch(r"[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?", value)
               for value in (original, capture, dubbing)):
            raise ProjectError("Use códigos de idioma como en, pt-BR ou es-MX.")
        now, project_id = _now(), str(uuid.uuid4())
        with self.store.Session.begin() as db:
            if db.scalar(select(DubbingProject.project_id).where(DubbingProject.slug == slug)):
                raise ProjectError("Este slug já está em uso. Escolha outro.")
            cover_path = self._save_cover(slug, body.get("cover_data"))
            row = DubbingProject(
                project_id=project_id, name=name[:160], slug=slug, game_title=game_title[:160],
                game_version=str(body.get("game_version") or "").strip()[:80] or None,
                source_language=capture[:16], original_language=original[:16], capture_language=capture[:16],
                dub_language=dubbing[:16], platform=str(body.get("platform") or "").strip()[:80],
                narrative_type=narrative, status="active", cover_path=cover_path,
                notes=str(body.get("notes") or "").strip()[:8000], created_at=now, updated_at=now,
                last_opened_at=None,
            )
            db.add(row)
            version = str(body.get("game_version") or "").strip()[:80]
            platform = str(body.get("platform") or "").strip()[:80]
            if version or platform:
                db.add(GameBuild(game_build_id=f"BLD_{uuid.uuid4().hex[:16].upper()}",
                                 project_id=project_id, version=version, platform=platform,
                                 notes="", is_active=True, created_at=now))
            project = _project_dict(row)
        self.storage.ensure_project(project)
        return self.get_project(project_id) or project

    def update_project(self, project_id: str, changes: dict) -> dict:
        allowed = {"name", "game_title", "game_version", "platform", "narrative_type", "original_language",
                   "capture_language", "dub_language", "notes"}
        values = {key: value for key, value in changes.items() if key in allowed}
        if "narrative_type" in values and values["narrative_type"] not in NARRATIVE_TYPES:
            raise ProjectError("Escolha narrativa linear, branching ou unknown.")
        with self.store.Session.begin() as db:
            row = db.get(DubbingProject, project_id)
            if not row:
                raise KeyError(project_id)
            for key, value in values.items():
                if key in {"name", "game_title"} and not str(value or "").strip():
                    raise ProjectError("Nome do projeto e título do jogo não podem ficar vazios.")
                if key == "capture_language":
                    row.source_language = str(value)[:16]
                setattr(row, key, str(value).strip() if value is not None else "")
            if "cover_data" in changes:
                row.cover_path = self._save_cover(row.slug, changes.get("cover_data"))
            row.updated_at = _now()
            project = _project_dict(row)
        self.storage.write_manifest(project)
        return self.get_project(project_id) or project

    def set_status(self, project_id: str, status: str) -> dict:
        if status not in PROJECT_STATUSES:
            raise ProjectError("Status de projeto inválido.")
        with self.store.Session.begin() as db:
            row = db.get(DubbingProject, project_id)
            if not row:
                raise KeyError(project_id)
            if status == "archived":
                running = db.scalar(select(SessionRecord.session_id).where(
                    SessionRecord.project_id == project_id,
                    SessionRecord.state.in_(("queued", "downloading", "running", "processing", "paused", "stopping")),
                ).limit(1))
                if running:
                    raise ProjectError("Pause ou encerre a captura deste projeto antes de arquivá-lo.")
            row.status = status
            row.updated_at = _now()
            project = _project_dict(row)
        self.storage.write_manifest(project)
        return self.get_project(project_id) or project

    def _save_cover(self, slug: str, data_url: object) -> str | None:
        if not data_url:
            return None
        value = str(data_url)
        match = re.fullmatch(r"data:image/(png|jpeg|webp);base64,([A-Za-z0-9+/=]+)", value)
        if not match:
            raise ProjectError("A capa precisa ser PNG, JPG ou WebP.")
        try:
            raw = base64.b64decode(match.group(2), validate=True)
        except (binascii.Error, ValueError) as error:
            raise ProjectError("Não foi possível ler a imagem da capa.") from error
        if not raw or len(raw) > MAX_COVER_BYTES:
            raise ProjectError("A capa deve ter até 8 MB.")
        mime = match.group(1)
        signatures = {"png": raw.startswith(b"\x89PNG\r\n\x1a\n"),
                      "jpeg": raw.startswith(b"\xff\xd8\xff"),
                      "webp": len(raw) > 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP"}
        if not signatures[mime]:
            raise ProjectError("O conteúdo não corresponde ao formato declarado da capa.")
        suffix = {"png": ".png", "jpeg": ".jpg", "webp": ".webp"}[mime]
        path = self.storage.project_file(slug, f"assets/cover{suffix}")
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(raw)
        return path.relative_to(self.storage.project_root(slug)).as_posix()

    def _summary(self, db, row: DubbingProject) -> dict:
        if not row:
            return {}
        project_id = row.project_id
        sessions = db.scalars(select(SessionRecord).where(SessionRecord.project_id == project_id)).all()
        session_ids = [session.session_id for session in sessions]
        event_count = db.scalar(select(func.count(EventRecord.event_id)).join(
            SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                SessionRecord.project_id == project_id, EventRecord.review_status != "merged")) or 0
        reviewed_count = db.scalar(select(func.count(EventRecord.event_id)).join(
            SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                SessionRecord.project_id == project_id,
                EventRecord.review_status.in_(("accepted", "corrected")))) or 0
        resolved_count = db.scalar(select(func.count(EventRecord.event_id)).join(
            SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                SessionRecord.project_id == project_id,
                EventRecord.review_status.in_(("accepted", "corrected", "discarded")))) or 0
        character_count = db.scalar(select(func.count(DubbingCharacter.character_id)).where(
            DubbingCharacter.project_id == project_id, DubbingCharacter.active.is_(True))) or 0
        take_count = db.scalar(select(func.count(AudioTake.take_id)).join(
            DialogueLine, DialogueLine.line_id == AudioTake.line_id).where(
                DialogueLine.project_id == project_id)) or 0
        # The dubbing service treats "ready" as an approved, publishable take,
        # so both statuses count as approved here as well.
        approved_takes = db.scalar(select(func.count(AudioTake.take_id)).join(
            DialogueLine, DialogueLine.line_id == AudioTake.line_id).where(
                DialogueLine.project_id == project_id, AudioTake.status.in_(APPROVED_TAKE_STATUSES))) or 0
        analyzed_seconds = self._covered_seconds(sessions)
        total_lines = db.scalar(select(func.count(DialogueLine.line_id)).where(
            DialogueLine.project_id == project_id)) or 0
        approved_lines = db.scalar(select(func.count(func.distinct(AudioTake.line_id))).join(
            DialogueLine, DialogueLine.line_id == AudioTake.line_id).where(
                DialogueLine.project_id == project_id, AudioTake.status.in_(APPROVED_TAKE_STATUSES))) or 0
        generated_lines = db.scalar(select(func.count(func.distinct(AudioTake.line_id))).join(
            DialogueLine, DialogueLine.line_id == AudioTake.line_id).where(
                DialogueLine.project_id == project_id, AudioTake.status.in_(GENERATED_TAKE_STATUSES))) or 0
        translated_lines = db.scalar(select(func.count(DialogueLine.line_id)).where(
            DialogueLine.project_id == project_id, func.trim(DialogueLine.dub_text) != "")) or 0
        lines_with_character = db.scalar(select(func.count(DialogueLine.line_id)).where(
            DialogueLine.project_id == project_id, DialogueLine.character_id.is_not(None))) or 0
        voiced_characters = db.scalar(select(func.count(func.distinct(DubbingCharacter.character_id))).join(
            VoiceProfile, VoiceProfile.character_id == DubbingCharacter.character_id).where(
                DubbingCharacter.project_id == project_id, DubbingCharacter.active.is_(True),
                VoiceProfile.active.is_(True), VoiceProfile.reference_asset_id.is_not(None))) or 0
        # Same rule the dubbing service uses before generating: an active,
        # authorized profile whose reference sample was approved.
        ready_characters = db.scalar(select(func.count(func.distinct(DubbingCharacter.character_id))).join(
            VoiceProfile, VoiceProfile.character_id == DubbingCharacter.character_id).join(
            VoiceReferenceAsset, VoiceReferenceAsset.reference_id == VoiceProfile.reference_asset_id).where(
                DubbingCharacter.project_id == project_id, DubbingCharacter.active.is_(True),
                VoiceProfile.active.is_(True), VoiceProfile.use_authorized.is_(True),
                VoiceReferenceAsset.quality_status == "ready")) or 0
        integration_status = self._integration_status(db, project_id)
        capture_progress = round(
            sum(session.state == "complete" for session in sessions) * 100 / len(sessions), 1
        ) if sessions else 0.0
        review_progress = round(resolved_count * 100 / event_count, 1) if event_count else 0.0
        dubbing_progress = round(approved_lines * 100 / total_lines, 1) if total_lines else 0.0
        generated_progress = round(generated_lines * 100 / total_lines, 1) if total_lines else 0.0
        translation_progress = round(translated_lines * 100 / total_lines, 1) if total_lines else 0.0
        character_progress = round(lines_with_character * 100 / total_lines, 1) if total_lines else 0.0
        voice_progress = round(voiced_characters * 100 / character_count, 1) if character_count else 0.0
        progress = round((capture_progress + review_progress + dubbing_progress) / 3, 1)
        # Catalog imports have no gameplay timing. Only a catalog that was read
        # completely from the game files (e.g. every subtitle file) counts as a
        # finished capture; partial catalogs keep capture at zero.
        if sessions and all((session.config_json or {}).get("catalog_only") for session in sessions):
            if not all((session.config_json or {}).get("capture_complete") for session in sessions):
                capture_progress = 0.0
                progress = round((review_progress + dubbing_progress) / 2, 1)
        active_capture_states = {"preparing", "queued", "downloading", "running", "paused", "processing", "stopping"}
        if any(session.state in active_capture_states for session in sessions) or not event_count:
            current_stage = "capture"
        elif resolved_count < event_count:
            current_stage = "review"
        elif not total_lines or approved_lines < total_lines:
            current_stage = "dubbing"
        else:
            current_stage = "complete"
        stage_progress = {
            "capture": capture_progress, "review": review_progress,
            "dubbing": dubbing_progress, "complete": 100.0,
        }[current_stage]
        activity = max((stamp for stamp in (
            row.last_opened_at or row.created_at,
            *(session.created_at for session in sessions),
        ) if stamp), default=row.updated_at)
        project = _project_dict(row)
        for key in ("created_at", "updated_at", "last_opened_at"):
            if project.get(key):
                project[key] = project[key].isoformat()
        project["summary"] = {
            "sessions": len(session_ids), "dialogues": int(event_count), "reviewed": int(reviewed_count),
            "characters": int(character_count), "takes": int(take_count), "approved_takes": int(approved_takes),
            "capture_progress_percent": capture_progress,
            "review_progress_percent": round(review_progress, 1),
            "resolved_dialogues": int(resolved_count),
            "dubbing_progress_percent": dubbing_progress,
            "generated_progress_percent": generated_progress,
            "translation_progress_percent": translation_progress,
            "character_progress_percent": character_progress,
            "voice_progress_percent": voice_progress,
            "generated_lines": int(generated_lines), "approved_lines": int(approved_lines),
            "translated_lines": int(translated_lines), "lines_with_character": int(lines_with_character),
            "voiced_characters": int(voiced_characters), "ready_characters": int(ready_characters),
            "integration_status": integration_status,
            "progress_percent": progress,
            "current_stage": current_stage,
            "stage_progress_percent": stage_progress,
            "lines": int(total_lines), "analyzed_seconds": analyzed_seconds,
            "last_activity": activity.isoformat() if activity else None,
        }
        return project

    @staticmethod
    def _integration_status(db, project_id: str) -> str:
        """Summarize the game integration: none, profile (draft), configured or packaged."""
        profile_ids = db.scalars(select(GameProfile.game_profile_id).where(
            GameProfile.project_id == project_id)).all()
        if not profile_ids:
            return "none"
        if db.scalar(select(func.count(RuntimePackage.package_id)).where(
                RuntimePackage.game_profile_id.in_(profile_ids), RuntimePackage.status == "ready")):
            return "packaged"
        if db.scalar(select(func.count(GamePluginBinding.binding_id)).where(
                GamePluginBinding.game_profile_id.in_(profile_ids), GamePluginBinding.status == "configured")):
            return "configured"
        return "profile"

    @staticmethod
    def _covered_seconds(sessions: list[SessionRecord]) -> int:
        intervals: dict[str, list[tuple[float, float]]] = {}
        for item in sessions:
            if item.state != "complete":
                continue
            uri = item.source_uri or item.session_id
            start = max(0.0, float(item.source_start or 0))
            duration = max(0.0, float(item.requested_duration or 0))
            if duration:
                intervals.setdefault(uri, []).append((start, start + duration))
        total = 0.0
        for ranges in intervals.values():
            ranges.sort()
            begin = end = None
            for start, stop in ranges:
                if begin is None:
                    begin, end = start, stop
                elif start <= end:
                    end = max(end, stop)
                else:
                    total += end - begin
                    begin, end = start, stop
            if begin is not None:
                total += end - begin
        return round(total)
