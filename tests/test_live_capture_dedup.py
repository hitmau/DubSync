"""Live OCR must not create adjacent copies of a still-visible subtitle."""

import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from Dupsync.database.store import DubSyncStore


class LiveCaptureDedupTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.store = DubSyncStore(Path(self.temp.name) / "capture.sqlite3")
        self.store.create_session("live", "game", "monitor://1", 0, 0, "pt", {})

    def tearDown(self):
        self.store.engine.dispose()
        self.temp.cleanup()

    @staticmethod
    def draft(at, text):
        return {"start_time": at, "original_text": text, "processed_text": text,
                "normalized_text": text.lower(), "confidence": .98,
                "bbox_json": [10, 20, 300, 40], "region_id": "roi-1",
                "text_phash": "aabbccdd"}

    def test_repeated_reading_reuses_event_until_different_subtitle(self):
        first, duplicate = self.store.add_event("live", self.draft(1, "Oi, como vai você?"))
        self.assertFalse(duplicate)
        self.store.finish_event(first, 2)
        repeated, duplicate = self.store.add_event("live", self.draft(12, "Oi, como vai você?"))
        self.assertTrue(duplicate)
        self.assertEqual(repeated, first)
        self.store.finish_event(repeated, 13)
        self.assertEqual(self.store.event(first)["end_time"], 13)

        second, duplicate = self.store.add_event("live", self.draft(14, "Está tudo bem por aí."))
        self.assertFalse(duplicate)
        self.store.finish_event(second, 15)
        later, duplicate = self.store.add_event("live", self.draft(16, "Oi, como vai você?"))
        self.assertFalse(duplicate)
        self.assertNotEqual(later, first)

    def test_existing_adjacent_copies_are_hidden_but_retained(self):
        with patch("Dupsync.database.store.same_live_subtitle", return_value=False):
            ids = []
            for at in (1, 3, 5):
                event_id, duplicate = self.store.add_event("live", self.draft(at, "Legenda persistente."))
                self.assertFalse(duplicate)
                self.store.finish_event(event_id, at + 1)
                ids.append(event_id)
        self.store.review(ids[1], "accept", {})
        self.store.set_session_state("live", "complete")
        preview = self.store.consolidate_real_capture_duplicates(dry_run=True)
        self.assertEqual(preview["merged_events"], 2)
        self.assertEqual(len(self.store.events("live")), 3)
        applied = self.store.consolidate_real_capture_duplicates(dry_run=False)
        self.assertEqual(applied["merged_events"], 2)
        self.assertEqual(self.store.consolidate_real_capture_duplicates(dry_run=False)["merged_events"], 0)
        self.assertEqual([row["event_id"] for row in self.store.events("live")], [ids[0]])
        self.assertEqual(self.store.event(ids[0])["review_status"], "accepted")
        self.assertEqual(self.store.event(ids[0])["end_time"], 6)
        self.assertEqual(self.store.event(ids[1])["merged_into"], ids[0])
        self.assertEqual(self.store.event(ids[2])["merged_into"], ids[0])

    def test_same_text_after_different_live_text_is_new_even_with_short_gap(self):
        first, _ = self.store.add_event("live", self.draft(1.0, "Olá, você chegou."))
        self.store.finish_event(first, 1.1)
        second, _ = self.store.add_event("live", self.draft(1.2, "A porta está aberta."))
        self.store.finish_event(second, 1.3)
        repeated, duplicate = self.store.add_event("live", self.draft(1.4, "Olá, você chegou."))
        self.assertFalse(duplicate)
        self.assertNotEqual(repeated, first)


if __name__ == "__main__":
    unittest.main()
