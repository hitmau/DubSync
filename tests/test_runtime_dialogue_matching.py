from __future__ import annotations

import importlib
import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import patch

from fastapi.testclient import TestClient

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.database.models import (AudioTake, DialogueLine, DialogueOccurrence,
                                     DubbingCharacter, VoiceProfile)
from Dupsync.database.store import DubSyncStore
from Dupsync.dubbing.service import DubbingService
from Dupsync.events.dialogue_matching import best_dialogue_match
from Dupsync.projects.context import reset_project_context, set_project_context
from Dupsync.projects.service import ProjectService


class DialogueMatchingTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="dubsync-live-match-")
        self.root = Path(self.temporary.name)
        self.store = DubSyncStore(self.root / "dubsync.sqlite3")
        self.project_service = ProjectService(self.store, self.root)
        self.project = self.project_service.create_project({
            "name": "Projeto de Teste", "game_title": "Jogo", "slug": "projeto-match",
            "original_language": "en", "capture_language": "en", "dub_language": "pt-BR",
        })

    def tearDown(self):
        self.store.engine.dispose()
        self.temporary.cleanup()

    def add_catalog_line(self, line_id: str, text: str, *, project_id: str | None = None,
                         character_id: str | None = None, occurrence_id: str | None = None):
        now = datetime.now(timezone.utc)
        project_id = project_id or self.project["project_id"]
        occurrence_id = occurrence_id or f"occ-{line_id}"
        with self.store.Session.begin() as db:
            if character_id:
                db.add(DubbingCharacter(
                    character_id=character_id, project_id=project_id, name="Mara",
                    display_name="Mara Vance", aliases_json=["Mara"], notes="",
                    name_verified=True, active=True, created_at=now, updated_at=now,
                ))
            db.add(DialogueLine(
                line_id=line_id, project_id=project_id, character_id=character_id,
                source_language="en", dub_language="pt-BR", source_text=text,
                dub_text=f"PT: {text}", direction="", emotion=None,
                emotion_intensity=.7, editorial_status="accepted", created_at=now, updated_at=now,
            ))
            db.add(DialogueOccurrence(
                occurrence_id=occurrence_id, line_id=line_id, scene_id=None, route_id=None,
                local_sequence=1, condition_json={}, target_duration_ms=2500,
                runtime_trigger_id=None, runtime_trigger_type=None, status="unmapped", created_at=now,
            ))

    def add_approved_take(self, line_id: str, occurrence_id: str | None = None,
                          take_id: str = "take-approved") -> bytes:
        now = datetime.now(timezone.utc)
        occurrence_id = occurrence_id or f"occ-{line_id}"
        with self.store.Session.begin() as db:
            db.add(VoiceProfile(
                voice_profile_id="voice-mara", character_id="character-mara",
                language="pt-BR", name="Mara clone", created_at=now, updated_at=now,
            ))
            db.add(AudioTake(
                take_id=take_id, line_id=line_id, occurrence_id=occurrence_id,
                voice_profile_id="voice-mara", text_used="Fala dublada", status="approved",
                audio_master_path=f"projects/{self.project['slug']}/dubbing/audio/{take_id}.wav",
                created_at=now, approved_at=now,
            ))
        audio = b"RIFF-approved-test-audio"
        audio_path = self.root / "projects" / self.project["slug"] / "dubbing" / "audio" / f"{take_id}.wav"
        audio_path.parent.mkdir(parents=True, exist_ok=True)
        audio_path.write_bytes(audio)
        return audio

    def runtime_event(self, text: str, character: str | None = None):
        session_id = "a1234567-1234-1234-1234-123456789012"
        token = set_project_context(self.project["project_id"])
        try:
            self.store.create_session(session_id, "game", "runtime", 0, 30, "en", {}, "running")
            event = self.store.add_manual_event(session_id, text, 2, 4, character=character)
        finally:
            reset_project_context(token)
        return session_id, event

    def test_fuzzy_typo_match_is_read_only_and_returns_occurrence_and_character(self):
        line_id = "line-known"
        self.add_catalog_line(line_id, "Precisamos sair daqui.", character_id="character-mara")
        token = set_project_context(self.project["project_id"])
        try:
            suggestion = self.store.match_dialogue_catalog(
                "Precizamos sair daqui", self.project["project_id"], "Mara",
            )
        finally:
            reset_project_context(token)

        self.assertIsNotNone(suggestion)
        self.assertEqual(suggestion["line_id"], line_id)
        self.assertGreaterEqual(suggestion["score"], 85)
        self.assertEqual(suggestion["occurrence_count"], 1)
        self.assertEqual(suggestion["occurrence_ids"], [f"occ-{line_id}"])
        self.assertTrue(suggestion["character_match"])
        self.assertEqual(suggestion["source_text"], "Precisamos sair daqui.")

    def test_only_lines_with_occurrences_in_the_requested_project_are_candidates(self):
        other = self.project_service.create_project({
            "name": "Outro", "game_title": "Outro jogo", "slug": "outro-match",
            "original_language": "en", "capture_language": "en", "dub_language": "pt-BR",
        })
        self.add_catalog_line("line-other", "Fala secreta do outro projeto.", project_id=other["project_id"])
        self.add_catalog_line("line-active", "Fala do projeto ativo.")
        token = set_project_context(self.project["project_id"])
        try:
            suggestion = self.store.match_dialogue_catalog(
                "Fala secreta do outro projeto", self.project["project_id"],
            )
        finally:
            reset_project_context(token)
        self.assertIsNotNone(suggestion)
        self.assertEqual(suggestion["line_id"], "line-active")
        self.assertLessEqual(suggestion["score"], 60)
        self.assertEqual(suggestion["strength"], "weak")

    def test_speaker_hint_breaks_ties_without_changing_text_score(self):
        result = best_dialogue_match("Same line", [
            {"line_id": "a", "source_text": "Same line", "character": "Nora"},
            {"line_id": "b", "source_text": "Same line", "character": "Mara"},
        ], "Mara")
        self.assertEqual(result["line_id"], "b")
        self.assertEqual(result["score"], 100)
        self.assertTrue(result["character_match"])

    def test_identical_lines_on_different_routes_are_marked_ambiguous(self):
        result = best_dialogue_match("Same line", [
            {"line_id": "route-a", "source_text": "Same line", "character": "Nora"},
            {"line_id": "route-b", "source_text": "Same line", "character": "Mara"},
        ])
        self.assertEqual(result["strength"], "ambiguous")
        self.assertTrue(result["ambiguous"])
        self.assertEqual(result["score"], 100)
        self.assertEqual(len(result["alternatives"]), 1)
        self.assertEqual(result["alternatives"][0]["line_id"], "route-b")

    def test_character_hint_resolves_duplicate_line_candidates(self):
        result = best_dialogue_match("Same line", [
            {"line_id": "route-a", "source_text": "Same line", "character": "Nora"},
            {"line_id": "route-b", "source_text": "Same line", "character": "Mara"},
        ], "Mara")
        self.assertEqual(result["line_id"], "route-b")
        self.assertFalse(result["ambiguous"])
        self.assertEqual(result["alternatives"], [])

    def test_pending_match_api_returns_suggestion_without_rewriting_ocr(self):
        session_id = "a1234567-1234-1234-1234-123456789012"
        token = set_project_context(self.project["project_id"])
        try:
            self.store.create_session(session_id, "game", "runtime", 0, 30, "en", {}, "running")
            event = self.store.add_manual_event(
                session_id, "Precisamos sair daqui.", 2, 4,
                assets=[{"kind": "best", "path": "evidence/best.png"}],
                ocr_observation={"raw_text": "Mauricio: Precisamos sair daqui."},
            )
        finally:
            reset_project_context(token)
        self.add_catalog_line("line-api", "Precisamos sair daqui.")

        app_main = importlib.import_module("Dupsync.app.main")
        with patch.object(app_main, "store", self.store), patch.object(
            app_main, "dubbing_service", DubbingService(self.store, self.root),
        ), patch.object(
            app_main, "_runtime_job_or_404",
            return_value=(object(), {"project_id": self.project["project_id"]}),
        ):
            response = TestClient(app_main.app).get(
                f"/api/runtime-capture/{session_id}/match/{event['event_id']}",
                headers={"X-DubSync-Project": self.project["project_id"]},
            )

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json()["ocr_text"], "Mauricio: Precisamos sair daqui.")
        self.assertEqual(response.json()["comparison_text"], "Precisamos sair daqui.")
        self.assertEqual(response.json()["match"]["line_id"], "line-api")
        self.assertFalse(response.json()["take_playback"]["available"])
        self.assertEqual(response.json()["take_playback"]["reason"], "no_approved_take")
        saved = self.store.event(event["event_id"])
        self.assertEqual(saved["original_text"], "Mauricio: Precisamos sair daqui.")
        self.assertEqual(saved["assets_json"], [{"kind": "best", "path": "evidence/best.png"}])

    def test_explicit_runtime_take_playback_returns_only_the_unique_approved_take(self):
        self.add_catalog_line("line-play", "Precisamos sair daqui.", character_id="character-mara")
        audio = self.add_approved_take("line-play")
        session_id, event = self.runtime_event("Precisamos sair daqui.", character="Mara")
        app_main = importlib.import_module("Dupsync.app.main")
        with patch.object(app_main, "store", self.store), patch.object(
            app_main, "dubbing_service", DubbingService(self.store, self.root),
        ), patch.object(
            app_main, "_runtime_job_or_404",
            return_value=(object(), {"project_id": self.project["project_id"]}),
        ):
            client = TestClient(app_main.app)
            headers = {"X-DubSync-Project": self.project["project_id"]}
            match = client.get(
                f"/api/runtime-capture/{session_id}/match/{event['event_id']}", headers=headers,
            )
            self.assertEqual(match.status_code, 200)
            self.assertTrue(match.json()["take_playback"]["available"])
            self.assertEqual(match.json()["take_playback"]["take_id"], "take-approved")

            route = f"/api/runtime-capture/{session_id}/events/{event['event_id']}/take-playback"
            unconfirmed = client.post(route, json={"confirmed": False}, headers=headers)
            self.assertEqual(unconfirmed.status_code, 400)
            dispatched = client.post(route, json={"confirmed": True}, headers=headers)

        self.assertEqual(dispatched.status_code, 200)
        self.assertEqual(dispatched.content, audio)
        self.assertEqual(dispatched.headers["x-dubsync-take-id"], "take-approved")
        self.assertEqual(dispatched.headers["x-dubsync-occurrence-id"], "occ-line-play")
        self.assertEqual(self.store.event(event["event_id"])["review_status"], "pending")

    def test_ambiguous_runtime_text_never_exposes_or_returns_take_audio(self):
        self.add_catalog_line("line-route-a", "Abra a porta.", character_id="character-mara")
        self.add_catalog_line("line-route-b", "Abra a porta.")
        self.add_approved_take("line-route-a")
        session_id, event = self.runtime_event("Abra a porta.")
        app_main = importlib.import_module("Dupsync.app.main")
        with patch.object(app_main, "store", self.store), patch.object(
            app_main, "dubbing_service", DubbingService(self.store, self.root),
        ), patch.object(
            app_main, "_runtime_job_or_404",
            return_value=(object(), {"project_id": self.project["project_id"]}),
        ):
            client = TestClient(app_main.app)
            headers = {"X-DubSync-Project": self.project["project_id"]}
            match = client.get(
                f"/api/runtime-capture/{session_id}/match/{event['event_id']}", headers=headers,
            )
            response = client.post(
                f"/api/runtime-capture/{session_id}/events/{event['event_id']}/take-playback",
                json={"confirmed": True}, headers=headers,
            )
        self.assertTrue(match.json()["match"]["ambiguous"])
        self.assertFalse(match.json()["take_playback"]["available"])
        self.assertEqual(match.json()["take_playback"]["reason"], "match_not_confident")
        self.assertEqual(response.status_code, 409)
        self.assertEqual(self.store.event(event["event_id"])["review_status"], "pending")

    def test_empty_or_unmatched_input_has_no_match(self):
        self.assertIsNone(best_dialogue_match("   ", [{"source_text": "Anything"}]))
        self.assertIsNone(best_dialogue_match("", []))
        self.assertIsNone(best_dialogue_match(
            "Completamente diferente aqui",
            [{"line_id": "unrelated", "source_text": "Alternative route opened"}],
        ))


if __name__ == "__main__":
    unittest.main()
