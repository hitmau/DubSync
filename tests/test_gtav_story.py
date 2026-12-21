import csv
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from sqlalchemy import select,func
from Dupsync.database.models import (AudioTake,CaptureLink,DialogueLine,DialogueOccurrence,
    DubbingCharacter,DubbingProject,EventRecord,SessionRecord,VoiceProfile,TtsJob)
from Dupsync.database.store import DubSyncStore,utc_now
from Dupsync.dubbing.service import DubbingService,DubbingError
from Dupsync.projects.context import set_project_context,reset_project_context
from Dupsync.scripts.organize_gtav_story import BLOCKS,PROJECT,compact,ident,joaat,organize

class GtaStoryTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory()
        self.root=Path(self.temp.name)
        self.database=self.root/'test.sqlite3'
        self.store=DubSyncStore(self.database)
        self.token=set_project_context(PROJECT)
        self.service=DubbingService(self.store,self.root)

    def tearDown(self):
        reset_project_context(self.token)
        self.store.engine.dispose()
        self.temp.cleanup()

    def test_catalogue_batch_is_rejected_before_any_generation(self):
        with patch.object(self.store,'session',return_value={'config_json':{'production_requires_order':True}}), \
             patch.object(self.service,'list_lines') as read,patch.object(self.service,'create_take') as create:
            with self.assertRaises(DubbingError) as error:
                self.service.enqueue_batch('catalog',mode='block')
            self.assertEqual(error.exception.code,'story_order_required')
            read.assert_not_called();create.assert_not_called()

    def test_batch_queues_in_scene_order_even_if_input_is_shuffled(self):
        def row(n):
            return {'line_id':str(n),'occurrence_id':str(n),'editorial_status':'accepted',
                'character_id':'character','character_verified':True,'voice_ready':True,'voice_profile_id':'profile',
                'character_name':'Trevor','emotion':'normal','emotion_intensity':.7,'dub_language':'pt-BR',
                'production_order_required':True,'narrative_order':{'status':'verified','mission_index':1,'scene_index':1,'line_index':n}}
        with patch.object(self.store,'session',return_value={'config_json':{'production_requires_order':True,'story_ordered':True}}), \
             patch.object(self.service,'list_lines',return_value=[row(3),row(1),row(2)]), \
             patch.object(self.service,'create_take',side_effect=lambda *a,**k:{'take':{'occurrence_id':a[1]}}) as create:
            result=self.service.enqueue_batch('opening')
            self.assertEqual(result['occurrence_ids'],['1','2','3'])
            self.assertEqual([c.args[1] for c in create.call_args_list],['1','2','3'])

    def test_organizer_preserves_take_identity_and_is_idempotent(self):
        now=utc_now();sid='catalog';text_path=self.root/'texts.csv'
        with text_path.open('w',encoding='utf-8',newline='') as f:
            writer=csv.DictWriter(f,fieldnames=['Path','Language','Hash','Text']);writer.writeheader()
            for _,_,_,rows in BLOCKS:
                for label,_,_,_,english in rows:
                    for language,text in [('en-US',english),('pt-BR','Tradução de '+label)]:
                        writer.writerow({'Path':'x64b.rpf/data/lang/x/prolog.gxt2','Language':language,'Hash':joaat(label),'Text':text})
        with self.store.Session.begin() as db:
            db.add(DubbingProject(project_id=PROJECT,name='GTA',slug='gta-v-enhanced',game_title='GTA',source_language='en',dub_language='pt-BR',created_at=now,updated_at=now));db.flush()
            db.add(SessionRecord(session_id=sid,project_id=PROJECT,source_type='game',source_uri='game',state='complete',source_start=0,requested_duration=7,language='pt-BR',created_at=now,config_json={'catalog_only':True,'catalog_id':'gtav-enhanced','table':'proaud.gxt2','block_index':364}));db.flush()
            chars={}
            for _,_,_,rows in BLOCKS:
                for label,alias,char,name,en in rows:
                    if not alias:continue
                    cid='CHR_GTAV_'+char
                    if cid not in chars:
                        db.add(DubbingCharacter(character_id=cid,project_id=PROJECT,name=name,display_name=name,name_verified=True,active=True,created_at=now,updated_at=now));db.flush();chars[cid]=True
                    key='proaud:'+joaat(alias);lid,oid=compact('LIN',key),compact('OCC',key)
                    db.add(DialogueLine(line_id=lid,project_id=PROJECT,character_id=cid,source_language='en',dub_language='pt-BR',source_text=en,dub_text='Adaptação preservada',editorial_status='pending',created_at=now,updated_at=now));db.flush()
                    db.add(DialogueOccurrence(occurrence_id=oid,line_id=lid,created_at=now,condition_json={}));db.flush()
                    eid=ident('event',key)
                    db.add(EventRecord(event_id=eid,session_id=sid,sequence=99,segment_id='gtav_catalog',start_time=100,end_time=101,original_text=en,processed_text='Texto',normalized_text='texto',confidence=1,bbox_json=[],created_at=now,updated_at=now));db.flush()
                    db.add(CaptureLink(capture_link_id=compact('CLK',key),occurrence_id=oid,session_id=sid,event_id=eid,source_start_time=100,source_end_time=101,created_at=now));db.flush()
            db.add(VoiceProfile(voice_profile_id='profile',character_id='CHR_GTAV_TREVOR',name='Trevor',language='pt-BR',voice_mode='clone',created_at=now,updated_at=now));db.flush()
            db.add(AudioTake(take_id='preserved',line_id=compact('LIN','proaud:'+joaat('PRO_INTRO_6')),occurrence_id=compact('OCC','proaud:'+joaat('PRO_INTRO_6')),voice_profile_id='profile',provider='omnivoice',model_name='test',text_used='Adaptação preservada',status='generated',version=1,created_at=now))
        first=organize(self.database,text_path,backup=False)
        second=organize(self.database,text_path,backup=False)
        total=sum(len(block[3]) for block in BLOCKS)
        existing=sum(1 for block in BLOCKS for row in block[3] if row[1])
        self.assertEqual((first['moved_links'],first['new_lines']),(existing,total-existing))
        self.assertEqual((second['moved_links'],second['new_lines']),(0,0))
        with self.store.Session() as db:
            take=db.get(AudioTake,'preserved')
            self.assertEqual(take.status,'generated')
            self.assertEqual(db.get(DialogueLine,take.line_id).dub_text,'Adaptação preservada')
            self.assertEqual(db.scalar(select(func.count()).select_from(CaptureLink)),total)
        sessions=self.service.sessions()
        self.assertEqual([x['block_index'] for x in sessions[:2]],[1,2])
        self.assertTrue(all(x['story_ordered'] for x in sessions[:2]))
        opening=self.service.list_lines(sessions[0]['session_id'])
        self.assertEqual([x['narrative_order']['line_index'] for x in opening],[1,2,3,4,5])
        self.assertEqual(opening[2]['takes'][0]['take_id'],'preserved')
        snapshot=self.service.status_map()
        self.assertEqual(snapshot['order_scope'],'story')
        self.assertEqual(snapshot['mapped_blocks'],len(BLOCKS))
        self.assertEqual(len(snapshot['points']),total)
        self.assertEqual(snapshot['counts'],{'pending':total-1,'publishing':1})
        self.assertEqual([p[0] for p in snapshot['points']],list(range(1,total+1)))

    def test_scoped_worker_leaves_other_game_jobs_queued(self):
        from Dupsync.dubbing.jobs import DubbingWorker
        from Dupsync.integration.service import IntegrationService
        now=utc_now()
        with self.store.Session.begin() as db:
            for pid in (PROJECT,'other'):
                db.add(DubbingProject(project_id=pid,name=pid,slug='gta-v-enhanced' if pid==PROJECT else 'other',game_title=pid,created_at=now,updated_at=now))
            db.flush()
            for pid in (PROJECT,'other'):
                db.add(DubbingCharacter(character_id=pid,project_id=pid,name=pid,display_name=pid,created_at=now,updated_at=now))
                db.add(DialogueLine(line_id=pid,project_id=pid,source_language='en',dub_language='pt-BR',source_text=pid,dub_text=pid,created_at=now,updated_at=now))
            db.flush()
            for pid in (PROJECT,'other'):
                db.add(DialogueOccurrence(occurrence_id=pid,line_id=pid,created_at=now))
                db.add(VoiceProfile(voice_profile_id=pid,character_id=pid,name=pid,language='pt-BR',voice_mode='clone',created_at=now,updated_at=now))
            db.flush()
            for pid in (PROJECT,'other'):
                db.add(AudioTake(take_id=pid,line_id=pid,occurrence_id=pid,voice_profile_id=pid,provider='omnivoice',model_name='test',text_used=pid,status='queued',version=1,created_at=now))
            db.flush()
            for pid in (PROJECT,'other'):
                db.add(TtsJob(job_id=pid,take_id=pid,status='queued',priority=999 if pid=='other' else 1,queued_at=now))
        worker=DubbingWorker(self.service)
        worker.set_project_scope(PROJECT)
        self.assertEqual(DubbingWorker(self.service).project_scope,PROJECT)
        self.assertEqual(self.service.next_queued_job('test',PROJECT)['project_id'],PROJECT)
        self.assertFalse(self.service.has_queued_jobs(PROJECT))
        self.assertTrue(self.service.has_queued_jobs('other'))
        with self.store.Session() as db:
            self.assertEqual(db.get(TtsJob,'other').status,'queued')
        # GTA scene archives use their own installer, never the REPLACED DLL.
        self.assertEqual(IntegrationService(self.store,self.root).schedule_auto_publish(PROJECT)['status'],'deferred')

if __name__=='__main__':unittest.main()
