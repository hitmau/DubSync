"""Inventory GTA V audio containers, AWC streams, and existing dialogue links."""
from __future__ import annotations

import argparse
import hashlib
import json
import sqlite3
import struct
import sys
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import func, select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (DialogueLine, DialogueOccurrence, DubbingProject,
    GameAudioAsset, GameAudioDialogueLink, GameAudioRelRecord, GameAudioScanRun, GameAudioStream)
from Dupsync.database.store import DubSyncStore
from Dupsync.integration.adapters.gtav_awc import (inspect_awc, list_open_rpf_members,
    read_open_rpf_member_path)

DATA = Path(__file__).resolve().parents[1] / '.data'
DATABASE = DATA / 'dubsync.sqlite3'
DEFAULT_ROOT = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced')
PROJECT_SLUG = 'gta-v-enhanced'
ASSET_EXTENSIONS = {'.rpf', '.awc', '.rel', '.gxt2'}
MEMBER_EXTENSIONS = {'.awc', '.rel', '.gxt2'}
ENCRYPTION_NAMES = {0: 'none', 0x4E45504F: 'open', 0x0FFFFFF9: 'aes',
                    0x0FEFFFFF: 'ng'}


def utc_now() -> datetime:
    return datetime.now(timezone.utc)


def stable_id(prefix: str, value: str) -> str:
    return prefix + '_' + hashlib.sha256(value.encode('utf-8')).hexdigest()[:20].upper()


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(4 * 1024 * 1024), b''):
            digest.update(chunk)
    return digest.hexdigest()


def rpf_header(path: Path) -> dict:
    with path.open('rb') as stream:
        header = stream.read(16)
    if len(header) != 16:
        return {'header_magic': header[:4].decode('latin1'), 'parse_status': 'invalid_header',
                'parse_message': 'Arquivo menor que o cabeçalho RPF7.'}
    magic, entry_count, names_size, encryption_code = struct.unpack('<4sIII', header)
    if magic != b'7FPR':
        return {'header_magic': magic.decode('latin1'), 'parse_status': 'unknown_format',
                'parse_message': 'Assinatura não reconhecida como RPF7.'}
    encryption = ENCRYPTION_NAMES.get(encryption_code, f'unknown_{encryption_code:08X}')
    return {'header_magic': magic.decode('ascii'), 'rpf_entry_count': entry_count,
            'rpf_names_bytes': names_size, 'encryption_code': encryption_code,
            'encryption': encryption,
            'parse_status': 'encrypted_toc' if encryption in {'ng', 'aes'} else 'header_read'}


def _make_asset(scan_id: str, project_id: str, root: Path, physical: Path,
                relative_path: str, extension: str, asset_type: str, size_bytes: int,
                *, parent_asset_id: str | None = None, member_path: str | None = None,
                sha256: str | None = None, header_magic: str | None = None,
                encryption: str | None = None, compressed: bool | None = None,
                encrypted: bool | None = None, parse_status: str = 'indexed',
                parse_message: str | None = None, metadata: dict | None = None,
                container_type: str = 'filesystem') -> dict:
    rel_key = relative_path.replace('\\', '/').casefold()
    asset_id = stable_id('GAA', scan_id + '|' + rel_key)
    return {
        'asset_id': asset_id, 'scan_id': scan_id, 'project_id': project_id,
        'parent_asset_id': parent_asset_id, 'relative_path': relative_path.replace('\\', '/'),
        'physical_path': str(physical.resolve()), 'member_path': member_path,
        'extension': extension.lower(), 'asset_type': asset_type,
        'container_type': container_type, 'size_bytes': int(size_bytes), 'sha256': sha256,
        'header_magic': header_magic, 'encryption': encryption, 'compressed': compressed,
        'encrypted': encrypted, 'parse_status': parse_status, 'parse_message': parse_message,
        'metadata_json': metadata or {}, 'created_at': utc_now(),
    }


