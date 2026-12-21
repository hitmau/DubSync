"""Offline, conservative GTA V Enhanced speech-bank prototype.

Only unencrypted single-channel AWC banks with existing IMA ADPCM streams are
accepted. The functions create new data; they never install it in the game.
IMA block layout was inspected in CodeWalker.Core/GameFiles/FileTypes/AwcFile.cs.
"""
from __future__ import annotations

import hashlib
import shutil
import struct
import wave
from pathlib import Path

STEP = (7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767)
INDEX = (-1,-1,-1,-1,2,4,6,8)


def _adpcm(pcm: bytes, sample_count: int, initial_predictor: int = 0, initial_step_index: int = 0) -> bytes:
    if len(pcm) != sample_count * 2:
        raise ValueError('PCM length does not match sample count')
    values = struct.unpack('<' + str(sample_count) + 'h', pcm)
    out = bytearray()
    if not -32768 <= initial_predictor <= 32767 or not 0 <= initial_step_index <= 88:
        raise ValueError('Invalid initial ADPCM state')
    predictor, step_index = initial_predictor, initial_step_index
    for start in range(0, sample_count, 4088):
        out += struct.pack('<Hh', step_index, predictor)
        block = values[start:start + 4088]
        if len(block) < 4088:
            block += (0,) * (4088-len(block))
        def nibble(sample: int) -> int:
            nonlocal predictor, step_index
            delta = sample - predictor
            result = 8 if delta < 0 else 0
            delta = abs(delta)
            step = STEP[step_index]
            diff = step >> 3
            if delta > step:
                result |= 4; delta -= step; diff += step
            step >>= 1
            if delta > step:
                result |= 2; delta -= step; diff += step
            step >>= 1
            if delta > step:
                result |= 1; diff += step
            predictor = max(-32768, min(32767, predictor + (-diff if result & 8 else diff)))
            step_index = max(0, min(88, step_index + INDEX[result & 7]))
            return result
        for i in range(0, 4088, 2):
            out.append(nibble(block[i]) | (nibble(block[i+1]) << 4))
    return bytes(out)


def replace_sfx_stream(awc: bytes, stream_id: int, wav_path: Path) -> bytes:
    if len(awc) < 16 or awc[:4] != b'ADAT':
        raise ValueError('Expected a little-endian AWC bank')
    flags, count = struct.unpack_from('<II', awc, 4)
    if flags & 0x000c0000:
        raise ValueError('Encrypted or multichannel AWC is not supported')
    if not 0 < count <= 100000:
        raise ValueError('Invalid stream count')
    offset = 16 + (count * 2 if flags & 0x00010000 else 0)
    if offset + count * 4 > len(awc):
        raise ValueError('Truncated stream index')
    infos = struct.unpack_from('<' + str(count) + 'I', awc, offset)
    matches = [i for i, x in enumerate(infos) if x & 0x1fffffff == stream_id]
    if len(matches) != 1:
        raise ValueError('Stream ID absent or ambiguous')
    index = matches[0]
    tag_offset = offset + count * 4 + 8 * sum(x >> 29 for x in infos[:index])
    tags = {}
    for i in range(infos[index] >> 29):
        pos = tag_offset + i * 8
        raw = struct.unpack_from('<Q', awc, pos)[0]
        kind, size, start = raw >> 56, (raw >> 28) & 0xfffffff, raw & 0xfffffff
        if start + size > len(awc) or kind in tags:
            raise ValueError('Invalid or duplicate AWC chunk')
        tags[kind] = (pos, start, size)
    if 0x55 not in tags or 0xfa not in tags:
        raise ValueError('Missing audio data or format')
    _, fmt, fmt_size = tags[0xfa]
    if fmt_size < 20 or awc[fmt+19] != 4:
        raise ValueError('Only original ADPCM format is supported')
    sample_count = struct.unpack_from('<I', awc, fmt)[0]
    sample_rate = struct.unpack_from('<H', awc, fmt+8)[0]
    with wave.open(str(wav_path), 'rb') as w:
        if (w.getnchannels(), w.getsampwidth(), w.getframerate()) != (1, 2, sample_rate):
            raise ValueError(f'Expected mono PCM16 WAV at {sample_rate} Hz')
        count_in = w.getnframes()
        if not 0 < count_in <= sample_count:
            raise ValueError('Dub audio is empty or exceeds the original duration')
        pcm = w.readframes(count_in) + bytes((sample_count-count_in)*2)
    encoded = _adpcm(pcm, sample_count)
    output = bytearray(awc)
    output.extend(bytes((-len(output)) % 16))
    new_start = len(output)
    if new_start > 0xfffffff or len(encoded) > 0xfffffff:
        raise ValueError('AWC chunk exceeds format limits')
    output.extend(encoded)
    tag_pos = tags[0x55][0]
    struct.pack_into('<Q', output, tag_pos, (0x55 << 56) | (len(encoded) << 28) | new_start)
    return bytes(output)


