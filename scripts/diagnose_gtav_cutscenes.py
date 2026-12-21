"""Temporarily isolate existing prologue cutscene mods without deleting them."""
from __future__ import annotations
import argparse
import csv
import hashlib
import json
import os
import subprocess
from datetime import datetime, timezone
from pathlib import Path

MODS = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced\mods\x64\audio\sfx')
STATE = Path(__file__).resolve().parents[1] / '.data/projects/gta-v-enhanced/runtime/pilot/cutscene-diagnostic.json'
NAMES = ('PROLOGUE.rpf', 'CUTSCENE_MASTERED_ONLY.rpf')

def sha(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()

def game_closed():
    p = subprocess.run(['tasklist', '/fo', 'csv', '/nh'], capture_output=True, text=True, check=True)
    names = [r[0].lower() for r in csv.reader(p.stdout.splitlines()) if r]
    if any(n.startswith(('gta5', 'playgtav', 'gtavlauncher')) for n in names):
        raise RuntimeError('Feche o jogo e aguarde o encerramento do launcher antes do teste.')

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=('isolate', 'restore', 'isolate-speech', 'restore-speech'))
    action = parser.parse_args().action
    game_closed()
    speech = action.endswith('-speech')
    state = STATE.with_name('speech-diagnostic.json') if speech else STATE
    names = ('SS_NP.rpf',) if speech else NAMES
    paths = [(MODS / name, MODS / (name + '.dubsync-diagnostic')) for name in names]
    if action.startswith('isolate'):
        if state.exists() or any(not a.is_file() or b.exists() for a,b in paths):
            raise RuntimeError('Estado inesperado: os arquivos do teste precisam ser conferidos.')
        record = {'created_at': datetime.now(timezone.utc).isoformat(), 'files':
                  [{'original': str(a), 'isolated': str(b), 'sha256': sha(a)} for a,b in paths]}
        state.parent.mkdir(parents=True, exist_ok=True)
        state.write_text(json.dumps(record, indent=2), encoding='utf-8')
        moved = []
        try:
            for a,b in paths:
                os.rename(a,b)
                moved.append((a,b))
        except Exception:
            for a,b in reversed(moved):
                os.rename(b,a)
            state.unlink()
            raise
        print('Banco de falas isolado.' if speech else 'Mods das cenas isolados; piloto de falas mantido para o teste.')
    else:
        record = json.loads(state.read_text(encoding='utf-8'))
        if len(record.get('files', [])) != len(paths):
            raise RuntimeError('Registro de diagnóstico inválido.')
        for (a,b), item in zip(paths, record['files']):
            if str(a) != item['original'] or str(b) != item['isolated'] or a.exists() or not b.is_file() or sha(b) != item['sha256']:
                raise RuntimeError('Os arquivos mudaram; a restauração automática foi cancelada.')
        moved = []
        try:
            for a,b in paths:
                os.rename(b,a)
                moved.append((a,b))
        except Exception:
            for a,b in reversed(moved):
                os.rename(a,b)
            raise
        state.unlink()
        print('Mods anteriores restaurados.')

if __name__ == '__main__':
    main()
