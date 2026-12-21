"""Import every Soul Reaver 2 subtitle into the DubSync project, with the original voice.

Soul Reaver 2 keeps one subtitle file per voice clip:

* ``TEXT/<LANG>/<NAME>.TXT``  -> cues written as ``[m:ss:mmm] text``; an empty cue
  closes the previous one. Short barks have no timestamp at all.
* ``TRACKS/<LANG>/<NAME>.OGG`` -> the spoken clip with the same name.

The first letters of the name identify the speaker (``RAZ`` Raziel, ``KAN`` Kain…).
That makes the import deterministic: no OCR is needed, every PT cue gets the EN
source text, its exact timing inside the clip and the original English clip as
the reference for the future OmniVoice take.

Nothing is written inside the game folder. Re-running the script is safe: ids are
stable, existing rows are kept and only missing rows are added.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timezone
import json
from pathlib import Path
import re
import subprocess
import sys
import uuid

from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (CaptureLink, DialogueLine, DialogueOccurrence,  # noqa: E402
                                     DubbingCharacter, DubbingProject, DubbingScene, EventRecord,
                                     GameAudioAsset, GameAudioDialogueLink, GameAudioScanRun,
                                     ProjectVideoRecord, SessionRecord, VoiceProfile)
from Dupsync.database.store import DubSyncStore  # noqa: E402

DEFAULT_GAME_ROOT = Path(r"I:\SteamLibrary\steamapps\common\Soul Reaver I-II\2")
PROJECT_SLUG = "soul-reaver-2"
NAMESPACE = uuid.UUID("5b0f3c1e-7d2a-5c55-9a77-2b6f3a0c5e21")
CUE = re.compile(r"\[(\d+):(\d+):(\d+)\]([^\[\r\n]*)")
# Files that are not dialogue: the PS2 memory-card menu strings.
SKIPPED_FILES = {"STRINGS"}
GAP_SECONDS = 1.0


@dataclass(frozen=True)
class Speaker:
    key: str
    name: str
    verified: bool
    note: str


# Ordered longest prefix first. Named characters are verified from the dialogue
# itself. Generic NPC voices get a descriptive role label (one per file prefix,
# i.e. one per recorded voice). Only real guesses stay unverified, which keeps
# the Dubbing service from attaching a voice until someone confirms the name.
SPEAKERS: list[tuple[str, Speaker]] = [
    (prefix, speaker) for speaker, prefixes in [
        (Speaker("raziel", "Raziel", True, "Protagonista. Prefixos RAZ (diálogo) e RVO (narração em primeira pessoa)."), ("RAZ", "RVO")),
        (Speaker("kain", "Kain", True, "Prefixo KAN e a abertura SR2INTRO."), ("KAN", "SR2INTRO")),
        (Speaker("ariel", "Ariel", True, "Espírito dos Pilares. Prefixo ARI."), ("ARI",)),
        (Speaker("janos", "Janos Audron", True, "Prefixo JAN."), ("JAN",)),
        (Speaker("elder-god", "Deus Ancião (Elder God)", True, "Prefixos ELD e EGM."), ("ELD", "EGM")),
        (Speaker("moebius", "Moebius", True, "Prefixo MOB."), ("MOB",)),
        (Speaker("vorador", "Vorador", True, "Prefixos VOR e BOVORA (luta)."), ("VOR", "BOVORA")),
        (Speaker("turel", "Turel", True, "Inquisidor Sarafan. Prefixo TUR."), ("TUR",)),
        (Speaker("zephon", "Zephon", True, "Inquisidor Sarafan. Prefixo ZPH."), ("ZPH",)),
        (Speaker("dumah", "Dumah", True, "Inquisidor Sarafan. Prefixo DUM."), ("DUM",)),
        (Speaker("malek", "Malek", True, "Prefixo MALSTE. O roteiro do jogo (sr2.dll) coloca a fala na cena "
                 "\"3.16.1 - Raz cornered by Moebius and Malek\": avisa Moebius que o Círculo está sob ataque."), ("MALSTE",)),
        # Kept the original key so the character id stays stable after the rename.
        (Speaker("sarafan-commander", "Raziel humano (Sarafan)", True, "Prefixo SRZ. Raziel ainda humano, líder dos "
                 "inquisidores Sarafan: cenas \"3.16.8 - Confronts Sarafan Self\" e a morte de Janos (JCB) no roteiro "
                 "do sr2.dll. Mesmo personagem do Raziel, mas com voz humana e própria."), ("SRZ",)),
        (Speaker("unknown-mc", "Personagem 1", True, "Prefixo MC_ (\"Begin\", \"You doomed!\", \"Run for your life!\"). "
                 "Clipes que existem em TRACKS/EN mas não aparecem no roteiro do jogo; provavelmente sobras de "
                 "desenvolvimento. Renomear após ouvir."), ("MC_",)),
        (Speaker("circle-wizard-f", "Maga do Círculo", True, "Prefixo BOFWIZ (grita por Malek)."), ("BOFWIZ",)),
        (Speaker("circle-wizard-m", "Mago do Círculo", True, "Prefixo BOMWIZ (grita por Malek)."), ("BOMWIZ",)),
        (Speaker("sarafan-priest-a", "Sacerdote Sarafan A", True, "Prefixo SARPRI."), ("SARPRI",)),
        (Speaker("sarafan-priest-b", "Sacerdote Sarafan B", True, "Prefixo SARPR."), ("SARPR",)),
        (Speaker("sarafan-soldier-a", "Soldado Sarafan A", True, "Prefixo SRFNA (falas de patrulha e combate)."), ("SRFNA",)),
        (Speaker("sarafan-soldier-b", "Soldado Sarafan B", True, "Prefixo SRFNB."), ("SRFNB",)),
        (Speaker("sarafan-soldier-c", "Soldado Sarafan C", True, "Prefixo SRFNC."), ("SRFNC",)),
        (Speaker("hunter-a", "Caçador A", True, "Prefixo HNTRA."), ("HNTRA",)),
        (Speaker("hunter-b", "Caçador B", True, "Prefixo HNTRB."), ("HNTRB",)),
        (Speaker("hunter-male-a", "Caçador C", True, "Prefixo MLHNT."), ("MLHNT",)),
        (Speaker("hunter-male-b", "Caçador D", True, "Prefixo MALHNT."), ("MALHNT",)),
        (Speaker("hunter-female-a", "Caçadora A", True, "Prefixo FMHNT."), ("FMHNT",)),
        (Speaker("hunter-female-b", "Caçadora B", True, "Prefixo FEMHNT."), ("FEMHNT",)),
        (Speaker("demon-a", "Demônio A", True, "Prefixo DEMNA."), ("DEMNA",)),
        (Speaker("demon-b", "Demônio B", True, "Prefixo DEMNB."), ("DEMNB",)),
        (Speaker("demon-c", "Demônio C", True, "Prefixo DEMNC."), ("DEMNC",)),
        (Speaker("villager-m", "Aldeão", True, "Prefixo MLGEN."), ("MLGEN",)),
        (Speaker("villager-f-a", "Aldeã A", True, "Prefixo FMGEN."), ("FMGEN",)),
        (Speaker("villager-f-b", "Aldeã B", True, "Prefixo FEMGEN."), ("FEMGEN",)),
        (Speaker("vampire-a", "Vampiro A", True, "Prefixo VPGEN."), ("VPGEN",)),
        (Speaker("vampire-b", "Vampiro B", True, "Prefixo VMPGEN."), ("VMPGEN",)),
        (Speaker("vampire-f", "Vampira", True, "Prefixo FEMVMP."), ("FEMVMP",)),
    ] for prefix in prefixes
]
SPEAKERS.sort(key=lambda item: len(item[0]), reverse=True)
SPEAKER_BY_KEY = {speaker.key: speaker for _, speaker in SPEAKERS}
UNKNOWN_NUMBERS: dict[str, int] = {}


def speaker_for(name: str) -> Speaker:
    for prefix, speaker in SPEAKERS:
        if name.startswith(prefix):
            return speaker
    # No known prefix: give it a numbered placeholder the team can rename.
    prefix = re.match(r"[A-Z]+", name)
    key = (prefix.group() if prefix else name)[:6]
    number = UNKNOWN_NUMBERS.setdefault(key, len(UNKNOWN_NUMBERS) + 1)
    return Speaker(f"unknown-{key.lower()}", f"Personagem {number}", True,
                   f"Prefixo {key} sem personagem identificado; renomear após ouvir.")


def stable_id(prefix: str, kind: str, key: str) -> str:
    value = uuid.uuid5(NAMESPACE, f"soul-reaver-2:{kind}:{key}")
    return f"{prefix}_{value.hex[:20].upper()}" if prefix else str(value)


def parse_cues(path: Path) -> list[tuple[int, int | None, str]]:
    """Return (start_ms, end_ms or None, text) for every non-empty cue."""
    if not path.is_file():
        return []
    text = path.read_text(encoding="utf-8-sig").replace("\ufeff", "")
    if "[" not in text:
        clean = " ".join(text.split())
        return [(0, None, clean)] if clean else []
    marks = [((int(m[1]) * 60 + int(m[2])) * 1000 + int(m[3]), " ".join(m[4].split()))
             for m in CUE.finditer(text)]
    cues = []
    for index, (start, cue) in enumerate(marks):
        if cue:
            end = marks[index + 1][0] if index + 1 < len(marks) else None
            cues.append((start, end, cue))
    return cues


def ogg_duration_ms(path: Path) -> int | None:
    """Read the Vorbis sample rate and the last granule position without decoding."""
    try:
        with path.open("rb") as stream:
            head = stream.read(4096)
            stream.seek(0, 2)
            size = stream.tell()
            stream.seek(max(0, size - 65536))
            tail = stream.read()
    except OSError:
        return None
    marker = head.find(b"\x01vorbis")
    last = tail.rfind(b"OggS")
    if marker < 0 or last < 0:
        return None
    rate = int.from_bytes(head[marker + 12:marker + 16], "little")
    granule = int.from_bytes(tail[last + 6:last + 14], "little", signed=True)
    if rate <= 0 or granule <= 0:
        return None
    return round(granule * 1000 / rate)


SCENE_TITLE = re.compile(r"(\d+)\.(\d+)\.(\d+)\s*(?:\([^)]*\))?\s*-?\s*(.+)")
LEVEL_TOKEN = re.compile(r"^([a-z]+\d+[a-z])_(?:event\d+|proc_)")
# The opening cinematic is not listed in sr2.dll; it plays before chapter 1.
INTRO_ORDER = {"SR2INTRO": (0, 0, 0), "MOBMSC01": (0, 0, 1)}
INTRO_SCENE = ("0.0.0", "0.0.0 - Abertura: Kain espera Raziel na Chronoplast")
# In sr2.dll the Reaver-tomb dialogue sits in the level of scene 1.1.7, but it is
# the stronghold's inner sanctum, right before the Relic Hall encounter (1.17.1).
SCENE_OVERRIDES = {"RVORHA": ((1, 16, 9), "1.16.9 - Soul Reaver", "1.16.9 - Raziel encontra a Soul Reaver no túmulo de William (estimado)"),
                   "RAZRHA": ((1, 16, 9), "1.16.9 - Soul Reaver", "1.16.9 - Raziel encontra a Soul Reaver no túmulo de William (estimado)"),
                   "MOBRHA": ((1, 16, 9), "1.16.9 - Soul Reaver", "1.16.9 - Raziel encontra a Soul Reaver no túmulo de William (estimado)")}
LOOSE_SCENE = ("9.0.0", "9.0.0 - Falas soltas de combate e ambiente (fora das cenas)")
# Speakers inside the opening cinematic, which keeps three voices in one file.
# Cue numbers count only cues with text.
INTRO_CUE_SPEAKERS = {5: "raziel", 19: "raziel", 20: "raziel", 24: "raziel", 25: "raziel", 26: "raziel",
                      34: "moebius", 35: "moebius", 36: "moebius", 37: "moebius", 38: "moebius"}


def load_story_order(game_root: Path, clip_names: set[str]) -> dict[str, tuple]:
    """Read the scene scripts compiled in sr2.dll.

    The game DLL keeps, for every level, the cinematic events with a design number
    (e.g. "1.1.1 - Raziel arrives and is met by Moebius") followed by the voice
    clips in the order they are played. Sorting by that number gives the story
    order; inside a scene the DLL order is the dialogue order.
    Returns clip -> (order key, scene key, scene title).
    """
    dll = game_root / "sr2.dll"
    if not dll.is_file():
        return {}
    data = dll.read_bytes()
    tokens = [(m.start(), m.group().decode("latin1")) for m in re.finditer(rb"[\x20-\x7e]{4,}", data)]
    level = None
    groups: list[dict] = []          # consecutive clip runs
    titles: list[tuple[int, str, tuple, str]] = []  # (token index, level, number, title)
    last_clip_index = -10
    for index, (offset, text) in enumerate(tokens):
        level_match = LEVEL_TOKEN.match(text)
        if level_match:
            level = level_match.group(1)
        title = SCENE_TITLE.search(text)
        if title and not text.endswith("%d"):
            number = tuple(int(part) for part in title.groups()[:3])
            titles.append((index, level, number, f"{'.'.join(map(str, number))} - {title.group(4).strip()}"))
        if text.upper() in clip_names:
            if index - last_clip_index > 3 or not groups:
                groups.append({"index": index, "offset": offset, "level": level, "clips": []})
            groups[-1]["clips"].append(text.upper())
            last_clip_index = index
    order: dict[str, tuple] = {}
    for group in groups:
        same_level = [t for t in titles if t[1] == group["level"]]
        before = [t for t in same_level if t[0] < group["index"]]
        after = [t for t in same_level if t[0] > group["index"]]
        any_before = [t for t in titles if t[0] < group["index"]]
        chosen = before[-1] if before else after[0] if after else any_before[-1] if any_before else None
        if chosen is None:
            continue
        _, _, number, title = chosen
        for position, clip in enumerate(group["clips"]):
            if clip in order:
                continue
            override = SCENE_OVERRIDES.get(clip[:6])
            if override:
                key_number, scene_key, scene_title = override
            else:
                # Two events can share a number ("3.5.1" monologue and dialogue),
                # so the scene key is the whole title.
                key_number, scene_key, scene_title = number, title[:96], title
            order[clip] = ((*key_number, group["offset"], position), scene_key, scene_title)
    for clip, number in INTRO_ORDER.items():
        order[clip] = ((*number, 0, 0), *INTRO_SCENE)
    return order


def build_catalog(game_root: Path) -> list[dict]:
    en_dir, pt_dir, voice_dir = game_root / "TEXT" / "EN", game_root / "TEXT" / "PT", game_root / "TRACKS" / "EN"
    if not pt_dir.is_dir() or not en_dir.is_dir():
        raise FileNotFoundError(f"Pastas TEXT/PT e TEXT/EN não encontradas em {game_root}")
    clips = []
    for pt_file in sorted(pt_dir.glob("*.TXT")):
        name = pt_file.stem.upper()
        if name in SKIPPED_FILES:
            continue
        pt_cues = parse_cues(pt_file)
        en_cues = parse_cues(en_dir / pt_file.name)
        if not pt_cues and not en_cues:
            continue
        voice = voice_dir / f"{name}.OGG"
        duration = ogg_duration_ms(voice) if voice.is_file() else None
        cues = []
        for index, (start, end, pt_text) in enumerate(pt_cues):
            en_text = en_cues[index][2] if index < len(en_cues) else ""
            en_end = en_cues[index][1] if index < len(en_cues) else None
            stop = end or en_end or duration
            cues.append({"index": index + 1, "start_ms": start, "end_ms": stop,
                         "pt": pt_text, "en": en_text})
        if name == "SR2INTRO":
            for cue in cues:
                speaker_key = INTRO_CUE_SPEAKERS.get(cue["index"], "kain")
                cue["speaker"] = SPEAKER_BY_KEY[speaker_key]
        clips.append({"name": name, "speaker": speaker_for(name), "voice_path": voice if voice.is_file() else None,
                      "duration_ms": duration, "cues": cues})
    story = load_story_order(game_root, {clip["name"] for clip in clips})
    speaker_rank = {speaker.key: rank for rank, (_, speaker) in enumerate(SPEAKERS)}
    for clip in clips:
        if clip["name"] in story:
            clip["order"], clip["scene_key"], clip["scene_title"] = story[clip["name"]]
            clip["story_ordered"] = True
        else:
            # Loose combat/ambient barks: after the story, grouped by character.
            clip["order"] = (9, 0, 0, speaker_rank.get(clip["speaker"].key, 999), clip["name"])
            clip["scene_key"], clip["scene_title"] = LOOSE_SCENE
            clip["story_ordered"] = False
    clips.sort(key=lambda clip: clip["order"])
    return clips


def import_catalog(store: DubSyncStore, game_root: Path, clips: list[dict]) -> dict:
    now = datetime.now(timezone.utc)
    counts = {"clips": len(clips), "cues": 0, "new_cues": 0, "characters_created": 0,
              "audio_assets": 0, "audio_links": 0, "clips_without_voice": 0, "reordered": 0,
              "speaker_fixed": 0, "scenes": 0, "story_clips": sum(1 for clip in clips if clip["story_ordered"])}
    with store.Session.begin() as db:
        project = db.scalar(select(DubbingProject).where(DubbingProject.slug == PROJECT_SLUG))
        if project is None:
            raise ValueError("O projeto Soul Reaver 2 não existe no banco do DubSync.")
        project_id = project.project_id
        # The PT subtitles are the text we review and dub; EN stays as source.
        project.capture_language = "pt"
        project.original_language = "en"
        project.updated_at = now

        characters: dict[str, str] = {}
        speakers = {clip["speaker"] for clip in clips} | {
            cue["speaker"] for clip in clips for cue in clip["cues"] if cue.get("speaker")}
        for speaker in speakers:
            character_id = stable_id("CHR", "character", speaker.key)
            existing = db.get(DubbingCharacter, character_id)
            if existing is not None and (existing.name != speaker.name or existing.name_verified != speaker.verified):
                # Names confirmed later (e.g. from the game script) replace the placeholder,
                # in the character and in the subtitle rows that still carry the old label.
                old_name = existing.name
                existing.name = existing.display_name = speaker.name
                existing.notes = speaker.note
                existing.name_verified = speaker.verified
                existing.updated_at = now
                for event in db.scalars(select(EventRecord).join(
                        SessionRecord, SessionRecord.session_id == EventRecord.session_id).where(
                        SessionRecord.project_id == project_id, EventRecord.character == old_name)):
                    event.character = speaker.name
                    event.updated_at = now
                counts["characters_renamed"] = counts.get("characters_renamed", 0) + 1
            if existing is None:
                db.add(DubbingCharacter(
                    character_id=character_id, project_id=project_id, name=speaker.name,
                    display_name=speaker.name, aliases_json=[], notes=speaker.note,
                    name_verified=speaker.verified, active=True, created_at=now, updated_at=now))
                counts["characters_created"] += 1
            characters[speaker.key] = character_id

        total_seconds = sum(((clip["duration_ms"] or 0) / 1000) + GAP_SECONDS for clip in clips)
        video_id = stable_id("VID", "video", "text-pt")
        session_id = stable_id("", "session", "text-pt")
        source_uri = str(game_root / "TEXT" / "PT")
        if db.get(ProjectVideoRecord, video_id) is None:
            db.add(ProjectVideoRecord(
                project_video_id=video_id, project_id=project_id, sequence_number=1,
                title="Legendas do jogo (TEXT/PT) com vozes originais (TRACKS/EN)",
                source_type="game", source_uri=source_uri, source_key="soul-reaver-2:text-pt",
                duration_seconds=round(total_seconds, 3), block_duration_seconds=round(total_seconds + 1, 3),
                first_session_id=session_id, status="ready",
                metadata_json={"catalog_only": True, "capture_complete": True,
                               "timing": "clip_offsets_on_synthetic_timeline", "clips": len(clips)},
                created_at=now, updated_at=now))
        if db.get(SessionRecord, session_id) is None:
            db.add(SessionRecord(
                session_id=session_id, project_id=project_id, project_video_id=video_id,
                source_type="game", source_uri=source_uri, source_start=0,
                requested_duration=round(total_seconds, 3), language="pt", state="complete",
                config_json={"catalog_only": True, "capture_complete": True, "block_index": 1,
                             "timing": "clip_offsets_on_synthetic_timeline",
                             "catalog_id": "soul-reaver-2-text-pt"},
                created_at=now, completed_at=now))

        scan_id = stable_id("SCN", "scan", "tracks-en")
        if db.get(GameAudioScanRun, scan_id) is None:
            db.add(GameAudioScanRun(
                scan_id=scan_id, project_id=project_id, root_path=str(game_root / "TRACKS" / "EN"),
                game_version=project.game_version, status="complete", started_at=now, completed_at=now,
                asset_count=sum(1 for clip in clips if clip["voice_path"]),
                summary_json={"language": "en", "match": "same file name as TEXT/PT"}))

        scenes: dict[str, str] = {}
        for clip in clips:
            if clip["scene_key"] in scenes:
                continue
            scene_id = stable_id("SCE", "scene", clip["scene_key"])
            if db.get(DubbingScene, scene_id) is None:
                db.add(DubbingScene(scene_id=scene_id, project_id=project_id, key=clip["scene_key"],
                                    name=clip["scene_title"][:160],
                                    description="Ordem lida do sr2.dll (roteiro das cenas do jogo)."
                                    if clip["story_ordered"] else "Falas sem cena no roteiro do jogo.",
                                    created_at=now))
                counts["scenes"] += 1
            scenes[clip["scene_key"]] = scene_id

        timeline = 0.0
        sequence = 0
        for clip in clips:
            asset_id = None
            if clip["voice_path"] is not None:
                asset_id = stable_id("GAA", "voice", clip["name"])
                if db.get(GameAudioAsset, asset_id) is None:
                    path = clip["voice_path"]
                    db.add(GameAudioAsset(
                        asset_id=asset_id, scan_id=scan_id, project_id=project_id,
                        relative_path=f"TRACKS/EN/{path.name}", physical_path=str(path),
                        extension="ogg", asset_type="voice_clip", container_type="filesystem",
                        size_bytes=path.stat().st_size, header_magic="OggS", compressed=True,
                        encrypted=False, parse_status="parsed",
                        metadata_json={"language": "en", "codec": "vorbis",
                                       "duration_ms": clip["duration_ms"], "clip": clip["name"]},
                        created_at=now))
                    counts["audio_assets"] += 1
            else:
                counts["clips_without_voice"] += 1
            for cue in clip["cues"]:
                sequence += 1
                counts["cues"] += 1
                speaker = cue.get("speaker") or clip["speaker"]
                character_id = characters[speaker.key]
                scene_id = scenes[clip["scene_key"]]
                key = f"{clip['name']}#{cue['index']}"
                event_id = stable_id("", "event", key)
                line_id = stable_id("LIN", "line", key)
                occurrence_id = stable_id("OCC", "occurrence", key)
                start = timeline + cue["start_ms"] / 1000
                end_ms = cue["end_ms"] if cue["end_ms"] and cue["end_ms"] > cue["start_ms"] else cue["start_ms"] + 2000
                end = timeline + end_ms / 1000
                target_ms = int(end_ms - cue["start_ms"])
                if db.get(EventRecord, event_id) is None:
                    db.add(EventRecord(
                        event_id=event_id, session_id=session_id, sequence=sequence,
                        segment_id=clip["name"], start_time=round(start, 3), end_time=round(end, 3),
                        original_text=cue["pt"], processed_text=cue["pt"],
                        normalized_text=" ".join(cue["pt"].casefold().split()),
                        ocr_observations_json=[], confidence=1.0, bbox_json=[],
                        character=speaker.name, review_status="pending",
                        timing_quality="game_subtitle_file", created_at=now, updated_at=now))
                    counts["new_cues"] += 1
                if db.get(DialogueLine, line_id) is None:
                    db.add(DialogueLine(
                        line_id=line_id, project_id=project_id, character_id=character_id,
                        source_language="en", dub_language="pt-BR", source_text=cue["en"] or cue["pt"],
                        dub_text=cue["pt"],
                        direction=("Narração em primeira pessoa (voz interior)."
                                   if clip["name"].startswith("RVO") else
                                   "Seguir a intenção do áudio original em inglês."),
                        editorial_status="pending", created_at=now, updated_at=now))
                if db.get(DialogueOccurrence, occurrence_id) is None:
                    db.add(DialogueOccurrence(
                        occurrence_id=occurrence_id, line_id=line_id, scene_id=scene_id, local_sequence=sequence,
                        condition_json={"source": "soul-reaver-2-text", "clip": clip["name"],
                                        "cue_index": cue["index"], "cue_start_ms": cue["start_ms"],
                                        "cue_end_ms": end_ms, "clip_duration_ms": clip["duration_ms"],
                                        "cues_in_clip": len(clip["cues"])},
                        target_duration_ms=target_ms, runtime_trigger_id=clip["name"],
                        runtime_trigger_type="sr2_voice_clip", status="mapped" if asset_id else "unmapped",
                        created_at=now))
                    db.add(CaptureLink(
                        capture_link_id=stable_id("CLK", "link", key), occurrence_id=occurrence_id,
                        session_id=session_id, event_id=event_id, source_start_time=round(start, 3),
                        source_end_time=round(end, 3), confidence=1.0, created_at=now))
                # Re-runs move existing rows to the story order and fix speakers,
                # without touching text the user already reviewed.
                event = db.get(EventRecord, event_id)
                if event is not None:
                    if event.sequence != sequence or abs(event.start_time - round(start, 3)) > 0.0005:
                        counts["reordered"] += 1
                    event.sequence, event.start_time, event.end_time = sequence, round(start, 3), round(end, 3)
                    if event.review_status == "pending" and event.character != speaker.name:
                        event.character = speaker.name
                        counts["speaker_fixed"] += 1
                line = db.get(DialogueLine, line_id)
                if line is not None and line.character_id != character_id and (
                        line.editorial_status == "pending" or line.character_id is None):
                    line.character_id = character_id
                    line.updated_at = now
                occurrence = db.get(DialogueOccurrence, occurrence_id)
                if occurrence is not None:
                    occurrence.local_sequence = sequence
                    occurrence.scene_id = scene_id
                    occurrence.condition_json = {**(occurrence.condition_json or {}),
                                                 "scene": clip["scene_title"],
                                                 "story_ordered": clip["story_ordered"]}
                capture_link = db.get(CaptureLink, stable_id("CLK", "link", key))
                if capture_link is not None:
                    capture_link.source_start_time, capture_link.source_end_time = round(start, 3), round(end, 3)
                link_id = stable_id("GAL", "audio-link", key)
                if asset_id and db.get(GameAudioDialogueLink, link_id) is None:
                    db.add(GameAudioDialogueLink(
                        link_id=link_id, occurrence_id=occurrence_id, audio_asset_id=asset_id,
                        status="confirmed", match_method="same_filename_subtitle", confidence=1.0,
                        evidence_json={"clip": clip["name"], "start_ms": cue["start_ms"], "end_ms": end_ms,
                                       "language": "en", "text": cue["en"]},
                        created_at=now))
                    counts["audio_links"] += 1
            timeline += (clip["duration_ms"] or 0) / 1000 + GAP_SECONDS
    return {**counts, "project_id": project_id, "session_id": session_id, "video_id": video_id}


REFERENCE_GAP_MS = 350


def pick_reference(clips: list[dict], speaker_key: str) -> list[dict]:
    """Choose the voice sample OmniVoice will clone.

    Prefer one clean spoken cue of 3–10 s (longest text first, dialogue before
    narration). Characters that only have short barks get several of their own
    lines joined with short pauses until the sample reaches 3–10 s, which is
    the range the clone model needs. Returns the cues to use, in order.
    """
    single, short = [], []
    for clip in clips:
        if clip["voice_path"] is None:
            continue
        for cue in clip["cues"]:
            if (cue.get("speaker") or clip["speaker"]).key != speaker_key:
                continue
            if not cue["en"] or not cue["end_ms"]:
                continue
            length = cue["end_ms"] - cue["start_ms"]
            if 3000 <= length <= 10000:
                # Narration (RVO) is calmer; prefer spoken dialogue for the base voice.
                penalty = 1 if clip["name"].startswith("RVO") else 0
                single.append((penalty, -len(cue["en"]), clip["name"], cue, clip))
            elif 500 <= length < 3000:
                short.append((-length, clip["name"], cue, clip))
    if single:
        _, _, _, cue, clip = sorted(single, key=lambda item: item[:3])[0]
        return [{"clip": clip, "cue": cue}]
    chosen, total, texts = [], 0, set()
    for _, _, cue, clip in sorted(short, key=lambda item: item[:2]):
        length = cue["end_ms"] - cue["start_ms"]
        text = " ".join(cue["en"].casefold().split())
        if text in texts or total + length + (REFERENCE_GAP_MS if chosen else 0) > 10000:
            continue
        chosen.append({"clip": clip, "cue": cue})
        texts.add(text)
        total += length + (REFERENCE_GAP_MS if len(chosen) > 1 else 0)
        if total >= 4500:
            break
    return chosen


def render_reference(parts: list[dict], destination: Path) -> None:
    """Cut the chosen cues from the original OGG files and join them with short pauses."""
    inputs, chains, sequence = [], [], []
    for index, part in enumerate(parts):
        cue, clip = part["cue"], part["clip"]
        inputs += ["-ss", f"{cue['start_ms'] / 1000:.3f}", "-t", f"{(cue['end_ms'] - cue['start_ms']) / 1000:.3f}",
                   "-i", str(clip["voice_path"])]
        chains.append(f"[{index}:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=mono[a{index}]")
    gaps = len(parts) - 1
    if gaps:
        silence = len(parts)
        inputs += ["-f", "lavfi", "-t", f"{REFERENCE_GAP_MS / 1000:.3f}", "-i", "anullsrc=r=44100:cl=mono"]
        chains.append(f"[{silence}:a]aformat=sample_fmts=fltp:channel_layouts=mono,asplit={gaps}"
                      + "".join(f"[s{index}]" for index in range(gaps)))
    for index in range(len(parts)):
        if index:
            sequence.append(f"[s{index - 1}]")
        sequence.append(f"[a{index}]")
    graph = ";".join(chains + ["".join(sequence) + f"concat=n={len(sequence)}:v=0:a=1[out]"])
    subprocess.run(["ffmpeg", "-v", "error", "-y", *inputs, "-filter_complex", graph, "-map", "[out]",
                    "-ac", "1", "-ar", "44100", str(destination)], check=True)


def attach_voice_references(store: DubSyncStore, data_root: Path, clips: list[dict], project_id: str) -> list[dict]:
    from Dupsync.database.models import VoiceReferenceAsset
    from Dupsync.dubbing.audio import normalize_reference
    from Dupsync.dubbing.service import DubbingService
    from Dupsync.projects.context import reset_project_context, set_project_context

    service = DubbingService(store, data_root)
    token = set_project_context(project_id)
    results = []
    speakers = {clip["speaker"] for clip in clips} | {
        cue["speaker"] for clip in clips for cue in clip["cues"] if cue.get("speaker")}
    try:
        for speaker in sorted(speakers, key=lambda item: item.name):
            character_id = stable_id("CHR", "character", speaker.key)
            with store.Session() as db:
                existing = db.scalar(select(VoiceProfile).where(
                    VoiceProfile.character_id == character_id, VoiceProfile.active.is_(True)))
                reference = db.get(VoiceReferenceAsset, existing.reference_asset_id) \
                    if existing is not None and existing.reference_asset_id else None
            # Keep voices that are ready, and any reference someone uploaded by hand.
            if reference is not None and (reference.quality_status == "ready" or reference.source_type != "game_reference"):
                results.append({"character": speaker.name, "status": "already_has_voice"})
                continue
            if not speaker.verified:
                results.append({"character": speaker.name, "status": "needs_name_confirmation"})
                continue
            parts = pick_reference(clips, speaker.key)
            if not parts:
                results.append({"character": speaker.name, "status": "no_clean_sample"})
                continue
            if existing is None:
                profile_id = service.save_voice_profile({
                    "character_id": character_id, "name": f"{speaker.name} · voz original (EN)",
                    "language": "pt-BR", "voice_mode": "clone", "use_authorized": True,
                    "default_speed": 1.0, "default_instruct": "",
                }, auto_sync_roi=False)["voice_profile_id"]
            else:
                profile_id = existing.voice_profile_id
            folder = service.project_data_root / "voices" / speaker.key
            folder.mkdir(parents=True, exist_ok=True)
            label = "+".join(f"{part['clip']['name']}_{part['cue']['index']}" for part in parts)[:120]
            original = folder / f"{label}.wav"
            normalized = folder / f"reference-24khz-{len(parts)}.wav"
            render_reference(parts, original)
            metadata = normalize_reference(original, normalized)
            text = " ".join(part["cue"]["en"].strip() for part in parts)
            sources = "; ".join(f"TRACKS/EN/{part['clip']['name']}.OGG {part['cue']['start_ms']}–{part['cue']['end_ms']} ms"
                                for part in parts)
            note = ("trecho original do jogo escolhido automaticamente (3–10 s)." if len(parts) == 1 else
                    f"{len(parts)} falas curtas do próprio personagem unidas com pausas de {REFERENCE_GAP_MS} ms "
                    "para chegar a 3–10 s.")
            service.add_reference(profile_id, original, normalized, metadata, text, "game_reference",
                                  f"{sources}. {note}"[:500])
            service.assign_character_voice(character_id, profile_id)
            results.append({"character": speaker.name, "status": "voice_created" if existing is None else "voice_improved",
                            "clips": [part["clip"]["name"] for part in parts],
                            "seconds": round(metadata["duration_ms"] / 1000, 2), "quality": metadata["quality_status"]})
    finally:
        reset_project_context(token)
    return results


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--game-root", type=Path, default=DEFAULT_GAME_ROOT)
    parser.add_argument("--data-root", type=Path, default=root / ".data")
    parser.add_argument("--dry-run", action="store_true", help="Só lê os arquivos e mostra o resumo.")
    parser.add_argument("--skip-voices", action="store_true", help="Não cria as vozes de referência.")
    args = parser.parse_args()

    clips = build_catalog(args.game_root)
    speakers: dict[str, int] = {}
    for clip in clips:
        speakers[clip["speaker"].name] = speakers.get(clip["speaker"].name, 0) + len(clip["cues"])
    result: dict = {"clips": len(clips), "cues": sum(len(clip["cues"]) for clip in clips),
                    "speakers": dict(sorted(speakers.items(), key=lambda item: -item[1]))}
    if not args.dry_run:
        store = DubSyncStore(args.data_root / "dubsync.sqlite3")
        try:
            result["import"] = import_catalog(store, args.game_root, clips)
            if not args.skip_voices:
                result["voices"] = attach_voice_references(store, args.data_root, clips,
                                                           result["import"]["project_id"])
        finally:
            store.engine.dispose()
    print(json.dumps(result, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