def _stream_rows(asset: dict, awc_data: bytes) -> tuple[str, dict, list[dict]]:
    parsed = inspect_awc(awc_data)
    rows = []
    for item in parsed['streams']:
        record_id = stable_id('GAS', f"{asset['asset_id']}|{item['stream_index']}|{item['stream_id']}")
        rows.append({
            'stream_record_id': record_id, 'asset_id': asset['asset_id'],
            'stream_index': item['stream_index'], 'stream_id': item['stream_id'],
            'sample_count': item['sample_count'], 'sample_rate': item['sample_rate'],
            'channels': item['channels'], 'duration_ms': item['duration_ms'],
            'codec': item['codec'], 'data_bytes': item['data_bytes'],
            'tags_json': item['tags'],
            'metadata_json': {'awc_flags': parsed['flags'], 'header_magic': parsed['header_magic']},
        })
    return parsed['header_magic'], parsed, rows


def _backup_before_migration(database: Path) -> Path | None:
    if not database.is_file():
        return None
    with sqlite3.connect(database) as source:
        version = int(source.execute('PRAGMA user_version').fetchone()[0])
    if version >= 11:
        return None
    backup_dir = database.parent / 'backups'
    backup_dir.mkdir(parents=True, exist_ok=True)
    backup = backup_dir / ('before-gtav-audio-inventory-' + datetime.now().strftime('%Y%m%d-%H%M%S') + '.sqlite3')
    with sqlite3.connect(database) as source, sqlite3.connect(backup) as destination:
        source.backup(destination)
    return backup


def _archive_relative(path: Path, root: Path) -> str:
    return path.relative_to(root).as_posix()


def _add_dialogue_links(store: DubSyncStore, project_id: str, assets: list[dict],
                        streams: list[dict], scan_id: str) -> int:
    def value(record, key: str, default=None):
        return record.get(key, default) if isinstance(record, dict) else getattr(record, key, default)

    by_archive_member: dict[tuple[str, str], list[dict]] = {}
    streams_by_asset_id: dict[str, dict[str, dict]] = {}
    for asset in assets:
        if value(asset, 'asset_type') != 'audio_bank':
            continue
        member_path = value(asset, 'member_path')
        if not member_path:
            continue
        metadata = value(asset, 'metadata_json', {}) or {}
        archive_name = str(metadata.get('containing_archive') or Path(value(asset, 'physical_path')).name).casefold()
        key = (archive_name, member_path.replace('\\', '/').casefold())
        by_archive_member.setdefault(key, []).append(asset)
    for stream in streams:
        streams_by_asset_id.setdefault(stream['asset_id'], {})[stream['stream_id'].upper()] = stream

    links = []
    with store.Session() as db:
        existing_link_ids = set(db.scalars(select(GameAudioDialogueLink.link_id)).all())
        occurrences = db.execute(select(DialogueOccurrence, DialogueLine)
            .join(DialogueLine, DialogueLine.line_id == DialogueOccurrence.line_id)
            .where(DialogueLine.project_id == project_id)).all()
        for occurrence, line in occurrences:
            condition = occurrence.condition_json or {}
            original = condition.get('original_audio') or {}
            archive = str(original.get('archive') or '')
            member = str(original.get('member') or '')
            stream_id = str(original.get('stream_id') or '').upper()
            if archive and member and stream_id:
                candidates = by_archive_member.get((Path(archive.replace('\\', '/')).name.casefold(),
                    member.replace('\\', '/').casefold()), [])
                for asset in candidates:
                    asset_id = value(asset, 'asset_id')
                    stream = streams_by_asset_id.get(asset_id, {}).get(stream_id)
                    if not stream:
                        continue
                    evidence = {'role': 'catalog_original_audio_reference', 'archive': archive,
                        'member': member, 'stream_id': stream_id, 'catalog_evidence': original.get('evidence'),
                        'scan_id': scan_id, 'line_text': line.source_text}
                    link_id = stable_id('GAL', f"{scan_id}|{occurrence.occurrence_id}|{asset_id}|{stream['stream_record_id']}|reference")
                    if link_id in existing_link_ids:
                        continue
                    links.append({'link_id': link_id,
                        'occurrence_id': occurrence.occurrence_id, 'audio_asset_id': asset_id,
                        'stream_record_id': stream['stream_record_id'], 'status': 'source_identified',
                        'match_method': 'existing_catalog_audio_reference', 'confidence': 0.9,
                        'evidence_json': evidence, 'created_at': utc_now()})

            mismatch = original.get('scene_opening_mismatch') or {}
            installation = condition.get('game_installation') or {}
            if installation.get('status') != 'playback_verified' or mismatch.get('status') != 'playback_verified':
                continue
            actual_archive = str(mismatch.get('actual_archive') or '')
            actual_member = str(mismatch.get('actual_member') or '')
            if not actual_archive or not actual_member:
                continue
            candidates = by_archive_member.get((Path(actual_archive.replace('\\', '/')).name.casefold(),
                actual_member.replace('\\', '/').casefold()), [])
            for asset in candidates:
                asset_id = value(asset, 'asset_id')
                link_id = stable_id('GAL', f"{scan_id}|{occurrence.occurrence_id}|{asset_id}|playback")
                if link_id in existing_link_ids:
                    continue
                evidence = {'role': 'playback_verified_scene_asset', 'manifest': installation.get('manifest'),
                    'installed_sha256': installation.get('installed_sha256'),
                    'verified_at': installation.get('verified_at'), 'scan_id': scan_id,
                    'subtitle_hash': mismatch.get('subtitle_hash')}
                links.append({'link_id': link_id,
                    'occurrence_id': occurrence.occurrence_id, 'audio_asset_id': asset_id,
                    'stream_record_id': None, 'status': 'playback_verified',
                    'match_method': 'installed_manifest_and_user_playback', 'confidence': 1.0,
                    'evidence_json': evidence, 'created_at': utc_now()})
    if links:
        with store.Session.begin() as db:
            db.add_all(GameAudioDialogueLink(**item) for item in links)
    return len(links)


