"""Clone the opening guard from his isolated original cutscene utterance."""
from __future__ import annotations
import json
import subprocess
import sys
from pathlib import Path
from sqlalchemy import select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import DubbingCharacter, VoiceProfile
from Dupsync.database.store import DubSyncStore
from Dupsync.dubbing.audio import normalize_reference
from Dupsync.dubbing.service import DubbingService
from Dupsync.projects.context import set_project_context
from Dupsync.scripts.organize_gtav_story import PROJECT

ROOT = Path(__file__).resolve().parents[1]
TEXT = "C'mon mister, we're giving you everything you want."

def main():
    source = ROOT.parent / 'work/gta-v-subtitles/pro_mcs_1.wav'
    if not source.is_file():
        raise FileNotFoundError(source)
    store = DubSyncStore(ROOT/'.data/dubsync.sqlite3')
    set_project_context(PROJECT)
    service = DubbingService(store, ROOT/'.data')
    with store.Session() as db:
        character = db.get(DubbingCharacter, 'CHR_GTAV_BANK_GUARD')
        if not character or character.project_id != PROJECT:
            raise ValueError('Personagem do segurança não encontrado no prólogo.')
        profile = db.scalar(select(VoiceProfile).where(VoiceProfile.character_id == character.character_id,
                                                      VoiceProfile.active.is_(True)))
        pid = profile.voice_profile_id if profile else None
        ref_id = profile.reference_asset_id if profile else None
    if not pid:
        pid = service.save_voice_profile({'character_id':'CHR_GTAV_BANK_GUARD',
            'name':'SEGURANÇA DO BANCO · original GTA V','language':'pt-BR',
            'voice_mode':'clone','use_authorized':True}, auto_sync_roi=False)['voice_profile_id']
    if not ref_id:
        folder = ROOT/'.data/projects/gta-v-enhanced/dubbing/voices/bank-guard'
        folder.mkdir(parents=True, exist_ok=True)
        original, normalized = folder/'original.wav', folder/'reference-24khz.wav'
        # The preceding Michael utterance ends at 10.02; the following begins
        # at 12.78. Preserve only the guard, with no other character in the clone.
        if not original.exists():
            subprocess.run(['ffmpeg','-v','error','-n','-ss','10.05','-i',str(source),
                            '-t','2.69','-ac','1','-ar','48000',str(original)],check=True)
        metadata = normalize_reference(original, normalized)
        asset = service.add_reference(pid, original, normalized, metadata, TEXT, 'game_reference',
            'Original PROLOGUE/pro_mcs_1_mastered_only.awc 10.05–12.74s; PRO_TIE_2. '
            'Amostra curta conferida pela fala e limites de personagem da cena original.')
        # Short references require explicit review in the service. This sample
        # is shorter than the recommended 3 s, but keeps a complete single voice.
        service.approve_reference(asset['reference_id'])
    service.assign_character_voice('CHR_GTAV_BANK_GUARD', pid)
    print(json.dumps({'character':'SEGURANÇA DO BANCO','profile_id':pid,'reference_seconds':2.69},ensure_ascii=True))
    store.engine.dispose()

if __name__ == '__main__':
    main()