def read_open_rpf_member(source: Path, member: str) -> bytes:
    with source.open('rb') as f:
        magic, count, names_size, enc = struct.unpack('<4sIII', f.read(16))
        if magic != b'7FPR' or enc != 0x4e45504f or count > 1000000:
            raise ValueError('Only open RPF7 archives are supported')
        entries, names = f.read(count*16), f.read(names_size)
        found = []
        for i in range(count):
            entry = entries[i*16:i*16+16]
            ident = struct.unpack_from('<I', entry, 4)[0]
            if ident == 0x7fffff00 or ident & 0x80000000:
                continue
            bits, size, encrypted = struct.unpack('<QII', entry)
            off = bits & 0xffff
            end = names.find(b'\0', off)
            if end >= 0 and names[off:end].decode('utf-8', 'replace').casefold() == member.casefold():
                compressed = (bits >> 16) & 0xffffff
                if compressed or encrypted:
                    raise ValueError('Compressed or encrypted RPF member is not supported')
                found.append((((bits >> 40) & 0xffffff) * 512, size))
        if len(found) != 1:
            raise ValueError('RPF member is missing or ambiguous')
        start, size = found[0]
        if start + size > source.stat().st_size:
            raise ValueError('RPF member extends beyond archive')
        f.seek(start)
        return f.read(size)


def list_open_rpf_members(source: Path) -> list[dict]:
    """List file members in an unencrypted RPF7 TOC without extracting payloads."""
    with source.open('rb') as f:
        magic, count, names_size, encryption = struct.unpack('<4sIII', f.read(16))
        if magic != b'7FPR' or count > 1_000_000:
            raise ValueError('Expected a valid RPF7 archive')
        if encryption not in (0, 0x4E45504F):
            raise ValueError(f'RPF directory table is encrypted ({encryption:#x})')
        if 16 + count * 16 + names_size > source.stat().st_size:
            raise ValueError('Truncated RPF directory table')
        raw_entries = f.read(count * 16)
        names = f.read(names_size)

    entries = []
    for index in range(count):
        offset = index * 16
        first, second, third, fourth = struct.unpack_from('<IIII', raw_entries, offset)
        if second == 0x7FFFFF00:
            name_offset = first
            end = names.find(b'\0', name_offset)
            if end < 0:
                raise ValueError('Invalid RPF directory name')
            entries.append({'kind': 'directory', 'name': names[name_offset:end].decode('utf-8', 'replace'),
                            'entries_index': third, 'entries_count': fourth})
        else:
            name_offset = first & 0xFFFF
            end = names.find(b'\0', name_offset)
            if end < 0:
                name = ''
            else:
                name = names[name_offset:end].decode('utf-8', 'replace')
            if second & 0x80000000:
                entries.append({'kind': 'resource', 'name': name, 'encrypted': None, 'compressed': None,
                                'offset': None, 'stored_size': third, 'original_size': third})
            else:
                bits = (second << 32) | first
                compressed_size = (bits >> 16) & 0xFFFFFF
                entries.append({'kind': 'binary', 'name': name,
                                'offset': ((bits >> 40) & 0xFFFFFF) * 512,
                                'stored_size': compressed_size or third, 'original_size': third,
                                'compressed': bool(compressed_size), 'encrypted': fourth != 0,
                                'encryption_type': fourth})

    if not entries or entries[0]['kind'] != 'directory':
        raise ValueError('RPF root directory is missing')
    members = []
    pending = [(0, '')]
    visited = set()
    while pending:
        directory_index, prefix = pending.pop()
        if directory_index in visited:
            raise ValueError('RPF directory cycle detected')
        visited.add(directory_index)
        directory = entries[directory_index]
        start = directory['entries_index']
        stop = start + directory['entries_count']
        if stop > len(entries):
            raise ValueError('RPF directory range is invalid')
        for child_index in range(start, stop):
            child = entries[child_index]
            path = '/'.join(part for part in (prefix, child['name']) if part)
            if child['kind'] == 'directory':
                child['path'] = path
                pending.append((child_index, path))
            else:
                members.append({**child, 'path': path})
    return members


def read_open_rpf_member_path(source: Path, member_path: str) -> bytes:
    """Read one uncompressed, unencrypted binary member by its full RPF path."""
    matches = [item for item in list_open_rpf_members(source)
               if item['path'].casefold() == member_path.replace('\\', '/').casefold()]
    if len(matches) != 1:
        raise ValueError('RPF member path is missing or ambiguous')
    item = matches[0]
    if item['kind'] != 'binary' or item['encrypted'] or item['compressed']:
        raise ValueError('RPF member is not a plain binary file')
    with source.open('rb') as f:
        f.seek(item['offset'])
        data = f.read(item['stored_size'])
    if len(data) != item['stored_size']:
        raise ValueError('Truncated RPF member payload')
    return data


