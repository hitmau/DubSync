"""Associate independently corroborated prologue lines with original AWC streams."""
import hashlib
import struct
import sys
import wave
from pathlib import Path
from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import CaptureLink, DialogueLine, DialogueOccurrence, EventRecord
from Dupsync.database.store import DubSyncStore
from Dupsync.scripts.import_gtav_catalog import compact

ROOT = Path(__file__).resolve().parents[2]
DATA = ROOT / 'Dupsync/.data'
AWC = ROOT / 'work/gta-v-subtitles/pro.awc'
SHA256 = '55073f0c697fa37f89b8ab54993f1e4d2e61bf0170a6fe369ec8460aec73d925'
SOURCE = 'https://gta.fandom.com/wiki/Prologue/Transcript'
SAMPLES = (
    ('273EF0D1',10,'CHR_GTAV_TREVOR','TREVOR PHILIPS',"I got my share. It's still wide open!"),
    ('7B12958B',2,'CHR_GTAV_MICHAEL','MICHAEL DE SANTA',"Kid mighta bailed. This wasn't in the job description."),
    ('214E8D1D',188,'CHR_GTAV_BRAD_SNIDER','BRAD SNIDER','Get your fucking head down, the doors are about to blow!'),
    ('DE74E708',197,'CHR_GTAV_BRAD_SNIDER','BRAD SNIDER',"I'm setting the charges. They're on a timer, so brace yourselves!"),
    ('8EEE918D',179,'CHR_GTAV_MICHAEL','MICHAEL DE SANTA',"I say there's a chopper, there's a chopper. We stick to the plan, we're home free."),
    ('71735806',196,'CHR_GTAV_TREVOR','TREVOR PHILIPS',"Aarrgh! Open the door, or they'll get worse than hurt!"),
)

def main():
    bank = AWC.read_bytes()
    if hashlib.sha256(bank).hexdigest() != SHA256 or bank[:4] != b'ADAT':
        raise ValueError('O banco original não corresponde ao arquivo analisado.')
    flags, count = struct.unpack_from('<II', bank, 4)
    offset = 16 + (count * 2 if flags & 0x10000 else 0)
    store = DubSyncStore(DATA / 'dubsync.sqlite3')
    with store.Session.begin() as db:
        for key, track, character, name, text in SAMPLES:
            line = db.get(DialogueLine, compact('LIN', 'proaud:' + key))
            if not line or line.source_text != text or line.project_id != 'ea17095a-3e08-50dc-b322-72b9c35106d2':
                raise ValueError('Fala não corresponde ao catálogo: ' + key)
            if line.character_id and line.character_id != character:
                raise ValueError('Personagem já definido de forma diferente: ' + key)
            if not 1 <= track <= count: raise ValueError('Faixa fora do banco')
            stream_id = struct.unpack_from('<I', bank, offset + (track-1)*4)[0] & 0x1fffffff
            with wave.open(str(ROOT / f'work/gta-v-subtitles/pro-all/pro-{track}.wav'),'rb') as audio:
                duration_ms = round(audio.getnframes() * 1000 / audio.getframerate())
            occurrence = db.scalar(select(DialogueOccurrence).where(DialogueOccurrence.line_id == line.line_id))
            condition = dict(occurrence.condition_json or {})
            existing = condition.get('original_audio') or {}
            if existing and (existing.get('stream_id') != f'{stream_id:08X}' or existing.get('subsong') != track):
                raise ValueError('Mapeamento de áudio conflitante: ' + key)
            condition['original_audio'] = {'archive': 'x64/audio/sfx/SS_NP.rpf', 'member': 'pro.awc',
                'subsong': track, 'stream_id': f'{stream_id:08X}', 'original_awc_sha256': SHA256,
                'evidence': 'local audio transcription matched to English GXT2; speaker corroborated by ' + SOURCE,
                'game_playback_verified': False}
            occurrence.condition_json = condition
            occurrence.target_duration_ms = duration_ms
            line.character_id = character
            for event in db.scalars(select(EventRecord).join(CaptureLink, CaptureLink.event_id == EventRecord.event_id).where(
                    CaptureLink.occurrence_id == occurrence.occurrence_id)):
                if not event.character: event.character = name
            print(f'{name}: proaud:{key} -> pro.awc stream {stream_id:08X}, {duration_ms} ms')
    store.engine.dispose()

if __name__ == '__main__': main()
