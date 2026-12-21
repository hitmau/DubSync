"""Build ordered GTA production blocks from verified local scene subtitles.

Catalogue files remain available. Existing occurrences, takes and user edits
are retained; their capture links are moved into the ordered scene blocks.
"""
from __future__ import annotations
import argparse
import csv
import hashlib
import json
import sqlite3
import sys
from datetime import datetime, timezone
from pathlib import Path

from sqlalchemy import select
sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from Dupsync.database.models import (AudioTake, CaptureLink, DialogueLine, DialogueOccurrence,
    DubbingCharacter, EventRecord, ProjectVideoRecord, SessionRecord)
from Dupsync.database.store import DubSyncStore
from Dupsync.scripts.import_gtav_catalog import compact, ident, GAME

PROJECT = ident('project', 'gta-v-enhanced')
STORY = 'gtav-enhanced:story'
REVISION = 3
# Sequence is corroborated by the original opening AWC and local subtitle labels.
BLOCKS = (
    ('opening', 'Prólogo · Abertura do banco', 'pro_ig_1_sync_mastered_only.awc', (
        ('PRO_SUBTITLE1','PRO_INTRO_3','BRAD_SNIDER','BRAD SNIDER','Get down there!'),
        ('PRO_SUBTITLE2','PRO_INTRO_5','MICHAEL','MICHAEL DE SANTA','Alright, everybody pays attention, no one gets hurt.'),
        ('PRO_SUBTITLE3','PRO_INTRO_6','TREVOR','TREVOR PHILIPS',"Aarrgh! Open the door, or they'll get worse than hurt!"),
        ('PRO_SUBTITLE4','PRO_INTRO_7','TREVOR','TREVOR PHILIPS','Hey, hey, ah! Come on!'),
        ('PRO_SUBTITLE5',None,'TREVOR','TREVOR PHILIPS',"Let's go, shut up! Shut the fuck up! Come on, in the back. Come on. Come on."),
    )),
    ('guard', 'Prólogo · Guarda e reféns', 'pro_mcs_1_mastered_only.awc', (
        ('PRO_TIE_1','PRO_TIE_1','MICHAEL','MICHAEL DE SANTA','Hands behind your back.'),
        ('PRO_TIE_2','PRO_TIE_2','BANK_GUARD','SEGURANÇA DO BANCO',"C'mon mister, we're giving you everything you want."),
        ('PRO_TIE_3','PRO_TIE_3','MICHAEL','MICHAEL DE SANTA',"Don't even think about it."),
    )),
    ('charges', 'Prólogo · Preparar os explosivos', 'pro.awc', (
        ('PRO_CHARGES_1','PRO_CHARGES_1','TREVOR','TREVOR PHILIPS',"Sit tight. I'll handle the plastic."),
        ('PRO_CHARGES_2','PRO_CHARGES_2','MICHAEL','MICHAEL DE SANTA',"Don't blow yourself up!"),
    )),
    ('detonation', 'Prólogo · Detonar pelo telefone', 'pro.awc', (
        ('PRO_RETURN_1','PRO_RETURN_1','TREVOR','TREVOR PHILIPS','All set. Phone it in.'),
        ('PRO_CALL_01','PRO_CALL_01','MICHAEL','MICHAEL DE SANTA',"I'm making the call."),
    )),
    ('vault', 'Prólogo · Entrar no cofre', 'pro.awc', (
        ('PRO_SAFE_2','PRO_SAFE_2','BRAD_SNIDER','BRAD SNIDER','Alright! We gonna do this, huh?'),
        ('PRO_SAFE_3','PRO_SAFE_3','TREVOR','TREVOR PHILIPS','Show me the money!'),
        ('PRO_SAFE_5','PRO_SAFE_5','MICHAEL','MICHAEL DE SANTA','Slow and steady, T. Slow and steady.'),
    )),
    ('vault_exit', 'Prólogo · Saída do cofre', 'pro.awc', (
        ('PRO_MCS2_2','PRO_MCS2_2','TREVOR','TREVOR PHILIPS',"There's enough here for us all to enjoy!"),
        ('PRO_MCS2_3','PRO_MCS2_3','MICHAEL','MICHAEL DE SANTA','Depends on how you look at it.'),
        ('PRO_LEAVE_03','PRO_LEAVE_03','TREVOR','TREVOR PHILIPS',"What's the hold up?"),
        ('PRO_MCS3LI_1','PRO_MCS3LI_1','TREVOR','TREVOR PHILIPS','Coming out, B.'),
    )),
    ('rescue', 'Prólogo · Reencontro', 'pro.awc', (
        ('PRO_RESCUED_1','PRO_RESCUED_1','MICHAEL','MICHAEL DE SANTA',"Fuck! You didn't have to do that!"),
        ('PRO_RESCUED_2','PRO_RESCUED_2','TREVOR','TREVOR PHILIPS',"Let's get going. There'll be time for grieving later."),
        ('PRO_RESCUED_3','PRO_RESCUED_3','MICHAEL','MICHAEL DE SANTA','Yeah, you got that right.'),
    )),
    ('shutter', 'Prólogo · Abrir a saída', 'pro.awc', (
        ('PRO_SHUTTER_1','PRO_SHUTTER_1','TREVOR','TREVOR PHILIPS',"What's this? Local resistance?"),
        ('PRO_SHUTTER_2','PRO_SHUTTER_2','MICHAEL','MICHAEL DE SANTA',"It ain't supposed to go down like this."),
        ('PRO_SHUTTER_3','PRO_SHUTTER_3','TREVOR','TREVOR PHILIPS','It never is. Come on. Go.'),
    )),
    ('shootout', 'Prólogo · Troca de tiros', 'pro.awc', (
        ('PRO_COMBATT_07','PRO_COMBATT_07','TREVOR','TREVOR PHILIPS',"Don't be as dumb as you look."),
        ('PRO_COMBATB_06','PRO_COMBATB_06','BRAD_SNIDER','BRAD SNIDER',"I ain't laying down for them."),
        ('PRO_COMBATT_03','PRO_COMBATT_03','TREVOR','TREVOR PHILIPS','Get out the way!'),
        ('PRO_COMBATM_07','PRO_COMBATM_07','MICHAEL','MICHAEL DE SANTA','Get down!'),
        ('PRO_RUNTOCAR_02','PRO_RUNTOCAR_02','MICHAEL','MICHAEL DE SANTA',"We got a window - let's go!"),
        ('PRO_COMBAT2_1','PRO_COMBAT2_1','TREVOR','TREVOR PHILIPS',"Can't be many more cops in this town."),
        ('PRO_COMBAT2_4','PRO_COMBAT2_4','TREVOR','TREVOR PHILIPS',"I got my share. It's still wide open!"),
    )),
    ('getaway_car', 'Prólogo · Chegar ao carro', 'pro.awc', (
        ('PRO_COMBAT3_1','PRO_COMBAT3_1','BRAD_SNIDER','BRAD SNIDER',"Car's up here! Let's go!"),
        ('PRO_COMBAT3_2','PRO_COMBAT3_2','TREVOR','TREVOR PHILIPS','Move! Come on!'),
        ('PRO_COMBAT3_3','PRO_COMBAT3_3','MICHAEL','MICHAEL DE SANTA',"Kid mighta bailed. This wasn't in the job description."),
        ('PRO_DRIVE1_5','PRO_DRIVE1_5','MICHAEL','MICHAEL DE SANTA',"I say there's a chopper, there's a chopper. We stick to the plan, we're home free."),
    )),
)