def scan(root: Path, database: Path = DATABASE) -> dict:
    root = root.expanduser().resolve(strict=True)
    database = database.expanduser().resolve(strict=True)
    if not root.is_dir():
        raise ValueError('A raiz do jogo precisa ser uma pasta existente.')
    backup = _backup_before_migration(database)
    store = DubSyncStore(database)
    with store.Session() as db:
        project = db.scalar(select(DubbingProject).where(DubbingProject.slug == PROJECT_SLUG))
        previous_run = db.scalar(select(GameAudioScanRun).where(
            GameAudioScanRun.project_id == project.project_id if project else False)
            .order_by(GameAudioScanRun.started_at.desc()).limit(1))
        cached_assets = list(db.scalars(select(GameAudioAsset).where(
            GameAudioAsset.scan_id == previous_run.scan_id,
            GameAudioAsset.container_type == 'filesystem',
            GameAudioAsset.asset_type == 'archive'))) if previous_run else []
    if not project:
        raise ValueError('Projeto GTA V Enhanced não encontrado no banco DubSync.')
    project_id = project.project_id
    game_version = project.game_version
    hash_cache = {asset.relative_path.casefold(): (asset.size_bytes,
        (asset.metadata_json or {}).get('physical_mtime_ns'), asset.sha256) for asset in cached_assets}
    scan_id = stable_id('GAS', str(root) + '|' + utc_now().isoformat())
    started = utc_now()
    archive_paths = sorted(path for path in root.rglob('*') if path.is_file() and path.suffix.lower() == '.rpf')
    direct_paths = sorted(path for path in root.rglob('*') if path.is_file()
                          and path.suffix.lower() in ASSET_EXTENSIONS and path.suffix.lower() != '.rpf')
    paths = archive_paths + direct_paths
    scan_row = GameAudioScanRun(scan_id=scan_id, project_id=project_id, root_path=str(root),
        game_version=game_version, status='running', started_at=started, summary_json={})
    with store.Session.begin() as db:
        db.add(scan_row)

    assets: list[dict] = []
    streams: list[dict] = []
    parse_errors = []
    encrypted_archives = 0
    banks_seen = 0
    hashes_computed = 0
    hashes_reused = 0
    for index, path in enumerate(paths, 1):
        rel = _archive_relative(path, root)
        ext = path.suffix.lower()
        stat = path.stat()
        cached = hash_cache.get(rel.casefold())
        if cached and cached[0] == stat.st_size and cached[1] == stat.st_mtime_ns and cached[2]:
            digest = cached[2]
            hashes_reused += 1
        else:
            digest = sha256_file(path)
            hashes_computed += 1
        if ext == '.rpf':
            header = rpf_header(path)
            asset = _make_asset(scan_id, project_id, root, path, rel, ext, 'archive',
                path.stat().st_size, sha256=digest, header_magic=header.get('header_magic'),
                encryption=header.get('encryption'), encrypted=header.get('encryption') not in ('open', 'none'),
                parse_status=header.get('parse_status', 'unknown'), parse_message=header.get('parse_message'),
                metadata={**header, 'physical_mtime_ns': stat.st_mtime_ns})
            assets.append(asset)
            if asset['parse_status'] == 'encrypted_toc':
                encrypted_archives += 1
            elif asset['parse_status'] == 'header_read':
                try:
                    members = list_open_rpf_members(path)
                    asset['parse_status'] = 'enumerated'
                    asset['metadata_json']['enumerated_member_count'] = len(members)
                    for member in members:
                        member_path = member['path']
                        member_ext = Path(member_path).suffix.lower()
                        is_audio_dat = member_ext == '.dat' and 'audio' in member_path.casefold()
                        if member_ext not in MEMBER_EXTENSIONS and not is_audio_dat:
                            continue
                        relative_member = rel + '::' + member_path
                        member_asset = _make_asset(scan_id, project_id, root, path, relative_member,
                            member_ext, {'awc': 'audio_bank', 'rel': 'audio_metadata',
                                'gxt2': 'subtitle_table', 'dat': 'audio_metadata'}.get(member_ext.lstrip('.'), 'audio_asset'),
                            member.get('original_size') or member.get('stored_size') or 0,
                            parent_asset_id=asset['asset_id'], member_path=member_path,
                            header_magic=None, encryption=asset['encryption'],
                            compressed=member.get('compressed'), encrypted=member.get('encrypted'),
                            container_type='rpf_member', metadata={'rpf_entry_type': member['kind'],
                                'rpf_offset': member.get('offset'), 'stored_size': member.get('stored_size'),
                                'original_size': member.get('original_size'),
                                'encryption_type': member.get('encryption_type')})
                        if member['kind'] != 'binary':
                            member_asset['parse_status'] = 'resource_entry'
                            member_asset['parse_message'] = 'Entrada de recurso listada; payload não foi lido.'
                        elif member.get('encrypted'):
                            member_asset['parse_status'] = 'encrypted_member'
                            member_asset['parse_message'] = 'Payload do membro marcado como criptografado.'
                        elif member.get('compressed'):
                            member_asset['parse_status'] = 'compressed_member'
                            member_asset['parse_message'] = 'Payload comprimido; nenhum arquivo foi extraído.'
                        else:
                            try:
                                data = read_open_rpf_member_path(path, member_path)
                                member_asset['size_bytes'] = len(data)
                                member_asset['sha256'] = hashlib.sha256(data).hexdigest()
                                member_asset['parse_status'] = 'indexed'
                                if member_ext == '.awc':
                                    try:
                                        magic, parsed, stream_rows = _stream_rows(member_asset, data)
                                        member_asset['header_magic'] = magic
                                        member_asset['parse_status'] = 'parsed'
                                        member_asset['metadata_json'].update({'stream_count': parsed['stream_count'],
                                            'awc_flags': parsed['flags'], 'encrypted_or_multichannel_flags':
                                                parsed['encrypted_or_multichannel_flags']})
                                        streams.extend(stream_rows)
                                        banks_seen += 1
                                    except ValueError as error:
                                        member_asset['parse_status'] = 'awc_unparsed'
                                        member_asset['parse_message'] = str(error)
                                        parse_errors.append(relative_member + ': ' + str(error))
                            except (OSError, ValueError) as error:
                                member_asset['parse_status'] = 'member_read_error'
                                member_asset['parse_message'] = str(error)[:400]
                                parse_errors.append(relative_member + ': ' + str(error)[:200])
                        assets.append(member_asset)
                except (OSError, ValueError) as error:
                    asset['parse_status'] = 'toc_read_error'
                    asset['parse_message'] = str(error)[:400]
                    parse_errors.append(rel + ': ' + str(error)[:200])
        else:
            asset_type = {'awc': 'audio_bank', 'rel': 'audio_metadata', 'gxt2': 'subtitle_table',
                          'dat': 'audio_metadata'}.get(ext.lstrip('.'), 'audio_asset')
            asset = _make_asset(scan_id, project_id, root, path, rel, ext, asset_type,
                stat.st_size, sha256=digest, parse_status='indexed',
                metadata={'physical_mtime_ns': stat.st_mtime_ns})
            if ext == '.awc':
                try:
                    data = path.read_bytes()
                    magic, parsed, stream_rows = _stream_rows(asset, data)
                    asset['header_magic'] = magic
                    asset['parse_status'] = 'parsed'
                    asset['metadata_json'] = {'stream_count': parsed['stream_count'],
                        'awc_flags': parsed['flags'],
                        'encrypted_or_multichannel_flags': parsed['encrypted_or_multichannel_flags']}
                    streams.extend(stream_rows)
                    banks_seen += 1
                except (OSError, ValueError) as error:
                    asset['parse_status'] = 'parse_error'
                    asset['parse_message'] = str(error)[:400]
                    parse_errors.append(rel + ': ' + str(error)[:200])
            assets.append(asset)
        if index % 10 == 0 or index == len(paths):
            print(f'Inventariados {index}/{len(paths)} arquivos; {len(assets)} ativos e {len(streams)} streams.', flush=True)

    for asset in assets:
        asset.pop('metadata_json', None) if asset.get('metadata_json') is None else None
    with store.Session.begin() as db:
        db.add_all(GameAudioAsset(**asset) for asset in assets)
        if streams:
            db.add_all(GameAudioStream(**item) for item in streams)

    link_count = _add_dialogue_links(store, project_id, assets, streams, scan_id)
    counts_by_status: dict[str, int] = {}
    for asset in assets:
        counts_by_status[asset['parse_status']] = counts_by_status.get(asset['parse_status'], 0) + 1
    summary = {'physical_files': len(paths), 'archives': len(archive_paths), 'assets_including_members': len(assets),
        'audio_banks_parsed': banks_seen, 'streams': len(streams), 'dialogue_links_added': link_count,
        'hashes_computed': hashes_computed, 'hashes_reused_without_file_read': hashes_reused,
        'encrypted_archive_tocs': encrypted_archives, 'parse_errors': len(parse_errors),
        'assets_by_parse_status': counts_by_status,
        'limitations': ['RPF NG/AES criptografados foram inventariados por arquivo, mas seus membros não foram enumerados.',
            'Nenhum WAV ou áudio bruto foi extraído para o disco.']}
    finished = utc_now()
    state = 'partial' if encrypted_archives or parse_errors else 'completed'
    with store.Session.begin() as db:
        run = db.get(GameAudioScanRun, scan_id)
        run.status = state
        run.completed_at = finished
        run.archive_count = len(archive_paths)
        run.asset_count = len(assets)
        run.bank_count = banks_seen
        run.stream_count = len(streams)
        run.error_count = len(parse_errors)
        run.summary_json = summary
    store.engine.dispose()
    result = {'scan_id': scan_id, 'status': state, 'backup': str(backup) if backup else None, **summary}
    print(json.dumps(result, ensure_ascii=False, indent=2), flush=True)
    return result


