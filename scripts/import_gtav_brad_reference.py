"""Register the independently identified original Brad Snider dialogue sample.

The AWC subsong is extracted read-only by the accompanying GTA research reader.
The identification is corroborated by the exact GXT2 hash and dialogue transcript.
"""
from __future__ import annotations

import hashlib
import argparse
import shutil
import sys
import wave
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import DubbingCharacter, DialogueLine, DialogueOccurrence, EventRecord, CaptureLink, VoiceProfile, RoiCharacterRecord
from Dupsync.database.store import DubSyncStore
from Dupsync.dubbing.audio import normalize_reference
from Dupsync.dubbing.service import DubbingService
from Dupsync.projects.context import set_project_context
from Dupsync.scripts.import_gtav_catalog import compact

PROJECT_ID = 'ea17095a-3e08-50dc-b322-72b9c35106d2'
CHARACTER_ID = 'CHR_GTAV_BRAD_SNIDER'
ROI_CHARACTER_ID = '9d72835f-9744-5c79-b0f5-d22de7d099ec'
LINE_ID = 'LIN_DF0F5CFA372C50EBB8B6'
TEXT = "You know what feels good? Not giving the walking stick twenty cents on the dollar. That's what feels good."
SOURCE = Path(__file__).resolve().parents[2] / 'work/gta-v-subtitles/pro-samples/pro-6.wav'
DATA = Path(__file__).resolve().parents[1] / '.data'
NAME = 'BRAD SNIDER'
HASH = 'F30E58B9'
TRACK = 6
SLUG = 'brad-snider'
PROOF = 'https://thegta.wiki/wiki/brad-snider/'
STREAM_HASH = '0057A716'

def configure(which: str) -> None:
    global CHARACTER_ID, ROI_CHARACTER_ID, LINE_ID, TEXT, SOURCE, NAME, HASH, TRACK, SLUG, PROOF, STREAM_HASH
    if which == 'michael':
        CHARACTER_ID = 'CHR_GTAV_MICHAEL'; ROI_CHARACTER_ID = 'ae2be004-1eea-5f2d-844a-7986d3d870af'
        NAME, HASH, TRACK, SLUG = 'MICHAEL DE SANTA', '8EEE918D', 179, 'michael-de-santa'
        STREAM_HASH = '116B3006'
        TEXT = "I say there's a chopper, there's a chopper. We stick to the plan, we're home free."
        PROOF = 'https://gta.fandom.com/wiki/Prologue/Transcript'
    elif which == 'trevor':
        CHARACTER_ID = 'CHR_GTAV_TREVOR'; ROI_CHARACTER_ID = 'e18ff222-4d89-52ea-8ea7-503a31c0c59c'
        NAME, HASH, TRACK, SLUG = 'TREVOR PHILIPS', '71735806', 196, 'trevor-philips'
        STREAM_HASH = '130C3D7E'
        TEXT = "Aarrgh! Open the door, or they'll get worse than hurt!"
        PROOF = 'https://www.grandtheftwiki.com/Prologue_(GTA_V)/Script'
    LINE_ID = compact('LIN', 'proaud:' + HASH)
    SOURCE = Path(__file__).resolve().parents[2] / 'work/gta-v-subtitles/pro-all' / f'pro-{TRACK}.wav'


