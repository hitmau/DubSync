"""Import recursive CodeWalker AWC metadata CSV files into the DubSync database."""
from __future__ import annotations

import argparse
import csv
import json
import sys
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import func, insert, select

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (GameAudioAsset, GameAudioDialogueLink,
    GameAudioScanRun, GameAudioStream)
from Dupsync.database.store import DubSyncStore
from Dupsync.scripts.inventory_gtav_audio import (DATABASE, _add_dialogue_links, _make_asset,
    stable_id, utc_now)


def read_csv(path: Path) -> list[dict[str, str]]:
    with path.open('r', encoding='utf-8-sig', newline='') as stream:
        return list(csv.DictReader(stream))


def integer(value: str | None) -> int | None:
    value = str(value or '').strip()
    return int(value) if value else None


def bool_value(value: str | None) -> bool:
    return str(value or '').strip().casefold() in {'true', '1', 'yes'}


def normalize(value: str) -> str:
    return value.replace('\\', '/').strip('/').casefold()


def import_inventory(staging: Path, database: Path = DATABASE,
                     scan_id: str | None = None) -> dict:
    staging = staging.resolve(strict=True)
    database = database.resolve(strict=True)
    archives = read_csv(staging / 'archives.csv')
    banks = read_csv(staging / 'audio-banks.csv')
    streams_csv = read_csv(staging / 'audio-streams.csv')
    metadata_csv = staging / 'audio-metadata.csv'
    audio_metadata_rows = read_csv(metadata_csv) if metadata_csv.exists() else []
    errors_path = staging / 'errors.txt'
    probe_errors = errors_path.read_text(encoding='utf-8-sig').splitlines() if errors_path.exists() else []

    store = DubSyncStore(database)
    with store.Session() as db:
        if scan_id:
            run = db.get(GameAudioScanRun, scan_id)
        else:
            run = db.scalar(select(GameAudioScanRun).order_by(GameAudioScanRun.started_at.desc()).limit(1))
        if not run:
            raise ValueError('Não há execução de inventário para associar o resultado.')
        scan_id = run.scan_id
        project_id = run.project_id
        root = Path(run.root_path).resolve(strict=True)
        existing_assets = list(db.scalars(select(GameAudioAsset).where(GameAudioAsset.scan_id == scan_id)))
        root_assets = [asset for asset in existing_assets
            if asset.container_type == 'filesystem' and asset.asset_type == 'archive']
        assets_by_relative = {normalize(asset.relative_path): asset for asset in existing_assets}
        assets_by_id = {asset.asset_id: asset for asset in existing_assets}

    root_by_path = {normalize(asset.relative_path): asset for asset in root_assets}
    root_paths = sorted(root_by_path, key=len, reverse=True)
    expected_base_roots = {path for path in root_by_path if not path.startswith('mods/')}
    logical_archive_ids: dict[str, str] = {path: asset.asset_id for path, asset in root_by_path.items()}
    assets_to_update: dict[str, GameAudioAsset] = {}
    for asset in root_assets:
        physical = Path(asset.physical_path)
        if physical.is_file():
            metadata = dict(asset.metadata_json or {})
            metadata['physical_mtime_ns'] = physical.stat().st_mtime_ns
            asset.metadata_json = metadata
            assets_to_update[asset.asset_id] = asset
    for asset in existing_assets:
        if asset.extension.casefold() == '.awc' and asset.parse_status == 'parsed' and asset.asset_type != 'audio_bank':
            asset.asset_type = 'audio_bank'
            assets_to_update[asset.asset_id] = asset
    archive_rows = []
    seen_root_archives: set[str] = set()
    for row in sorted(archives, key=lambda item: len(normalize(item.get('Path', '')))):
        logical_path = normalize(row.get('Path', ''))
        if not logical_path:
            continue
        root_key = next((candidate for candidate in root_paths
                         if logical_path == candidate or logical_path.startswith(candidate + '/')), None)
        if not root_key:
            probe_errors.append('Arquivo RPF não pertence a uma raiz física indexada: ' + logical_path)
            continue
        if logical_path == root_key:
            asset = root_by_path[root_key]
            asset.parse_status = 'enumerated'
            asset.parse_message = None
            asset.metadata_json = {**(asset.metadata_json or {}),
                'recursive_entry_count': integer(row.get('Entries')),
                'recursive_encryption': row.get('Encryption'),
                'toc_decrypted_for_inventory': True,
                'physical_mtime_ns': Path(asset.physical_path).stat().st_mtime_ns}
            assets_to_update[asset.asset_id] = asset
            seen_root_archives.add(root_key)
            logical_archive_ids[logical_path] = asset.asset_id
            continue

        root_asset = root_by_path[root_key]
        member_path = logical_path[len(root_key) + 1:]
        relative_path = root_asset.relative_path + '::' + member_path
        existing = assets_by_relative.get(normalize(relative_path))
        parent_logical = next((candidate for candidate in sorted(logical_archive_ids, key=len, reverse=True)
            if logical_path.startswith(candidate + '/')), root_key)
        parent_id = logical_archive_ids[parent_logical]
        metadata = {'rpf_entry_count': integer(row.get('Entries')),
            'encryption': row.get('Encryption'), 'toc_decrypted_for_inventory': True,
            'archive_chain': logical_path}
        if existing:
            existing.parent_asset_id = parent_id
            existing.member_path = member_path
            existing.encryption = row.get('Encryption')
            existing.encrypted = row.get('Encryption', '').casefold() not in {'none', 'open'}
            existing.parse_status = 'enumerated'
            existing.parse_message = None
            existing.metadata_json = {**(existing.metadata_json or {}), **metadata}
            existing.size_bytes = integer(row.get('Bytes')) or existing.size_bytes
            assets_to_update[existing.asset_id] = existing
            nested_asset = existing
        else:
            nested_asset = _make_asset(scan_id, project_id, root, Path(root_asset.physical_path),
                relative_path, '.rpf', 'archive', integer(row.get('Bytes')) or 0, parent_asset_id=parent_id,
                member_path=member_path, encryption=row.get('Encryption'),
                encrypted=row.get('Encryption', '').casefold() not in {'none', 'open'},
                parse_status='enumerated', metadata=metadata, container_type='rpf_member')
            archive_rows.append(nested_asset)
        nested_asset_id = nested_asset['asset_id'] if isinstance(nested_asset, dict) else nested_asset.asset_id
        logical_archive_ids[logical_path] = nested_asset_id
        assets_by_relative[normalize(relative_path)] = nested_asset
        assets_by_id[nested_asset_id] = nested_asset

    stream_rows_by_bank: dict[str, list[dict[str, str]]] = {}
    for row in streams_csv:
        stream_rows_by_bank.setdefault(normalize(row.get('BankPath', '')), []).append(row)

    bank_assets = []
    error_assets = []
    metadata_assets = []
    stream_rows = []
    for bank in banks:
        logical_path = normalize(bank.get('Path', ''))
        root_key = next((candidate for candidate in root_paths
                         if logical_path.startswith(candidate + '/')), None)
        if not root_key:
            probe_errors.append('Banco AWC fora das raízes indexadas: ' + logical_path)
            continue
        root_asset = root_by_path[root_key]
        member_path = logical_path[len(root_key) + 1:]
        relative_path = root_asset.relative_path + '::' + member_path
        containing = logical_path.rsplit('.rpf/', 1)
        containing_logical = containing[0] + '.rpf' if len(containing) == 2 else root_key
        immediate_member = containing[1] if len(containing) == 2 else member_path
        parent_logical = next((candidate for candidate in sorted(logical_archive_ids, key=len, reverse=True)
            if logical_path.startswith(candidate + '/')), root_key)
        parent_id = logical_archive_ids.get(parent_logical, root_asset.asset_id)
        metadata = {'stream_count': integer(bank.get('StreamCount')) or 0,
            'awc_flags': integer(bank.get('Flags')), 'whole_file_encrypted': bool_value(bank.get('WholeFileEncrypted')),
            'containing_archive': containing_logical.rsplit('/', 1)[-1],
            'archive_chain': containing_logical}
        existing = assets_by_relative.get(normalize(relative_path))
        if existing:
            existing.parent_asset_id = parent_id
            existing.member_path = immediate_member
            existing.sha256 = bank.get('Sha256') or None
            existing.header_magic = bank.get('Magic') or None
            existing.size_bytes = integer(bank.get('Bytes')) or 0
            existing.parse_status = 'parsed'
            existing.encrypted = bool_value(bank.get('WholeFileEncrypted'))
            existing.metadata_json = {**(existing.metadata_json or {}), **metadata}
            assets_to_update[existing.asset_id] = existing
            asset = existing
        else:
            asset = _make_asset(scan_id, project_id, root, Path(root_asset.physical_path),
                relative_path, '.awc', 'audio_bank', integer(bank.get('Bytes')) or 0,
                parent_asset_id=parent_id, member_path=immediate_member,
                sha256=bank.get('Sha256') or None, header_magic=bank.get('Magic') or None,
                encryption='ng' if bool_value(bank.get('WholeFileEncrypted')) else 'rpf_member',
                encrypted=bool_value(bank.get('WholeFileEncrypted')), parse_status='parsed',
                metadata=metadata, container_type='rpf_member')
            bank_assets.append(asset)
        assets_by_relative[normalize(relative_path)] = asset
        assets_by_id[asset['asset_id'] if isinstance(asset, dict) else asset.asset_id] = asset
        asset_id = asset['asset_id'] if isinstance(asset, dict) else asset.asset_id

        bank_streams = stream_rows_by_bank.get(logical_path, [])
        if len(bank_streams) != (integer(bank.get('StreamCount')) or 0):
            probe_errors.append(f"Contagem de streams divergente em {logical_path}: "
                f"esperado {bank.get('StreamCount')}, recebido {len(bank_streams)}")
        for item in bank_streams:
            stream_id = str(item.get('StreamId') or '').upper()
            stream_index = integer(item.get('StreamIndex'))
            if stream_index is None or not stream_id:
                probe_errors.append('Stream sem índice/ID: ' + logical_path)
                continue
            stream_rows.append({
                'stream_record_id': stable_id('GAS', f"{asset_id}|{stream_index}|{stream_id}"),
                'asset_id': asset_id,
                'stream_index': stream_index,
                'stream_id': stream_id,
                'sample_count': integer(item.get('SampleCount')),
                'sample_rate': integer(item.get('SampleRate')),
                'channels': integer(item.get('Channels')),
                'duration_ms': integer(item.get('DurationMs')),
                'codec': item.get('Codec') or None,
                'data_bytes': integer(item.get('DataBytes')),
                'tags_json': [tag for tag in str(item.get('Tags') or '').split(',') if tag],
                'metadata_json': {'source': 'CodeWalker recursive RPF/AWC reader',
                    'bank_path': bank.get('Path'), 'awc_flags': integer(bank.get('Flags'))},
            })

    for metadata_row in audio_metadata_rows:
        logical_path = normalize(metadata_row.get('Path', ''))
        root_key = next((candidate for candidate in root_paths
                         if logical_path.startswith(candidate + '/')), None)
        if not root_key:
            probe_errors.append('REL de áudio fora das raízes indexadas: ' + logical_path)
            continue
        root_asset = root_by_path[root_key]
        member_path = logical_path[len(root_key) + 1:]
        relative_path = root_asset.relative_path + '::' + member_path
        containing = logical_path.rsplit('.rpf/', 1)
        containing_logical = containing[0] + '.rpf' if len(containing) == 2 else root_key
        immediate_member = containing[1] if len(containing) == 2 else member_path
        parent_id = logical_archive_ids.get(containing_logical, root_asset.asset_id)
        metadata = {'containing_archive': containing_logical.rsplit('/', 1)[-1],
            'archive_chain': containing_logical, 'stored_size': integer(metadata_row.get('StoredBytes')),
            'compressed': bool_value(metadata_row.get('Compressed')),
            'encrypted_entry': bool_value(metadata_row.get('Encrypted')),
            'contents_decoded': False}
        existing = assets_by_relative.get(normalize(relative_path))
        if existing:
            existing.parent_asset_id = parent_id
            existing.member_path = immediate_member
            existing.asset_type = 'audio_metadata'
            existing.size_bytes = integer(metadata_row.get('Bytes')) or existing.size_bytes
            existing.compressed = bool_value(metadata_row.get('Compressed'))
            existing.encrypted = bool_value(metadata_row.get('Encrypted'))
            existing.parse_status = 'indexed'
            existing.parse_message = 'REL de áudio catalogado por caminho e tamanho; conteúdo não decodificado.'
            existing.metadata_json = {**(existing.metadata_json or {}), **metadata}
            assets_to_update[existing.asset_id] = existing
            asset = existing
        else:
            asset = _make_asset(scan_id, project_id, root, Path(root_asset.physical_path),
                relative_path, '.rel', 'audio_metadata', integer(metadata_row.get('Bytes')) or 0,
                parent_asset_id=parent_id, member_path=immediate_member,
                compressed=bool_value(metadata_row.get('Compressed')),
                encrypted=bool_value(metadata_row.get('Encrypted')), parse_status='indexed',
                parse_message='REL de áudio catalogado por caminho e tamanho; conteúdo não decodificado.',
                metadata=metadata, container_type='rpf_member')
            metadata_assets.append(asset)
        asset_id = asset['asset_id'] if isinstance(asset, dict) else asset.asset_id
        assets_by_relative[normalize(relative_path)] = asset
        assets_by_id[asset_id] = asset

    for entry in probe_errors:
        if ': ' not in entry:
            continue
        error_path, message = entry.rsplit(': ', 1)
        logical_path = normalize(error_path)
        root_key = next((candidate for candidate in root_paths
                         if logical_path.startswith(candidate + '/')), None)
        if not root_key:
            continue
        root_asset = root_by_path[root_key]
        member_path = logical_path[len(root_key) + 1:]
        relative_path = root_asset.relative_path + '::' + member_path
        containing = logical_path.rsplit('.rpf/', 1)
        containing_logical = containing[0] + '.rpf' if len(containing) == 2 else root_key
        immediate_member = containing[1] if len(containing) == 2 else member_path
        parent_id = logical_archive_ids.get(containing_logical, root_asset.asset_id)
        existing = assets_by_relative.get(normalize(relative_path))
        metadata = {'containing_archive': containing_logical.rsplit('/', 1)[-1],
            'archive_chain': containing_logical, 'probe_error': message}
        if existing:
            existing.parent_asset_id = parent_id
            existing.member_path = immediate_member
            existing.asset_type = 'audio_asset'
            existing.parse_status = 'parse_error'
            existing.parse_message = message
            existing.metadata_json = {**(existing.metadata_json or {}), **metadata}
            assets_to_update[existing.asset_id] = existing
            asset = existing
        else:
            asset = _make_asset(scan_id, project_id, root, Path(root_asset.physical_path),
                relative_path, Path(error_path).suffix or '.awc', 'audio_asset', 0,
                parent_asset_id=parent_id, member_path=immediate_member,
                parse_status='parse_error', parse_message=message, metadata=metadata,
                container_type='rpf_member')
            error_assets.append(asset)
        asset_id = asset['asset_id'] if isinstance(asset, dict) else asset.asset_id
        assets_by_relative[normalize(relative_path)] = asset
        assets_by_id[asset_id] = asset

    assets_to_insert = archive_rows + bank_assets + error_assets + metadata_assets
    with store.Session.begin() as db:
        for asset in assets_to_update.values():
            db.merge(asset)
        # Parent archives are sorted before their nested children; flush each so
        # SQLite can enforce the self-referencing foreign key immediately.
        parent_depth = None
        pending = []
        for item in archive_rows:
            depth = item['member_path'].count('/')
            if parent_depth is not None and depth != parent_depth:
                db.add_all(GameAudioAsset(**row) for row in pending)
                db.flush()
                pending = []
            pending.append(item)
            parent_depth = depth
        if pending:
            db.add_all(GameAudioAsset(**row) for row in pending)
            db.flush()
        if bank_assets:
            db.add_all(GameAudioAsset(**item) for item in bank_assets)
        if error_assets:
            db.add_all(GameAudioAsset(**item) for item in error_assets)
        if metadata_assets:
            db.add_all(GameAudioAsset(**item) for item in metadata_assets)
            db.flush()
        existing_stream_ids = set(db.scalars(select(GameAudioStream.stream_record_id)
            .join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioStream.asset_id)
            .where(GameAudioAsset.scan_id == scan_id)).all())
        new_stream_rows = [item for item in stream_rows
            if item['stream_record_id'] not in existing_stream_ids]
        if new_stream_rows:
            db.execute(insert(GameAudioStream), new_stream_rows)

    all_assets_by_id = dict(assets_by_id)
    for asset in assets_to_insert:
        asset_id = asset['asset_id'] if isinstance(asset, dict) else asset.asset_id
        all_assets_by_id[asset_id] = asset
    all_assets = list(all_assets_by_id.values())
    linked_added = _add_dialogue_links(store, project_id, all_assets, stream_rows, scan_id)
    with store.Session.begin() as db:
        run = db.get(GameAudioScanRun, scan_id)
        all_asset_count = db.scalar(select(func.count()).select_from(GameAudioAsset)
            .where(GameAudioAsset.scan_id == scan_id)) or 0
        all_bank_count = db.scalar(select(func.count()).select_from(GameAudioAsset)
            .where(GameAudioAsset.scan_id == scan_id, GameAudioAsset.asset_type == 'audio_bank')) or 0
        all_stream_count = db.scalar(select(func.count()).select_from(GameAudioStream)
            .join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioStream.asset_id)
            .where(GameAudioAsset.scan_id == scan_id)) or 0
        link_count = db.scalar(select(func.count()).select_from(GameAudioDialogueLink)
            .join(GameAudioAsset, GameAudioAsset.asset_id == GameAudioDialogueLink.audio_asset_id)
            .where(GameAudioAsset.scan_id == scan_id)) or 0
        errors = [entry for entry in probe_errors if entry.strip()]
        asset_states = dict(db.execute(select(GameAudioAsset.parse_status, func.count())
            .where(GameAudioAsset.scan_id == scan_id)
            .group_by(GameAudioAsset.parse_status)).all())
        summary = dict(run.summary_json or {})
        summary.update({'assets_including_members': all_asset_count,
            'audio_banks_parsed': all_bank_count, 'streams': all_stream_count,
            'dialogue_links_added': link_count,
            'assets_by_parse_status': asset_states,
            'parse_errors': len(errors),
            'root_archives_enumerated': len(seen_root_archives),
            'nested_archives_indexed': len(archives) - len(seen_root_archives),
            'recursive_awc_banks_parsed': len(banks),
            'recursive_awc_stream_rows': len(stream_rows),
            'audio_metadata_files_indexed': len(audio_metadata_rows),
            'recursive_probe_errors': len(errors),
            'recursive_probe_error_samples': errors[:200],
            'encrypted_archive_tocs': len(expected_base_roots - seen_root_archives),
            'limitations': ['Os membros RPF foram enumerados em memória com CodeWalker e derivados locais da instalação.',
                'O inventário guarda metadados e SHA-256, não extrai nem duplica WAVs.',
                'Somente bancos AWC legíveis e suas estruturas de stream foram analisados.']})
        status = 'partial' if errors or not expected_base_roots.issubset(seen_root_archives) else 'completed'
        run.status = status
        run.completed_at = utc_now()
        run.asset_count = all_asset_count
        run.bank_count = all_bank_count
        run.stream_count = all_stream_count
        run.error_count = len(errors)
        run.summary_json = summary

    store.engine.dispose()
    result = {'scan_id': scan_id, 'status': status,
        'nested_archives_indexed': len(archives) - len(seen_root_archives),
        'recursive_banks_indexed': len(banks), 'recursive_streams_indexed': len(stream_rows),
        'audio_metadata_files_indexed': len(audio_metadata_rows),
        'unparsed_candidates_indexed': len(error_assets),
        'links_added_this_import': linked_added, 'error_count': len(probe_errors),
        'errors_sample': probe_errors[:20], 'assets_total': all_asset_count,
        'banks_total': all_bank_count, 'streams_total': all_stream_count}
    print(json.dumps(result, ensure_ascii=False, indent=2))
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('staging', type=Path, help='Pasta com archives.csv, audio-banks.csv e audio-streams.csv.')
    parser.add_argument('--database', type=Path, default=DATABASE)
    parser.add_argument('--scan-id')
    args = parser.parse_args()
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    import_inventory(args.staging, args.database, args.scan_id)


if __name__ == '__main__':
    main()