def inspect_awc(awc: bytes) -> dict:
    """Read stream IDs and basic format metadata from a structurally valid AWC bank."""
    if len(awc) < 16:
        raise ValueError('AWC bank is too short')
    if awc[:4] == b'ADAT':
        endian = '<'
    elif awc[:4] == b'TADA':
        endian = '>'
    else:
        raise ValueError('Unrecognized AWC header; it may be encrypted')
    flags, count = struct.unpack_from(endian + 'II', awc, 4)
    if not 0 < count <= 100_000:
        raise ValueError('Invalid AWC stream count')
    has_indices = bool(flags & 0x00010000)
    info_offset = 16 + (count * 2 if has_indices else 0)
    if info_offset + count * 4 > len(awc):
        raise ValueError('Truncated AWC stream index')
    infos = struct.unpack_from(endian + str(count) + 'I', awc, info_offset)
    next_offset = info_offset + count * 4 + 8 * sum(value >> 29 for value in infos)
    if next_offset > len(awc):
        raise ValueError('Truncated AWC chunk index')

    streams = []
    tag_cursor = info_offset + count * 4
    for stream_index, info in enumerate(infos):
        tag_count = info >> 29
        tags = []
        format_tag = None
        data_tag = None
        for _ in range(tag_count):
            raw = struct.unpack_from(endian + 'Q', awc, tag_cursor)[0]
            tag_cursor += 8
            kind, size, start = raw >> 56, (raw >> 28) & 0x0FFFFFFF, raw & 0x0FFFFFFF
            if start + size > len(awc):
                raise ValueError('AWC chunk extends beyond the bank')
            tags.append({'type': kind, 'size': size, 'offset': start})
            if kind == 0xFA:
                format_tag = (start, size)
            elif kind == 0x55:
                data_tag = (start, size)

        sample_count = sample_rate = duration_ms = None
        codec = None
        if format_tag:
            start, size = format_tag
            if size >= 20:
                sample_count = struct.unpack_from(endian + 'I', awc, start)[0]
                sample_rate = struct.unpack_from(endian + 'H', awc, start + 8)[0]
                codec_code = awc[start + 19]
                codec = {4: 'IMA_ADPCM'}.get(codec_code, f'unknown_{codec_code}')
                if sample_rate:
                    duration_ms = round(sample_count * 1000 / sample_rate)
        streams.append({
            'stream_index': stream_index,
            'stream_id': f'{info & 0x1FFFFFFF:08X}',
            'sample_count': sample_count,
            'sample_rate': sample_rate,
            'channels': 1 if not flags & 0x00040000 else None,
            'duration_ms': duration_ms,
            'codec': codec,
            'data_bytes': data_tag[1] if data_tag else None,
            'tags': tags,
        })
    return {'header_magic': awc[:4].decode('ascii'), 'flags': flags, 'stream_count': count,
            'encrypted_or_multichannel_flags': bool(flags & 0x000C0000), 'streams': streams}


def write_open_rpf_copy(source: Path, destination: Path, member: str, payload: bytes, expected_sha256: str) -> dict:
    source, destination = source.resolve(strict=True), destination.resolve(strict=False)
    if source == destination or destination.exists():
        raise ValueError('Destination must be a new file, distinct from the source')
    with source.open('rb') as f:
        source_hash = hashlib.file_digest(f, 'sha256').hexdigest()
    if source_hash != expected_sha256:
        raise ValueError('Source RPF changed since inspection')
    with source.open('rb') as f:
        magic, count, names_size, enc = struct.unpack('<4sIII', f.read(16))
        if magic != b'7FPR' or enc != 0x4e45504f or count > 1000000:
            raise ValueError('Only open RPF7 archives are supported')
        entries = f.read(count * 16); names = f.read(names_size)
    matches = []
    for i in range(count):
        entry = entries[i*16:i*16+16]
        ident = struct.unpack_from('<I', entry, 4)[0]
        if ident == 0x7fffff00 or ident & 0x80000000:
            continue
        bits = struct.unpack_from('<Q', entry)[0]
        name_offset = bits & 0xffff
        end = names.find(b'\0', name_offset)
        if end >= 0 and names[name_offset:end].decode('utf-8', 'replace').casefold() == member.casefold():
            matches.append((i, bits))
    if len(matches) != 1:
        raise ValueError('RPF member is missing or ambiguous')
    i, bits = matches[0]
    destination.parent.mkdir(parents=True, exist_ok=True)
    try:
        shutil.copyfile(source, destination)
        with destination.open('rb') as f:
            copied_hash = hashlib.file_digest(f, 'sha256').hexdigest()
        if copied_hash != expected_sha256:
            raise ValueError('Source changed while copying')
        with destination.open('r+b') as f:
            f.seek(0, 2)
            padding = (-f.tell()) % 512
            f.write(bytes(padding)); block = f.tell() // 512
            if block > 0xffffff or len(payload) > 0xffffffff:
                raise ValueError('RPF member exceeds format limits')
            f.write(payload)
            f.seek(16 + i * 16)
            f.write(struct.pack('<QII', (bits & 0xffff) | (block << 40), len(payload), 0))
        with destination.open('rb') as f:
            return {'path': str(destination), 'size': destination.stat().st_size,
                    'sha256': hashlib.file_digest(f, 'sha256').hexdigest()}
    except Exception:
        destination.unlink(missing_ok=True)
        raise