def joaat(label):
    value = 0
    for byte in label.lower().encode('utf-8'):
        value = (value + byte) & 0xffffffff
        value = (value + (value << 10)) & 0xffffffff
        value ^= value >> 6
    value = (value + (value << 3)) & 0xffffffff
    value ^= value >> 11
    return f'{(value + (value << 15)) & 0xffffffff:08X}'

def scene_texts(path):
    wanted = {joaat(label) for block in BLOCKS for row in block[3] for label in row[:2] if label}
    result = {}
    with path.open(encoding='utf-8-sig', newline='') as f:
        for row in csv.DictReader(f):
            if row['Hash'] not in wanted or row['Language'] not in ('pt-BR','en-US'):
                continue
            if not row['Path'].endswith(('/prolog.gxt2','/proaud.gxt2')):
                continue
            key = row['Hash'],row['Language']
            # Updated installed game tables have precedence over the base tables.
            if key not in result or row['Path'].startswith('update/'):
                result[key] = row
    for _,_,_,rows in BLOCKS:
        for label,_,_,_,expected in rows:
            actual = result.get((joaat(label),'en-US'),{}).get('Text','').removeprefix('~z~')
            if actual != expected:
                raise ValueError('A legenda local não corresponde à sequência validada: '+label)
            if not result.get((joaat(label),'pt-BR'),{}).get('Text','').strip():
                raise ValueError('Tradução local ausente: '+label)
    return result

