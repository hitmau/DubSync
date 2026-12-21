"""Build a reviewable offline GTA pilot archive, preserving the installed mod.

This only writes under DubSync's project runtime directory; it never installs
the archive in the game. No take is marked as published by this script.
"""
from __future__ import annotations
import hashlib
import json
import subprocess
import sys
from datetime import datetime
from pathlib import Path
from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import AudioTake, DialogueLine, DialogueOccurrence, VoiceProfile
from Dupsync.database.store import DubSyncStore
from Dupsync.dubbing.audio import data_path
from Dupsync.integration.adapters.gtav_awc import read_open_rpf_member, replace_sfx_stream, write_open_rpf_copy
from Dupsync.scripts.import_gtav_catalog import compact

DATA = Path(__file__).resolve().parents[1] / '.data'
SOURCE = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced\mods\x64\audio\sfx\SS_NP.rpf')
PROJECT = 'ea17095a-3e08-50dc-b322-72b9c35106d2'
KEYS = ('8EEE918D','71735806','273EF0D1','7B12958B','214E8D1D','DE74E708')

def main():
    store = DubSyncStore(DATA / 'dubsync.sqlite3')
    selected = []
    with store.Session() as db:
        for key in KEYS:
            line = db.get(DialogueLine, compact('LIN','proaud:' + key))
            occurrence = db.get(DialogueOccurrence, compact('OCC','proaud:' + key))
            mapping = (occurrence.condition_json or {}).get('original_audio') if occurrence else None
            if not line or line.project_id != PROJECT or not mapping or mapping.get('member') != 'pro.awc':
                raise ValueError('Fala sem associação segura: ' + key)
            take = db.scalar(select(AudioTake).where(AudioTake.occurrence_id == occurrence.occurrence_id,
                AudioTake.status.in_(['generated','ready','approved'])).order_by(AudioTake.created_at.desc()).limit(1))
            profile = db.get(VoiceProfile, take.voice_profile_id) if take else None
            if not take or not profile or profile.character_id != line.character_id or take.text_used != line.dub_text:
                raise ValueError('Take atualizado e com perfil correto ainda não está disponível: ' + key)
            selected.append({'key': key, 'take_id': take.take_id, 'path': str(data_path(DATA,take.audio_master_path)),
                'stream_id': mapping['stream_id'], 'duration_ms': take.actual_duration_ms,
                'target_duration_ms': occurrence.target_duration_ms})
    with SOURCE.open('rb') as f: source_hash = hashlib.file_digest(f, 'sha256').hexdigest()
    awc = read_open_rpf_member(SOURCE, 'pro.awc')
    output = DATA / 'projects/gta-v-enhanced/runtime/pilot' / datetime.now().strftime('%Y%m%d-%H%M%S')
    output.mkdir(parents=True, exist_ok=False)
    for item in selected:
        rate = max(1.0, (item['duration_ms'] / item['target_duration_ms']) * 1.03)
        if rate > 1.3:
            raise ValueError('A fala precisaria de aceleração excessiva: ' + item['key'])
        path = output / (item['take_id'] + '-32k.wav')
        result = subprocess.run(['ffmpeg','-hide_banner','-loglevel','error','-y','-i',item['path'],
            '-af',f'atempo={rate:.6f}','-ar','32000','-ac','1','-c:a','pcm_s16le',str(path)], capture_output=True)
        if result.returncode: raise RuntimeError(result.stderr.decode('utf-8','replace')[-600:])
        awc = replace_sfx_stream(awc, int(item['stream_id'],16), path)
        item['tempo'] = round(rate, 4)
    payload = output / 'pro.awc'
    payload.write_bytes(awc)
    package = write_open_rpf_copy(SOURCE, output / 'SS_NP.rpf', 'pro.awc', awc, source_hash)
    if read_open_rpf_member(Path(package['path']), 'pro.awc') != awc:
        raise ValueError('A conferência do pacote reconstruído falhou')
    (output / 'manifest.json').write_text(json.dumps({'project_id': PROJECT, 'source_rpf': str(SOURCE),
        'source_sha256': source_hash, 'output_sha256': package['sha256'], 'takes': selected,
        'installed': False, 'playback_verified': False}, ensure_ascii=False, indent=2), encoding='utf-8')
    store.engine.dispose()
    print('Pacote piloto preparado para validação:', output, flush=True)

if __name__ == '__main__': main()
