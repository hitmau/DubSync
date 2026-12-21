"""Install or restore a verified pilot without discarding the user's existing mod."""
from __future__ import annotations
import argparse
import csv
import hashlib
import json
import os
import shutil
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import AudioTake, DialogueOccurrence
from Dupsync.database.store import DubSyncStore
from Dupsync.integration.adapters.gtav_awc import read_open_rpf_member
from Dupsync.scripts.import_gtav_catalog import compact

ROOT = Path(__file__).resolve().parents[1] / '.data'
PILOTS = (ROOT / 'projects/gta-v-enhanced/runtime/pilot').resolve()
GAME_MOD = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced\mods\x64\audio\sfx\SS_NP.rpf')
PROJECT = 'ea17095a-3e08-50dc-b322-72b9c35106d2'

def sha(path):
    with path.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()

def atomic_json(path, value):
    temp = path.with_suffix('.json.tmp')
    temp.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')
    os.replace(temp, path)

def assert_game_closed():
    result = subprocess.run(['tasklist', '/fo', 'csv', '/nh'], capture_output=True, text=True, check=True)
    names = {row[0].lower() for row in csv.reader(result.stdout.splitlines()) if row}
    if any(name.startswith(('gta5', 'playgtav', 'gtavlauncher')) for name in names):
        raise RuntimeError('Feche o GTA V antes de modificar o arquivo de áudio.')

def copy_atomic(source, target, expected, previous):
    temporary = target.with_name(target.name + '.dubsync-tmp')
    if temporary.exists():
        raise RuntimeError(f'Arquivo temporário já existe: {temporary}')
    try:
        shutil.copy2(source, temporary)
        if sha(temporary) != expected:
            raise RuntimeError('A cópia temporária não corresponde ao arquivo validado.')
        assert_game_closed()
        if sha(target) != previous:
            raise RuntimeError('O mod mudou durante a cópia; nenhuma substituição realizada.')
        os.replace(temporary, target)
    finally:
        if temporary.exists():
            temporary.unlink()

def update_db(manifest, installed):
    store = DubSyncStore(ROOT / 'dubsync.sqlite3')
    with store.Session.begin() as db:
        for item in manifest['takes']:
            occurrence = db.get(DialogueOccurrence, compact('OCC', 'proaud:' + item['key']))
            take = db.get(AudioTake, item['take_id'])
            if not occurrence or not take or take.occurrence_id != occurrence.occurrence_id:
                raise RuntimeError('O take não corresponde à ocorrência do piloto.')
            data = dict(occurrence.condition_json or {})
            if installed:
                data['game_installation'] = {'status': 'installed_unverified', 'take_id': item['take_id'],
                    'manifest': str(manifest['manifest_path']), 'installed_sha256': manifest['output_sha256']}
            else:
                data.pop('game_installation', None)
            occurrence.condition_json = data
    store.engine.dispose()

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['install', 'restore'])
    parser.add_argument('manifest', type=Path)
    args = parser.parse_args()
    path = args.manifest.resolve()
    if path.name != 'manifest.json' or path.parent.parent != PILOTS:
        raise ValueError('O manifesto deve estar dentro de um pacote piloto do projeto GTA.')
    manifest = json.loads(path.read_text(encoding='utf-8'))
    if manifest.get('project_id') != PROJECT or Path(manifest['source_rpf']).resolve() != GAME_MOD.resolve():
        raise ValueError('O manifesto não corresponde ao arquivo e projeto esperados.')
    package, backup = path.parent / 'SS_NP.rpf', path.parent / 'SS_NP.before-dubsync.rpf'
    manifest['manifest_path'] = str(path)
    assert_game_closed()
    if args.action == 'install':
        if sha(package) != manifest['output_sha256']:
            raise RuntimeError('O pacote mudou após a validação.')
        if sha(GAME_MOD) != manifest['source_sha256']:
            raise RuntimeError('O mod instalado mudou desde a criação do pacote; gere um novo pacote.')
        if read_open_rpf_member(package, 'pro.awc') != (path.parent / 'pro.awc').read_bytes():
            raise RuntimeError('O áudio dentro do pacote não corresponde ao áudio validado.')
        if backup.exists() and sha(backup) != manifest['source_sha256']:
            raise RuntimeError('O backup existente não corresponde ao mod original.')
        if not backup.exists():
            shutil.copy2(GAME_MOD, backup)
        if sha(backup) != manifest['source_sha256']:
            raise RuntimeError('A cópia de segurança falhou na conferência.')
        manifest['backup_path'] = str(backup)
        manifest['installation_state'] = 'prepared'
        atomic_json(path, manifest)
        if sha(GAME_MOD) != manifest['source_sha256']:
            raise RuntimeError('O mod mudou durante a preparação; nenhuma instalação realizada.')
        copy_atomic(package, GAME_MOD, manifest['output_sha256'], manifest['source_sha256'])
        manifest.update(installed=True, playback_verified=False, installation_state='installed',
                        installed_at=datetime.now(timezone.utc).isoformat())
        atomic_json(path, manifest)
        update_db(manifest, True)
        print('Piloto instalado; reprodução no jogo ainda não verificada.')
        print('Backup:', backup)
    else:
        if not backup.exists() or sha(backup) != manifest['source_sha256']:
            raise RuntimeError('Backup ausente ou inválido.')
        if sha(GAME_MOD) != manifest['output_sha256']:
            raise RuntimeError('O mod foi alterado após a instalação; restauração automática cancelada.')
        copy_atomic(backup, GAME_MOD, manifest['source_sha256'], manifest['output_sha256'])
        manifest.update(installed=False, playback_verified=False, installation_state='restored',
                        restored_at=datetime.now(timezone.utc).isoformat())
        atomic_json(path, manifest)
        update_db(manifest, False)
        print('Mod anterior restaurado e backup preservado.')

if __name__ == '__main__':
    main()
