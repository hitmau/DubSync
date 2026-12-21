"""Import the locally extracted GTA V Enhanced catalogue without changing game files.

Times in the created sessions are catalogue indices, not gameplay timestamps.
Run with the DubSync virtual environment. Existing dialogue edits are preserved.
"""
from __future__ import annotations

import argparse
import csv
import hashlib
import json
import sqlite3
import sys
import uuid
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import create_engine, select, func
from sqlalchemy.dialects.sqlite import insert
from sqlalchemy.orm import Session

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (CaptureLink, DialogueLine, DialogueOccurrence,
    DubbingProject, EventRecord, ProjectVideoRecord, SessionRecord)

NAMESPACE = uuid.UUID('176e1a2b-18ad-4276-933f-20519d536901')
GAME = r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced'


def ident(kind: str, key: str) -> str:
    return str(uuid.uuid5(NAMESPACE, f'{kind}:{key}'))


def compact(kind: str, key: str) -> str:
    return kind.upper()[:3] + '_' + ident(kind, key).replace('-', '')[:20].upper()


def csv_rows(path: Path):
    with path.open(encoding='utf-8-sig', newline='') as stream:
        yield from csv.DictReader(stream)


def import_catalog(catalog: Path, database: Path, backup: bool = True) -> dict:
    file_path = catalog / 'falas-ptbr.csv'
    if not database.is_file() or not file_path.is_file():
        raise FileNotFoundError('Banco de dados ou catálogo GTA não encontrado')
    checksum = hashlib.sha256(file_path.read_bytes()).hexdigest()
    meta = json.loads((catalog / 'resumo.json').read_text(encoding='utf-8'))
    if checksum != meta['sha256_csv']:
        raise ValueError('O catálogo não corresponde ao resumo verificado')
    groups = defaultdict(list)
    seen = set()
    for row in csv_rows(file_path):
        if row['id_catalogo'] in seen or not row['texto_ptbr'].strip():
            raise ValueError('Identificador duplicado ou texto em português vazio')
        seen.add(row['id_catalogo'])
        groups[row['tabela']].append(row)
    if len(seen) != meta['total_catalogado']:
        raise ValueError('Quantidade de falas não corresponde ao resumo')
    for row in csv_rows(catalog / 'ingles-sem-portugues.csv'):
        if row['id_catalogo'] in seen:
            raise ValueError('Identificador de revisão duplicado')
        seen.add(row['id_catalogo'])
        row['classificacao'] = 'ingles_sem_portugues'
        groups[row['tabela']].append(row)

    if backup:
        backup_dir = database.parent / 'backups'
        backup_dir.mkdir(exist_ok=True)
        backup_path = backup_dir / ('before-gtav-catalog-' + datetime.now().strftime('%Y%m%d-%H%M%S') + '.sqlite3')
        with sqlite3.connect(str(database)) as src, sqlite3.connect(str(backup_path)) as dst:
            src.backup(dst)
    else:
        backup_path = None
    engine = create_engine(f'sqlite:///{database.as_posix()}', connect_args={'timeout': 60})
    now = datetime.now(timezone.utc)
    project_id = ident('project', 'gta-v-enhanced')
    video_id = compact('VID', 'catalog')
    total = len(seen)
    with Session(engine) as db, db.begin():
        existing = db.scalar(select(DubbingProject).where(DubbingProject.slug == 'gta-v-enhanced'))
        if existing:
            project_id = existing.project_id
        else:
            db.add(DubbingProject(project_id=project_id, name='GTA V Enhanced', slug='gta-v-enhanced',
                game_title='Grand Theft Auto V Enhanced', game_version='1.0.1158.16',
                source_language='en', original_language='en', capture_language='en', dub_language='pt-BR',
                platform='Windows / Steam', narrative_type='branching', status='active', notes='Catálogo do jogo; tempos são índices, não tempos de jogo.', created_at=now, updated_at=now))
            db.flush()
        video = db.get(ProjectVideoRecord, video_id)
        if video and video.project_id != project_id:
            raise ValueError('Identificador do catálogo pertence a outro projeto')
        if not video:
            next_number = 1 + max([v.sequence_number for v in db.scalars(select(ProjectVideoRecord).where(ProjectVideoRecord.project_id == project_id))] or [0])
            db.add(ProjectVideoRecord(project_video_id=video_id, project_id=project_id, sequence_number=next_number,
                title='Catálogo GTA V Enhanced', source_type='game', source_uri=GAME,
                source_key='gtav-enhanced:gxt2', duration_seconds=float(total), block_duration_seconds=1.0,
                first_session_id=ident('session', sorted(groups)[0]), status='ready',
                metadata_json={'catalog_only': True, 'timing': 'synthetic_index_only', 'sha256': checksum},
                created_at=now, updated_at=now))
            db.flush()
        before_count = db.scalar(select(func.count()).select_from(DialogueLine).where(DialogueLine.project_id == project_id)) or 0
        sequence = 0
        for block_index, (table, rows) in enumerate(sorted(groups.items()), 1):
            session_id = ident('session', table)
            session = db.get(SessionRecord, session_id)
            if session and session.project_id != project_id:
                raise ValueError('Sessão do catálogo pertence a outro projeto')
            if not session:
                db.add(SessionRecord(session_id=session_id, project_id=project_id, project_video_id=video_id,
                    source_type='game', source_uri=GAME + '/' + table, source_start=float(sequence),
                    requested_duration=float(len(rows)), language='pt-BR', state='complete',
                    config_json={'catalog_only': True, 'table': table, 'block_index': block_index,
                        'catalog_id': 'gtav-enhanced', 'block_total': len(groups),
                        'timing': 'synthetic_index_only'}, created_at=now, completed_at=now))
                db.flush()
            events, lines, occurrences, links = [], [], [], []
            for local_index, row in enumerate(rows, 1):
                sequence += 1
                key = row['id_catalogo']
                line_id, occ_id = compact('LIN', key), compact('OCC', key)
                event_id = ident('event', key)
                text = row['texto_ptbr'].strip()
                original = row['texto_ingles'].strip()
                display = text or original
                events.append(dict(event_id=event_id, session_id=session_id, sequence=local_index,
                    segment_id='gtav_catalog', start_time=float(sequence-1), end_time=float(sequence),
                    original_text=original or display, processed_text=display, normalized_text=' '.join(display.casefold().split()),
                    confidence=1.0, bbox_json=[], review_status='pending', timing_quality='catalog_only', created_at=now, updated_at=now))
                lines.append(dict(line_id=line_id, project_id=project_id, character_id=None,
                    source_language='en', dub_language='pt-BR', source_text=original, dub_text=text,
                    direction='Catálogo GTA V Enhanced; personagem e áudio original ainda não mapeados.',
                    editorial_status='pending', created_at=now, updated_at=now))
                occurrences.append(dict(occurrence_id=occ_id, line_id=line_id, local_sequence=local_index,
                    condition_json={'source': 'gtav_gxt2', 'catalog_only': True, 'table': table,
                        'hash': row['hash'], 'catalog_id': key, 'classification': row['classificacao'],
                        'origins': row['origens'], 'timing': 'synthetic_index_only'},
                    runtime_trigger_id=None, runtime_trigger_type=None,
                    status='unmapped', created_at=now))
                links.append(dict(capture_link_id=compact('CLK', key), occurrence_id=occ_id, session_id=session_id,
                    event_id=event_id, source_start_time=float(sequence-1), source_end_time=float(sequence),
                    confidence=1.0, created_at=now))
            for model, data in ((EventRecord,events),(DialogueLine,lines),(DialogueOccurrence,occurrences),(CaptureLink,links)):
                for offset in range(0, len(data), 500):
                    db.execute(insert(model).on_conflict_do_nothing(), data[offset:offset+500])
        inserted = (db.scalar(select(func.count()).select_from(DialogueLine).where(DialogueLine.project_id == project_id)) or 0) - before_count
    engine.dispose()
    return {'project_id': project_id, 'catalog_entries': total, 'tables': len(groups),
            'new_lines': inserted, 'backup': str(backup_path) if backup_path else None}


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--catalog', required=True, type=Path)
    parser.add_argument('--database', required=True, type=Path)
    parser.add_argument('--no-backup', action='store_true')
    args = parser.parse_args()
    print(json.dumps(import_catalog(args.catalog, args.database, not args.no_backup), ensure_ascii=False, indent=2))
