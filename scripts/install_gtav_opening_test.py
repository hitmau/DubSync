"""Install the validated opening-scene test; preserve the isolated previous mod."""
from __future__ import annotations
import argparse
import hashlib
import json
import os
import shutil
import sys
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.integration.adapters.gtav_awc import read_open_rpf_member
from Dupsync.scripts.diagnose_gtav_cutscenes import game_closed

ROOT = (Path(__file__).resolve().parents[1] / '.data/projects/gta-v-enhanced/runtime/pilot').resolve()
TARGET = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced\mods\x64\audio\sfx\PROLOGUE.rpf')
OLD = TARGET.with_name(TARGET.name + '.dubsync-diagnostic')

def sha(path):
    with path.open('rb') as f: return hashlib.file_digest(f,'sha256').hexdigest()

def main():
    p = argparse.ArgumentParser()
    p.add_argument('manifest',type=Path)
    path = p.parse_args().manifest.resolve()
    if path.name != 'manifest.json' or path.parent.parent != ROOT or not path.parent.name.startswith('opening-'):
        raise ValueError('Manifesto de cena inesperado')
    m = json.loads(path.read_text(encoding='utf-8'))
    archive, awc = path.parent/'PROLOGUE.rpf',path.parent/'pro_ig_1_sync_mastered_only.awc'
    game_closed()
    if TARGET.exists(): raise RuntimeError('Já existe um banco da cena ativo; nenhuma substituição realizada.')
    if Path(m['source_rpf']).resolve() != OLD.resolve() or sha(OLD) != m['source_sha256']:
        raise RuntimeError('A cópia anterior da cena mudou ou está ausente.')
    if sha(archive) != m['output_sha256'] or read_open_rpf_member(archive,m['member']) != awc.read_bytes():
        raise RuntimeError('A cópia preparada não passou na verificação.')
    temp = TARGET.with_name(TARGET.name + '.dubsync-install-tmp')
    if temp.exists(): raise RuntimeError('Arquivo temporário já existe.')
    try:
        shutil.copy2(archive,temp)
        if sha(temp) != m['output_sha256']: raise RuntimeError('A cópia não passou na verificação.')
        game_closed()
        if TARGET.exists(): raise RuntimeError('A cena mudou durante a instalação.')
        os.rename(temp,TARGET)
    finally:
        if temp.exists(): temp.unlink()
    m.update(installed=True,playback_verified=False,installed_at=datetime.now(timezone.utc).isoformat(),
             installed_path=str(TARGET),previous_path=str(OLD))
    path.write_text(json.dumps(m,ensure_ascii=False,indent=2),encoding='utf-8')
    print('Cena piloto instalada; reprodução ainda não verificada.')

if __name__ == '__main__': main()