def main() -> None:
    if not SOURCE.is_file():
        raise FileNotFoundError('A amostra original do prólogo ainda não foi extraída')
    with wave.open(str(SOURCE), 'rb') as audio:
        if audio.getnchannels() != 1 or audio.getframerate() != 32000 or not 3 <= audio.getnframes() / audio.getframerate() <= 10:
            raise ValueError('Formato ou duração inesperados para a amostra')
    store = DubSyncStore(DATA / 'dubsync.sqlite3')
    set_project_context(PROJECT_ID)
    service = DubbingService(store, DATA)
    with store.Session.begin() as db:
        line = db.get(DialogueLine, LINE_ID)
        if not line or line.project_id != PROJECT_ID or line.source_text != TEXT:
            raise ValueError('A fala identificada não corresponde ao catálogo')
        roi = db.get(RoiCharacterRecord, ROI_CHARACTER_ID)
        if not roi:
            roi = RoiCharacterRecord(character_id=ROI_CHARACTER_ID, project_id=PROJECT_ID,
                roi_id='gtav_catalog', name=NAME, alias='', color='#8B6BEA',
                notes=f'Personagem identificado pela fala proaud:{HASH} e áudio original da faixa {TRACK} de pro.awc.',
                active=True, created_at=datetime.now(timezone.utc), updated_at=datetime.now(timezone.utc))
            db.add(roi)
            db.flush()
        elif roi.project_id != PROJECT_ID:
            raise ValueError('Identificador do cadastro pertence a outro projeto')
        character = db.get(DubbingCharacter, CHARACTER_ID)
        if not character:
            character = DubbingCharacter(character_id=CHARACTER_ID, project_id=PROJECT_ID,
                name=NAME, display_name=NAME, aliases_json=[],
                notes=f'Fala proaud:{HASH} identificada em {PROOF}; áudio original de SS_NP.rpf/pro.awc, faixa {TRACK}.',
                name_verified=True, active=True, created_at=datetime.now(timezone.utc), updated_at=datetime.now(timezone.utc))
            db.add(character)
        if character.project_id != PROJECT_ID:
            raise ValueError('Identificador do personagem pertence a outro projeto')
        if not character.legacy_character_profile_id:
            character.legacy_character_profile_id = ROI_CHARACTER_ID
        if not line.character_id:
            line.character_id = CHARACTER_ID
            for event in db.scalars(select(EventRecord).join(CaptureLink, CaptureLink.event_id == EventRecord.event_id).join(
                    DialogueOccurrence, DialogueOccurrence.occurrence_id == CaptureLink.occurrence_id).where(
                    DialogueOccurrence.line_id == LINE_ID)):
                if not event.character:
                    event.character = NAME
        occurrence = db.scalar(select(DialogueOccurrence).where(DialogueOccurrence.line_id == LINE_ID))
        if occurrence:
            condition = dict(occurrence.condition_json or {})
            if not condition.get('original_audio'):
                condition['original_audio'] = {
                    'archive': 'x64/audio/sfx/SS_NP.rpf', 'member': 'pro.awc',
                    'subsong': TRACK, 'stream_id': STREAM_HASH,
                    'original_awc_sha256': '55073f0c697fa37f89b8ab54993f1e4d2e61bf0170a6fe369ec8460aec73d925',
                    'evidence': 'local transcription matched to English GXT2; speaker corroborated by ' + PROOF,
                    'game_playback_verified': False,
                }
                occurrence.condition_json = condition
    with store.Session() as db:
        profile = db.scalar(select(VoiceProfile).where(VoiceProfile.character_id == CHARACTER_ID, VoiceProfile.active.is_(True)))
        profile_id = profile.voice_profile_id if profile else None
        existing_reference = profile.reference_asset_id if profile else None
        from Dupsync.database.models import VoiceReferenceAsset
        ref = db.get(VoiceReferenceAsset, existing_reference) if existing_reference else None
        replace_our_disputed_reference = bool(NAME == 'MICHAEL DE SANTA' and ref and
            ref.original_path.endswith('/pro-awc-track-197-original.wav'))
    if not profile_id:
        profile = service.save_voice_profile({'character_id': CHARACTER_ID, 'name': f'{NAME} · original GTA V',
            'language': 'pt-BR', 'voice_mode': 'clone', 'use_authorized': True}, auto_sync_roi=False)
        profile_id = profile['voice_profile_id']
    if not existing_reference or replace_our_disputed_reference:
        folder = DATA / 'projects/gta-v-enhanced/dubbing/voices' / SLUG
        folder.mkdir(parents=True, exist_ok=True)
        original, normalized = folder / f'pro-awc-track-{TRACK}-original.wav', folder / f'pro-awc-track-{TRACK}-24khz.wav'
        if original.exists() and hashlib.sha256(original.read_bytes()).digest() != hashlib.sha256(SOURCE.read_bytes()).digest():
            raise ValueError('A referência existente tem conteúdo diferente; preservada')
        if not original.exists():
            shutil.copy2(SOURCE, original)
        metadata = normalize_reference(original, normalized)
        service.add_reference(profile_id, original, normalized, metadata, TEXT, 'game_reference',
            f'GTA V Enhanced x64/audio/sfx/SS_NP.rpf/pro.awc faixa {TRACK}; proaud:{HASH}')
    with store.Session() as db:
        character = db.get(DubbingCharacter, CHARACTER_ID)
        default_profile = character.default_voice_profile_id
    if not default_profile:
        service.assign_character_voice(CHARACTER_ID, profile_id)
    with store.Session.begin() as db:
        roi = db.get(RoiCharacterRecord, ROI_CHARACTER_ID)
        original = DATA / 'projects/gta-v-enhanced/dubbing/voices' / SLUG / f'pro-awc-track-{TRACK}-original.wav'
        if original.is_file() and not roi.sample_mp3_path:
            roi.sample_mp3_path = str(original.resolve())
            roi.sample_mp3_name = original.name
            roi.sample_mp3_bytes = original.stat().st_size
    print(f'{NAME}: referência original vinculada; fala proaud:{HASH}; perfil', profile_id)
    store.engine.dispose()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('character', choices=('brad', 'michael', 'trevor'), default='brad', nargs='?')
    configure(parser.parse_args().character)
    main()
