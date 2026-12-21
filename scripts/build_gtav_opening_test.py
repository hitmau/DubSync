"""Prepare an offline opening-scene test using the existing dubbed scene as base.

This is a single known 48-kHz mono, blocked ADPCM bank; it deliberately refuses
other layouts. The result is never installed by this script.
"""
from __future__ import annotations
import hashlib
import json
import struct
import subprocess
import sys
import wave
from datetime import datetime
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.integration.adapters.gtav_awc import _adpcm, read_open_rpf_member, write_open_rpf_copy

ROOT = Path(__file__).resolve().parents[2]
PILOT = ROOT / 'Dupsync/.data/projects/gta-v-enhanced/runtime/pilot'
SOURCE = Path(r'C:\Program Files (x86)\Steam\steamapps\common\Grand Theft Auto V Enhanced\mods\x64\audio\sfx\PROLOGUE.rpf.dubsync-diagnostic')
MEMBER = 'pro_ig_1_sync_mastered_only.awc'
VGM = ROOT / 'work/gta-v-subtitles/vgmstream-r2168/vgmstream-cli.exe'
TAKE = ROOT / 'Dupsync/.data/projects/gta-v-enhanced/dubbing/audio/OCC_EF066B9E4CB65577BA04/TAKE_C7CDA31C672C.wav'
START, END = 6.50, 9.95
RATE, CHUNK = 48000, 4088

def digest(path):
    with path.open('rb') as f: return hashlib.file_digest(f, 'sha256').hexdigest()

def run(args):
    p = subprocess.run([str(a) for a in args], capture_output=True)
    if p.returncode: raise RuntimeError(p.stderr.decode('utf-8', 'replace')[-1000:])

def read_pcm(path):
    with wave.open(str(path), 'rb') as w:
        if (w.getnchannels(), w.getsampwidth(), w.getframerate()) != (1,2,RATE):
            raise ValueError('Esperado áudio mono PCM16 a 48 kHz')
        return np.frombuffer(w.readframes(w.getnframes()), dtype='<i2').copy()

def main():
    if not SOURCE.is_file() or not TAKE.is_file():
        raise FileNotFoundError('A cena preservada ou o take do DubSync não foi encontrado')
    source_hash = digest(SOURCE)
    original = read_open_rpf_member(SOURCE, MEMBER)
    data = bytearray(original)
    magic, flags, count, _ = struct.unpack_from('<4sIII', data, 0)
    if (magic,flags,count) != (b'ADAT',0xff040001,2):
        raise ValueError('Layout da cena difere do formato testado')
    info = struct.unpack_from('<II', data,16)
    if info[0] >> 29 != 3 or info[0] & 0x1fffffff or info[1] >> 29:
        raise ValueError('Índice da cena inesperado')
    tags = {}
    for pos in (24,32,40):
        v = struct.unpack_from('<Q',data,pos)[0]
        tags[v>>56] = ((v>>28)&0xfffffff, v&0xfffffff)
    fmt_size, fmt_pos = tags[0x48]
    audio_size, audio_pos = tags[0x55]
    blocks, block_size, channels = struct.unpack_from('<III',data,fmt_pos)
    if (fmt_size,blocks,block_size,channels,audio_size) != (28,2,524288,1,1048576):
        raise ValueError('Os blocos da cena não correspondem ao formato verificado')
    output = PILOT / ('opening-' + datetime.now().strftime('%Y%m%d-%H%M%S'))
    output.mkdir(parents=True,exist_ok=False)
    awc_path = output / 'original-demo.awc'
    awc_path.write_bytes(original)
    base_wav, take_wav = output/'demo.wav', output/'take-48k.wav'
    run([VGM,'-o',base_wav,awc_path])
    run(['ffmpeg','-hide_banner','-loglevel','error','-y','-i',TAKE,'-ar',str(RATE),'-ac','1','-c:a','pcm_s16le',take_wav])
    base, take = read_pcm(base_wav), read_pcm(take_wav)
    a,b = round(START*RATE),round(END*RATE)
    if len(take) > b-a or b > len(base): raise ValueError('Take não cabe na janela da fala')
    # Fade edges against the baseline to avoid clicks while preserving adjacent speech.
    edit = np.zeros(b-a,dtype=np.float64)
    edit[:len(take)] = take.astype(np.float64)
    fade = 960
    w = np.ones(b-a); w[:fade] = np.linspace(0,1,fade); w[-fade:] = np.linspace(1,0,fade)
    modified = base.copy()
    modified[a:b] = np.clip(base[a:b]*(1-w)+edit*w,-32768,32767).astype('<i2')
    replaced = 0
    for block in range(blocks):
        start = audio_pos + block*block_size
        start_block, num, _, samples, _, _ = struct.unpack_from('<6i',data,start)
        if start_block != 0 or num <= 0 or samples <= 0:
            raise ValueError('Cabeçalho de bloco inesperado')
        offsets = struct.unpack_from('<' + str(num) + 'i',data,start+24)
        chunk_start = start+2048
        if chunk_start+num*2048 > start+block_size:
            raise ValueError('Os chunks excedem o bloco')
        for i, sample in enumerate(offsets):
            if sample+CHUNK <= a or sample >= b: continue
            if sample < 0 or sample+CHUNK > len(modified):
                raise ValueError('Chunk não cabe no áudio decodificado')
            pos = chunk_start+i*2048
            index,predictor = struct.unpack_from('<Hh',data,pos)
            encoded = _adpcm(modified[sample:sample+CHUNK].tobytes(),CHUNK,predictor,index)
            if len(encoded) != 2048: raise ValueError('Tamanho ADPCM inválido')
            data[pos:pos+2048] = encoded
            replaced += 1
    if not replaced: raise ValueError('Nenhum bloco de áudio foi modificado')
    new_awc = output/'pro_ig_1_sync_mastered_only.awc'
    new_awc.write_bytes(data)
    archive = write_open_rpf_copy(SOURCE,output/'PROLOGUE.rpf',MEMBER,data,source_hash)
    if read_open_rpf_member(Path(archive['path']),MEMBER) != data: raise ValueError('RPF inconsistente')
    verified = output/'verificado.wav'
    run([VGM,'-o',verified,new_awc])
    decoded = read_pcm(verified)
    if len(decoded) != len(base): raise ValueError('Duração da cena modificada')
    changed = np.flatnonzero(decoded != base)
    if not len(changed) or changed[0] > a+CHUNK or changed[-1] < b-CHUNK:
        raise ValueError('A modificação não apareceu na área esperada')
    if changed[0] < a-CHUNK or changed[-1] > b+CHUNK:
        raise ValueError('Áudio fora da janela de teste foi alterado')
    manifest={'source_rpf':str(SOURCE),'source_sha256':source_hash,'output_sha256':archive['sha256'],
        'member':MEMBER,'take':str(TAKE),'window_seconds':[START,END], 'changed_adpcm_chunks':replaced,
        'base':'demo Player 67', 'installed':False,'playback_verified':False}
    (output/'manifest.json').write_text(json.dumps(manifest,ensure_ascii=False,indent=2),encoding='utf-8')
    print('Teste da cena preparado:',output)

if __name__ == '__main__': main()