def organize(database: Path, texts: Path, backup=True):
    source = scene_texts(texts)
    backup_path = None
    if backup:
        directory = database.parent/'backups'
        directory.mkdir(exist_ok=True)
        backup_path = directory/('before-gtav-story-'+datetime.now().strftime('%Y%m%d-%H%M%S')+'.sqlite3')
        with sqlite3.connect(database) as src, sqlite3.connect(backup_path) as dst: src.backup(dst)
    store = DubSyncStore(database)
    now = datetime.now(timezone.utc)
    video_id = compact('VID',STORY)
    moved = created = 0
    with store.Session.begin() as db:
        if not db.get(ProjectVideoRecord,video_id):
            db.add(ProjectVideoRecord(project_video_id=video_id, project_id=PROJECT, sequence_number=2,
                title='História · GTA V Enhanced',source_type='game',source_uri=GAME,source_key=STORY,
                duration_seconds=sum(len(b[3]) for b in BLOCKS),block_duration_seconds=1,status='ready',created_at=now,updated_at=now,
                metadata_json={'catalog_only':True,'story_ordered':True,'chronology_partial':True}))
            db.flush()
        db.get(ProjectVideoRecord,video_id).duration_seconds=sum(len(b[3]) for b in BLOCKS)
        for session in db.scalars(select(SessionRecord).where(SessionRecord.project_id==PROJECT)):
            config=dict(session.config_json or {})
            if config.get('catalog_id')=='gtav-enhanced':
                config.update(chronology_status='unmapped',production_requires_order=True)
                session.config_json=config
        sequence = 0
        for index,(key,title,member,rows) in enumerate(BLOCKS,1):
            sid = ident('session',STORY+':'+key)
            session = db.get(SessionRecord,sid)
            if not session:
                session=SessionRecord(session_id=sid,project_id=PROJECT,project_video_id=video_id,
                    source_type='game',source_uri=GAME+'/story/prologue/'+key,source_start=float(sequence),
                    requested_duration=float(len(rows)),language='pt-BR',state='complete',created_at=now,completed_at=now)
                db.add(session)
            session.config_json={'catalog_only':True,'catalog_id':STORY,'table':title,'story_ordered':True,
                'block_index':index,'block_total':len(BLOCKS),'mission':'Prólogo','mission_index':1,
                'scene_index':index,'chronology_status':'verified','chronology_partial':True,
                'chronology_revision':REVISION,'production_requires_order':True,'timing':'scene_order_only'}
            db.flush()
            for local,(label,alias,character,name,expected) in enumerate(rows,1):
                subtitle=source[(joaat(label),'pt-BR')]
                catalog_key=('proaud:'+joaat(alias)) if alias else ('prolog:'+joaat(label))
                lid,oid=compact('LIN',catalog_key),compact('OCC',catalog_key)
                line,occurrence=db.get(DialogueLine,lid),db.get(DialogueOccurrence,oid)
                cid='CHR_GTAV_'+character
                if not db.get(DubbingCharacter,cid):
                    db.add(DubbingCharacter(character_id=cid,project_id=PROJECT,name=name,display_name=name,
                        aliases_json=[],name_verified=True,active=True,created_at=now,updated_at=now))
                    db.flush()
                if not line:
                    line=DialogueLine(line_id=lid,project_id=PROJECT,source_language='en',dub_language='pt-BR',
                        source_text=expected,dub_text=subtitle['Text'].removeprefix('~z~'),editorial_status='accepted',
                        character_id=cid,created_at=now,updated_at=now)
                    db.add(line); db.flush(); created+=1
                elif line.project_id!=PROJECT or line.source_text!=expected:
                    raise ValueError('A fala existente difere da legenda validada: '+catalog_key)
                if line.character_id and line.character_id!=cid:
                    raise ValueError('Personagem existente diferente: '+catalog_key)
                line.character_id=cid
                alias_text=(source.get((joaat(alias),'pt-BR'),{}).get('Text','').removeprefix('~z~') if alias else '')
                has_audio=db.scalar(select(AudioTake.take_id).where(AudioTake.line_id==lid).limit(1))
                if alias_text and line.dub_text==alias_text and not has_audio:
                    line.dub_text=subtitle['Text'].removeprefix('~z~')
                if line.editorial_status=='pending': line.editorial_status='accepted'
                if not occurrence:
                    occurrence=DialogueOccurrence(occurrence_id=oid,line_id=lid,status='unmapped',created_at=now,condition_json={})
                    db.add(occurrence); db.flush()
                links=db.scalars(select(CaptureLink).where(CaptureLink.occurrence_id==oid)).all()
                if len(links)>1: raise ValueError('Mais de um vínculo para a fala; requer revisão: '+catalog_key)
                data=dict(occurrence.condition_json or {})
                if links:
                    link=links[0];event=db.get(EventRecord,link.event_id)
                    if link.session_id!=sid:
                        data.setdefault('catalog_origin',{'session_id':link.session_id,'source_start_time':link.source_start_time,
                            'source_end_time':link.source_end_time,'event_sequence':event.sequence,'local_sequence':occurrence.local_sequence})
                        moved+=1
                else:
                    event=EventRecord(event_id=ident('event',catalog_key),session_id=sid,sequence=local,
                        start_time=float(sequence),end_time=float(sequence+1),original_text=expected,
                        processed_text=line.dub_text,normalized_text=' '.join(line.dub_text.casefold().split()),
                        confidence=1,bbox_json=[],review_status=line.editorial_status,created_at=now,updated_at=now)
                    db.add(event);db.flush()
                    link=CaptureLink(capture_link_id=compact('CLK',catalog_key),occurrence_id=oid,session_id=sid,
                        event_id=event.event_id,source_start_time=float(sequence),source_end_time=float(sequence+1),confidence=1,created_at=now)
                    db.add(link)
                event.session_id=sid;event.sequence=local;event.segment_id='gtav_catalog'
                event.processed_text=line.dub_text
                event.normalized_text=' '.join(line.dub_text.casefold().split())
                event.start_time=float(sequence);event.end_time=float(sequence+1);event.timing_quality='scene_order_only'
                event.character=name;event.review_status=line.editorial_status
                link.session_id=sid;link.source_start_time=float(sequence);link.source_end_time=float(sequence+1)
                occurrence.local_sequence=local
                data['narrative_order']={'status':'verified','mission':'Prólogo','mission_index':1,'scene':title,
                    'scene_index':index,'line_index':local,'subtitle_label':label,'subtitle_hash':joaat(label),
                    'subtitle_text':subtitle['Text'].removeprefix('~z~'),
                    'subtitle_origin':subtitle['Path'],'member':member,'timing':'scene_order_only',
                    'evidence':'local GXT2 subtitle groups and mission scene sequence; not a global game timestamp',
                    'sequence_source':'https://www.grandtheftwiki.com/Prologue_(GTA_V)/Script',
                    'coverage':'mapped dialogue only; optional lines and intervening unmapped dialogue remain in catalogue'}
                if label=='PRO_SUBTITLE3':
                    proof=data.get('original_audio',{}).get('scene_opening_mismatch',{})
                    proof_path=Path(proof['manifest']) if proof.get('manifest') else None
                    if proof.get('status')=='playback_verified' and proof_path and proof_path.is_file():
                        manifest=json.loads(proof_path.read_text(encoding='utf-8'))
                        installed=Path(manifest.get('installed_path',''))
                        if manifest.get('playback_verified') and installed.is_file():
                            with installed.open('rb') as f: checksum=hashlib.file_digest(f,'sha256').hexdigest()
                            take=db.get(AudioTake,proof.get('take_id'))
                            if checksum==manifest.get('output_sha256') and take and take.occurrence_id==oid:
                                take.status='ready';take.approved_at=take.approved_at or now
                                occurrence.status='ready'
                                data['game_installation']={'status':'playback_verified','take_id':take.take_id,
                                    'manifest':str(proof_path),'installed_sha256':checksum,'verified_at':proof.get('verified_at')}
                occurrence.condition_json=data
                sequence+=1
        db.flush()
    store.engine.dispose()
    return {'blocks':len(BLOCKS),'ordered_lines':sum(len(b[3]) for b in BLOCKS),'moved_links':moved,'new_lines':created,'backup':str(backup_path) if backup_path else None}

if __name__=='__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--database',type=Path,required=True)
    parser.add_argument('--texts',type=Path,required=True)
    args=parser.parse_args()
    print(json.dumps(organize(args.database,args.texts),ensure_ascii=False,indent=2))
