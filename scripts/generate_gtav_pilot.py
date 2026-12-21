"""Generate only the two mapped GTA pilot lines while the shared queue is paused."""
from __future__ import annotations
import sys
import time
from pathlib import Path
from datetime import datetime, timezone
from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import AudioTake, DialogueOccurrence, DialogueLine, TtsJob, VoiceProfile, VoiceReferenceAsset
from Dupsync.database.store import DubSyncStore
from Dupsync.dubbing.audio import wav_duration_ms
from Dupsync.dubbing.service import DubbingService
from Dupsync.projects.context import set_project_context
from Dupsync.providers.omnivoice import OmniVoiceProvider
from Dupsync.scripts.import_gtav_catalog import compact

ROOT = Path(__file__).resolve().parents[1] / '.data'
PROJECT = 'ea17095a-3e08-50dc-b322-72b9c35106d2'
LINES = tuple((compact('LIN', 'proaud:' + key), compact('OCC', 'proaud:' + key), duration)
              for key, duration in (('8EEE918D',5750),('71735806',3291),('273EF0D1',2860),
                                    ('7B12958B',3561),('214E8D1D',3116),('DE74E708',3040)))

def main():
    if not (ROOT / '.omnivoice-stopped').exists():
        raise RuntimeError('A fila compartilhada precisa estar pausada para este piloto.')
    provider = OmniVoiceProvider(timeout=900)
    if not provider.model_status().get('model_loaded'):
        raise RuntimeError('O OmniVoice ainda não terminou de carregar.')
    store = DubSyncStore(ROOT / 'dubsync.sqlite3')
    set_project_context(PROJECT)
    service = DubbingService(store, ROOT)
    for line_id, occurrence_id, duration_ms in LINES:
        with store.Session.begin() as db:
            line = db.get(DialogueLine, line_id)
            occurrence = db.get(DialogueOccurrence, occurrence_id)
            if not line or line.project_id != PROJECT or not occurrence or not occurrence.condition_json.get('original_audio'):
                raise ValueError('Fala ou vínculo ao áudio não foi verificado.')
            existing = db.scalar(select(AudioTake).where(AudioTake.occurrence_id == occurrence_id,
                AudioTake.status.in_(['generated', 'publishing', 'ready', 'approved'])).limit(1))
            if existing:
                print(f'{line_id}: take já existe; preservado.', flush=True)
                continue
            occurrence.target_duration_ms = duration_ms
        result = service.create_take(line_id, occurrence_id, None, '', 1.0, override=True,
            generation_settings={'duration': (duration_ms - 100) / 1000, 'position_temperature': 0.0,
                                 'class_temperature': 0.0})
        take, job = result['take'], result['job']
        try:
            with store.Session.begin() as db:
                row, t = db.get(TtsJob, job['job_id']), db.get(AudioTake, take['take_id'])
                row.status, row.started_at, row.attempt = 'generating', datetime.now(timezone.utc), 1
                t.status = 'generating'
                profile = db.get(VoiceProfile, t.voice_profile_id)
                reference = db.get(VoiceReferenceAsset, profile.reference_asset_id)
                profile_id, ref_path, ref_text = profile.voice_profile_id, reference.normalized_path, reference.reference_text
            print(f'Preparando {line_id}...', flush=True)
            provider.prepare_voice(profile_id, ref_path, ref_text, 'pt-BR')
            temp = f'projects/gta-v-enhanced/dubbing/temp/omnivoice/{take["take_id"]}.wav'
            settings = dict(take['generation_settings_json'])
            settings.pop('voice_effect', None)
            response = provider.generate({'take_id': take['take_id'], 'voice_profile_id': profile_id,
                'voice_mode': 'clone', 'text': take['text_used'], 'language': 'pt', 'speed': 1.0,
                'instruct': '', 'generation_settings': settings, 'output_relative_path': temp})
            service.set_provider_job(job['job_id'], response['job_id'])
            print(f'Gerando {line_id}...', flush=True)
            deadline = time.monotonic() + 900
            while time.monotonic() < deadline:
                status = provider.job(response['job_id'])
                if status.get('status') in ('completed','error'): break
                time.sleep(2)
            else: raise TimeoutError('Geração excedeu o prazo')
            if status.get('status') != 'completed':
                raise RuntimeError(status.get('error') or 'Falha no OmniVoice')
            data = provider.audio(take['take_id'])
            if len(data) <= 44: raise ValueError('Áudio retornado vazio')
            final = service.project_audio_path(occurrence_id, take['take_id'], '.wav')
            final.parent.mkdir(parents=True, exist_ok=True)
            final.write_bytes(data)
            duration = wav_duration_ms(final)
            if duration <= 0: raise ValueError('Duração do take inválida')
            service.complete_job(job['job_id'], final, duration)
            print(f'{line_id}: take {take["take_id"]} gerado, {duration} ms.', flush=True)
        except Exception as error:
            service.fail_job(job['job_id'], str(error), retry=False)
            raise
    store.engine.dispose()

if __name__ == '__main__':
    main()
