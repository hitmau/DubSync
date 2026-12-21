"""Import verified REPLACED Articy dialogue strings into the DubSync pilot project.

The catalog has no gameplay timing. The synthetic one-second positions are only
for browsing the existing review and dubbing UI, never runtime synchronization.
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import struct
import sys
import uuid

import UnityPy
from sqlalchemy import create_engine, select
from sqlalchemy.orm import Session

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (CaptureLink, DialogueLine, DialogueOccurrence,
                                     DubbingCharacter, DubbingProject, EventRecord,
                                     ProjectVideoRecord, SessionRecord)


LOCA_IDS = {1681: "en", 1682: "ru", 1683: "fr", 1684: "it", 1685: "de",
            1686: "es", 1687: "ar", 1688: "ja", 1689: "ko", 1690: "pl",
            1691: "pt-BR", 1692: "zh-Hans", 1693: "zh-Hant", 1694: "tr",
            1695: "uk", 1696: "be"}
NAMESPACE = uuid.UUID("e28e6184-4748-5db5-9015-75f6b1d79acb")


def stable_id(kind: str, key: str) -> str:
    return str(uuid.uuid5(NAMESPACE, f"replaced:{kind}:{key}"))


def unity_string(raw: bytes, offset: int) -> tuple[str, int]:
    size = struct.unpack_from("<i", raw, offset)[0]
    end = offset + 4 + size
    if size < 0 or end > len(raw):
        raise ValueError(f"Invalid Unity string at {offset}: {size}")
    return raw[offset + 4:end].decode("utf-8"), (end + 3) & ~3


def localization_table(raw: bytes) -> dict[str, str]:
    _, cursor = unity_string(raw, 28)
    key_count = struct.unpack_from("<i", raw, cursor)[0]
    cursor += 4
    keys = []
    for _ in range(key_count):
        value, cursor = unity_string(raw, cursor)
        keys.append(value)
    value_count = struct.unpack_from("<i", raw, cursor)[0]
    cursor += 4
    if value_count != key_count:
        raise ValueError(f"Key/value mismatch: {key_count}/{value_count}")
    values = []
    for _ in range(value_count):
        value, cursor = unity_string(raw, cursor)
        values.append(value)
    return dict(zip(keys, values))


def load_catalog(game_data: Path) -> tuple[dict, str]:
    asset = game_data / "resources.assets"
    with asset.open("rb") as stream:
        sha256 = hashlib.file_digest(stream, "sha256").hexdigest()
    env = UnityPy.load(str(asset))
    tables = {LOCA_IDS[obj.path_id]: localization_table(obj.get_raw_data())
              for obj in env.objects if obj.path_id in LOCA_IDS}
    if set(tables) != set(LOCA_IDS.values()):
        raise ValueError("Missing localization tables")
    package = next(obj.get_raw_data() for obj in env.objects if obj.path_id == 1697)
    actors = {}
    for match in re.finditer(rb"Ntt_[0-9A-F]{8}(?!\.)", package):
        position = match.start()
        if position < 12 or struct.unpack_from("<i", package, position - 4)[0] != 12:
            continue
        actor_id = struct.unpack_from("<Q", package, position - 12)[0]
        name_key = match.group().decode("ascii") + ".DisplayName"
        name = (tables["pt-BR"].get(name_key) or tables["en"].get(name_key) or "").strip()
        if actor_id >> 56 == 1 and name:
            actors[actor_id] = name
    english_ids = {key for key in tables["en"] if re.fullmatch(r"DFr_[0-9A-F]{8}\.Text", key)}
    catalog = {}
    for key in sorted(english_ids):
        texts = {locale: table[key] for locale, table in tables.items()
                 if key in table and table[key].strip()}
        if texts:
            position = package.find(key.removesuffix(".Text").encode("ascii"))
            stage = package.find(b"StageDirections", position, position + 240) if position >= 0 else -1
            if stage >= 0:
                speaker_id = struct.unpack_from("<Q", package, stage + 16)[0]
                if speaker_id in actors:
                    texts["_speaker_name"] = actors[speaker_id]
                    texts["_speaker_articy_id"] = f"{speaker_id:016X}"
            catalog[key.removesuffix(".Text")] = texts
    return catalog, sha256


def import_catalog(catalog: dict, sha256: str, game_data: Path, database: Path) -> dict:
    engine = create_engine(f"sqlite:///{database.as_posix()}")
    now = datetime.now(timezone.utc)
    video_id = "VID_" + stable_id("video", sha256).replace("-", "")[:20].upper()
    session_id = stable_id("session", sha256)
    source_uri = str(game_data / "resources.assets")
    counts = {"new": 0, "existing": 0, "missing_pt": 0, "matched_character": 0,
              "characters_created": 0, "characters_linked": 0}
    with Session(engine) as db, db.begin():
        project = db.get(DubbingProject, "replaced")
        if project is None:
            raise ValueError("REPLACED project is missing")
        prior = db.scalars(select(DialogueLine).where(DialogueLine.project_id == "replaced",
                                                   DialogueLine.character_id.is_not(None))).all()
        by_text: dict[str, set[str]] = {}
        for line in prior:
            for text in (line.dub_text, line.source_text):
                if text:
                    by_text.setdefault(" ".join(text.casefold().split()), set()).add(line.character_id)
        characters = db.scalars(select(DubbingCharacter).where(
            DubbingCharacter.project_id == "replaced")).all()
        by_name = {}
        for character in characters:
            by_name.setdefault(character.display_name.casefold().strip(), character.character_id)
        video = db.get(ProjectVideoRecord, video_id)
        if video is None:
            next_number = max((v.sequence_number for v in db.scalars(
                select(ProjectVideoRecord).where(ProjectVideoRecord.project_id == "replaced"))), default=0) + 1
            video = ProjectVideoRecord(
                project_video_id=video_id, project_id="replaced", sequence_number=next_number,
                title="Roteiro interno REPLACED - arquivos do jogo", source_type="game",
                source_uri=source_uri, source_key=f"articy:{sha256}",
                duration_seconds=float(len(catalog)), block_duration_seconds=float(len(catalog) + 1),
                first_session_id=session_id, status="ready",
                metadata_json={"catalog_only": True, "sha256": sha256,
                               "timing": "synthetic_index_only", "dialogues": len(catalog)},
                created_at=now, updated_at=now)
            db.add(video)
        if db.get(SessionRecord, session_id) is None:
            db.add(SessionRecord(
                session_id=session_id, project_id="replaced", project_video_id=video_id,
                source_type="game", source_uri=source_uri, source_start=0,
                requested_duration=float(len(catalog)), language="pt", state="complete",
                config_json={"catalog_only": True, "block_index": 1,
                             "timing": "synthetic_index_only", "resource_sha256": sha256},
                created_at=now, completed_at=now))
        for sequence, (external_id, texts) in enumerate(catalog.items(), 1):
            line_id = "LIN_" + stable_id("line", external_id).replace("-", "")[:20].upper()
            speaker_name = str(texts.get("_speaker_name") or "").strip()[:120]
            character_id = by_name.get(speaker_name.casefold()) if speaker_name else None
            if speaker_name and character_id is None:
                character_id = "CHR_" + stable_id("actor", speaker_name.casefold()).replace("-", "")[:20].upper()
                db.add(DubbingCharacter(
                    character_id=character_id, project_id="replaced", name=speaker_name,
                    display_name=speaker_name, aliases_json=[],
                    notes="Nome extraído da tabela de personagens Articy de REPLACED.",
                    name_verified=True, active=True, created_at=now, updated_at=now))
                by_name[speaker_name.casefold()] = character_id
                counts["characters_created"] += 1
            if db.get(DialogueLine, line_id) is not None:
                existing = db.get(DialogueLine, line_id)
                if character_id:
                    if existing and existing.character_id is None:
                        existing.character_id = character_id
                        existing.updated_at = now
                        counts["characters_linked"] += 1
                event = db.get(EventRecord, stable_id("event", external_id))
                if event and speaker_name and not event.character:
                    event.character = speaker_name
                counts["existing"] += 1
                continue
            pt = texts.get("pt-BR", "")
            if not pt:
                counts["missing_pt"] += 1
            matches = by_text.get(" ".join(pt.casefold().split()), set()) if pt else set()
            if character_id is None:
                character_id = next(iter(matches)) if len(matches) == 1 else None
            if character_id:
                counts["matched_character"] += 1
            occurrence_id = "OCC_" + stable_id("occurrence", external_id).replace("-", "")[:20].upper()
            event_id = stable_id("event", external_id)
            display_text = pt or texts["en"]
            db.add(EventRecord(
                event_id=event_id, session_id=session_id, sequence=sequence,
                segment_id="articy_catalog", start_time=float(sequence - 1),
                end_time=float(sequence), original_text=display_text,
                processed_text=display_text, normalized_text=" ".join(display_text.casefold().split()),
                ocr_observations_json=[], confidence=1.0, bbox_json=[],
                character=speaker_name or None, review_status="pending", timing_quality="catalog_only",
                created_at=now, updated_at=now))
            db.add(DialogueLine(
                line_id=line_id, project_id="replaced", character_id=character_id,
                source_language="en", dub_language="pt-BR", source_text=texts["en"],
                dub_text=pt, direction="Extraído do catálogo Articy do jogo; conferir personagem e tempo.",
                editorial_status="pending", created_at=now, updated_at=now))
            db.add(DialogueOccurrence(
                occurrence_id=occurrence_id, line_id=line_id, local_sequence=sequence,
                condition_json={"source": "resources.assets", "catalog_only": True,
                                "resource_sha256": sha256,
                                "speaker_articy_id": texts.get("_speaker_articy_id")},
                runtime_trigger_id=external_id, runtime_trigger_type="articy_external_id",
                status="unmapped", created_at=now))
            db.add(CaptureLink(
                capture_link_id="CLK_" + stable_id("link", external_id).replace("-", "")[:20].upper(),
                occurrence_id=occurrence_id, session_id=session_id, event_id=event_id,
                source_start_time=float(sequence - 1), source_end_time=float(sequence),
                confidence=1.0, created_at=now))
            counts["new"] += 1
    engine.dispose()
    return {**counts, "video_id": video_id, "session_id": session_id}


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("game_data", type=Path)
    parser.add_argument("--database", type=Path, required=True)
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--import-db", action="store_true")
    args = parser.parse_args()
    catalog, sha256 = load_catalog(args.game_data)
    args.catalog.parent.mkdir(parents=True, exist_ok=True)
    args.catalog.write_text(json.dumps({"resource_sha256": sha256, "dialogues": catalog},
                                       ensure_ascii=False, indent=2), encoding="utf-8")
    result = {"dialogues": len(catalog), "with_pt": sum("pt-BR" in x for x in catalog.values()),
              "with_speaker": sum("_speaker_name" in x for x in catalog.values()),
              "catalog": str(args.catalog), "resource_sha256": sha256}
    if args.import_db:
        result["import"] = import_catalog(catalog, sha256, args.game_data, args.database)
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