def report(database: Path = DATABASE, query: str | None = None, scan_id: str | None = None) -> dict:
    store = DubSyncStore(database.resolve(strict=True))
    with store.Session() as db:
        if scan_id:
            run = db.get(GameAudioScanRun, scan_id)
        else:
            run = db.scalar(select(GameAudioScanRun).order_by(GameAudioScanRun.started_at.desc()).limit(1))
        if not run:
            return {'scan': None, 'message': 'Ainda não há varredura de áudio no banco.'}
        base = {'scan_id': run.scan_id, 'status': run.status, 'started_at': run.started_at.isoformat(),
                'completed_at': run.completed_at.isoformat() if run.completed_at else None,
                'archive_count': run.archive_count, 'asset_count': run.asset_count,
                'bank_count': run.bank_count, 'stream_count': run.stream_count,
                'error_count': run.error_count, 'summary': run.summary_json}
        if query:
            pattern = f'%{query.casefold()}%'
            rows = db.execute(select(GameAudioAsset, GameAudioStream)
                .outerjoin(GameAudioStream, GameAudioStream.asset_id == GameAudioAsset.asset_id)
                .where(GameAudioAsset.scan_id == run.scan_id)
                .where((func.lower(GameAudioAsset.relative_path).like(pattern)) |
                       (func.lower(GameAudioAsset.sha256).like(pattern)) |
                       (func.lower(GameAudioStream.stream_id).like(pattern)))
                .limit(100)).all()
            base['results'] = [{'path': asset.relative_path, 'type': asset.asset_type,
                'parse_status': asset.parse_status, 'sha256': asset.sha256,
                'stream_id': stream.stream_id if stream else None,
                'duration_ms': stream.duration_ms if stream else None,
                'sample_rate': stream.sample_rate if stream else None,
                'codec': stream.codec if stream else None} for asset, stream in rows]
            dialogue_rows = db.execute(select(DialogueLine, DialogueOccurrence,
                    GameAudioDialogueLink, GameAudioAsset, GameAudioStream)
                .join(DialogueOccurrence, DialogueOccurrence.line_id == DialogueLine.line_id)
                .outerjoin(GameAudioDialogueLink,
                    GameAudioDialogueLink.occurrence_id == DialogueOccurrence.occurrence_id)
                .outerjoin(GameAudioAsset,
                    GameAudioAsset.asset_id == GameAudioDialogueLink.audio_asset_id)
                .outerjoin(GameAudioStream,
                    GameAudioStream.stream_record_id == GameAudioDialogueLink.stream_record_id)
                .where(DialogueLine.project_id == run.project_id)
                .where((func.lower(DialogueLine.source_text).like(pattern)) |
                       (func.lower(DialogueLine.dub_text).like(pattern)) |
                       (func.lower(DialogueOccurrence.condition_json).like(pattern)) |
                       (func.lower(DialogueOccurrence.occurrence_id).like(pattern)))
                .order_by(DialogueLine.source_text, DialogueOccurrence.local_sequence)
                .limit(100)).all()
            base['dialogue_results'] = [{
                'occurrence_id': occurrence.occurrence_id,
                'line_id': line.line_id,
                'source_text': line.source_text,
                'dub_text': line.dub_text,
                'character_id': line.character_id,
                'source_language': line.source_language,
                'dub_language': line.dub_language,
                'editorial_status': line.editorial_status,
                'occurrence_status': occurrence.status,
                'audio_path': asset.relative_path if asset else None,
                'stream_id': stream.stream_id if stream else None,
                'audio_link_status': link.status if link else None,
                'audio_match_method': link.match_method if link else None,
                'audio_confidence': link.confidence if link else None,
            } for line, occurrence, link, asset, stream in dialogue_rows]
            rel_rows = db.execute(select(GameAudioRelRecord, GameAudioAsset)
                .join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioRelRecord.asset_id)
                .where(GameAudioAsset.scan_id == run.scan_id)
                .where((func.lower(GameAudioRelRecord.entry_hash).like(pattern)) |
                       (func.lower(GameAudioRelRecord.file_hash).like(pattern)) |
                       (func.lower(GameAudioRelRecord.container_hash).like(pattern)) |
                       (func.lower(GameAudioRelRecord.record_kind).like(pattern)))
                .limit(100)).all()
            base['rel_results'] = [{
                'path': asset.relative_path,
                'entry_hash': record.entry_hash,
                'rel_type': record.rel_type,
                'type_id': record.type_id,
                'record_kind': record.record_kind,
                'container_hash': record.container_hash,
                'file_hash': record.file_hash,
                'wave_slot_index': record.wave_slot_index,
                'duration_ms': record.duration_ms,
                'child_hashes': record.child_hashes_json,
                'hash_references': record.hash_reference_json,
                'pack_references': record.pack_reference_json,
            } for record, asset in rel_rows]
    store.engine.dispose()
    return base


def main() -> None:
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest='command', required=True)
    scan_parser = sub.add_parser('scan', help='Varre o diretório e grava arquivos, bancos e streams no SQLite.')
    scan_parser.add_argument('--root', type=Path, default=DEFAULT_ROOT)
    scan_parser.add_argument('--database', type=Path, default=DATABASE)
    report_parser = sub.add_parser('summary', help='Mostra o resumo da varredura mais recente.')
    report_parser.add_argument('--database', type=Path, default=DATABASE)
    report_parser.add_argument('--scan-id')
    search_parser = sub.add_parser('search', help='Busca caminho, hash, ID de stream ou texto do catálogo.')
    search_parser.add_argument('query')
    search_parser.add_argument('--database', type=Path, default=DATABASE)
    args = parser.parse_args()
    if args.command == 'scan':
        scan(args.root, args.database)
    elif args.command == 'summary':
        print(json.dumps(report(args.database, scan_id=args.scan_id), ensure_ascii=False, indent=2))
    else:
        print(json.dumps(report(args.database, query=args.query), ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
