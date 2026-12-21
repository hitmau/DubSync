from __future__ import annotations

import sys
import tempfile
import unittest
from datetime import datetime, timezone
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.capture.session_manager import validate_regions
from Dupsync.detector.visual import Region
from Dupsync.events.processor import DialogueProcessor
from Dupsync.events.tracker import Active, Candidate
from Dupsync.capture.models import FramePacket
from Dupsync.database.store import DubSyncStore
from Dupsync.ocr.engine import OcrLine


class RoiFeaturesTests(unittest.TestCase):
    def test_live_analysis_reports_detector_and_ocr_timings(self) -> None:
        class Source:
            is_live = True
            frames_read = 2
            last_source_time = 1.2

            def iter_frames(self):
                yield frame
                yield FramePacket(frame.image.copy(), "test", "live", 2,
                                  1.2, datetime.now(timezone.utc), 1_200_000_000)

            def close(self) -> None:
                pass

        class Ocr:
            def open(self) -> None:
                pass

            def recognize(self, _image):
                return []

        region = Region.from_dict(validate_regions([{
            "name": "Legenda", "x": .1, "y": .5, "width": .8, "height": .4,
        }])[0])
        frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", 1,
                            1.0, datetime.now(timezone.utc), 1_000_000_000)
        processor = DialogueProcessor(None, "metrics-test", Path("."), [region], "en", ocr=Ocr())

        result = processor.run(Source())

        self.assertEqual(result["ocr_calls"], 1)
        self.assertGreater(result["detection_ms_avg"], 0)
        self.assertGreater(result["ocr_ms_avg"], 0)
        self.assertEqual(result["frames_dropped"], 0)

    def test_roi_character_portrait_is_persisted_with_profile(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            store = DubSyncStore(Path(directory) / "dubsync.sqlite3")
            try:
                store.save_roi_characters("roi-portrait", [{
                    "character_id": "portrait-character", "name": "Mara", "notes": "",
                }])
                photo_path = Path(directory) / "mara.png"
                item = store.update_character_photo("portrait-character", str(photo_path), "mara.png",
                                                    "image/png", 1234)
                self.assertEqual(item["photo_name"], "mara.png")
                self.assertEqual(item["photo_mime"], "image/png")
                self.assertEqual(item["photo_bytes"], 1234)
                saved = store.roi_characters("roi-portrait")[0]
                self.assertEqual(saved["photo_path"], str(photo_path))
            finally:
                store.engine.dispose()

    def test_relative_lifetime_uses_analysis_start(self) -> None:
        config = validate_regions([{
            "name": "dialogue", "x": .1, "y": .7, "width": .8, "height": .2,
            "lifetime": {"enabled": True, "windows": [
                {"mode": "relative", "start": 10, "end": 20},
                {"mode": "absolute", "start": 200, "end": 205},
            ]},
        }])[0]
        region = Region.from_dict(config, source_start=170)
        self.assertFalse(region.active_at(179.999))
        self.assertTrue(region.active_at(180))
        self.assertFalse(region.active_at(190))
        self.assertTrue(region.active_at(202))

    def test_disabled_roi_is_not_active_and_lock_state_survives_validation(self) -> None:
        config = validate_regions([{
            "name": "Legenda", "x": .1, "y": .7, "width": .8, "height": .2,
            "enabled": False, "locked": True,
        }])[0]
        region = Region.from_dict(config)
        self.assertFalse(region.active_at(0))
        self.assertTrue(region.locked)
        self.assertFalse(config["enabled"])

    def test_motion_interpolates_position_and_size(self) -> None:
        config = validate_regions([{
            "x": .1, "y": .2, "width": .3, "height": .1,
            "motion": {"enabled": True, "keyframes": [
                {"mode": "relative", "time": 0, "x": .1, "y": .2, "width": .3, "height": .1},
                {"mode": "relative", "time": 10, "x": .3, "y": .4, "width": .5, "height": .2},
            ]},
        }])[0]
        region = Region.from_dict(config, source_start=170)
        for actual, expected in zip(region.geometry_at(175), (.2, .3, .4, .15)):
            self.assertAlmostEqual(actual, expected)
        self.assertEqual(region.bounds(np.zeros((100, 200, 3), np.uint8), 175), (40, 30, 120, 45))

    def test_speaker_area_tracks_roi_movement(self) -> None:
        config = validate_regions([{
            "x": .1, "y": .2, "width": .3, "height": .2,
            "speaker_enabled": True,
            "speaker_region": {"x": .1, "y": .1, "width": .2, "height": .05},
            "motion": {"enabled": True, "keyframes": [
                {"mode": "absolute", "time": 0, "x": .2, "y": .3, "width": .3, "height": .2},
            ]},
        }])[0]
        region = Region.from_dict(config)
        self.assertEqual(region.speaker_bounds(np.zeros((100, 200, 3), np.uint8), 1), (40, 20, 80, 25))

    def test_invalid_windows_and_boxes_are_rejected(self) -> None:
        base = {"x": .1, "y": .7, "width": .8, "height": .2}
        for extra in (
            {"lifetime": {"enabled": True, "windows": []}},
            {"lifetime": {"enabled": True, "windows": [{"mode": "relative", "start": 10, "end": 3}]}},
            {"motion": {"enabled": True, "keyframes": []}},
            {"speaker_enabled": True},
            {"speaker_enabled": True, "speaker_region": {"x": .9, "y": .1, "width": .2, "height": .1}},
        ):
            with self.subTest(extra=extra), self.assertRaises(ValueError):
                validate_regions([{**base, **extra}])

    def test_character_prefix_separates_speaker_from_spoken_line(self) -> None:
        name, speech = DialogueProcessor._detect_inline_character(
            "  Mauricio: Como está você, Marihá?  ",
            {"enabled": True, "prefix_before_colon": True},
        )
        self.assertEqual(name, "Mauricio")
        self.assertEqual(speech, "Como está você, Marihá?")
        self.assertEqual(DialogueProcessor._detect_inline_character(
            "Sem prefixo.", {"prefix_before_colon": True}), (None, "Sem prefixo."))

    def test_character_prefix_uses_first_configured_delimiter(self) -> None:
        config = validate_regions([{
            "x": .1, "y": .5, "width": .8, "height": .4,
            "character_detection": {
                "enabled": True, "prefix_before_colon": True, "delimiter": "|",
            },
        }])[0]
        region = Region.from_dict(config)
        text = "Mauricio|Como está você|Marihá?"

        self.assertEqual(
            DialogueProcessor._detect_inline_character(text, config["character_detection"]),
            ("Mauricio", "Como está você|Marihá?"),
        )
        self.assertEqual(DialogueProcessor._speech_text(text, region), "Como está você|Marihá?")
        self.assertEqual(config["character_detection"]["delimiter"], "|")

    def test_character_delimiter_must_be_one_non_whitespace_character(self) -> None:
        base = {"x": .1, "y": .5, "width": .8, "height": .4}
        for delimiter in ("", "::", " "):
            with self.subTest(delimiter=delimiter), self.assertRaises(ValueError):
                validate_regions([{**base, "character_detection": {
                    "enabled": True, "prefix_before_colon": True, "delimiter": delimiter,
                }}])

    def test_detected_inline_character_creates_roi_profile_and_keeps_raw_ocr(self) -> None:
        config = validate_regions([{
            "name": "Diálogo", "roi_id": "dialogue-roi", "x": .1, "y": .5,
            "width": .8, "height": .4,
            "character_detection": {"enabled": True, "prefix_before_colon": True, "delimiter": "|"},
        }])[0]

        class Store:
            draft = None
            profile = None

            def ensure_roi_character(self, roi_id: str, name: str, notes: str) -> dict:
                self.profile = {"roi_id": roi_id, "name": name, "character_id": "mauricio-id", "notes": notes}
                return self.profile

            def add_event(self, _session_id: str, draft: dict,
                          _replace_scope: dict | None = None) -> tuple[str, bool]:
                self.draft = draft
                return "event-one", False

        class Source:
            def __init__(self, frame: FramePacket) -> None:
                self.frame = frame

            def frame_near(self, _source_time: float) -> FramePacket:
                return self.frame

        frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", 1,
                            1.0, datetime.now(timezone.utc), 1_000_000_000)
        raw = "Mauricio|Como está você?"
        candidate = Candidate(raw, .93, (20, 55, 100, 22), frame,
                              frame.image[55:77, 20:120].copy(), "0000000000000000", raw_text=raw)
        store = Store()
        with tempfile.TemporaryDirectory() as directory:
            processor = DialogueProcessor(store, "test", Path(directory),
                                          [Region.from_dict(config)], "pt", ocr=object())
            processor.trackers["Diálogo"].active = Active(candidate, 1.0)
            draft = processor.trackers["Diálogo"]._start(candidate, {})
            self.assertEqual(processor._save_start(draft, Source(frame)), "event-one")

        self.assertEqual(store.profile["name"], "Mauricio")
        self.assertEqual(store.draft["character_profile_id"], "mauricio-id")
        self.assertEqual(store.draft["original_text"], raw)
        self.assertEqual(store.draft["processed_text"], "Como está você?")
        self.assertIn("MP3 ou WAV", store.profile["notes"])

    def test_character_color_matches_configured_text_color_inside_dialogue_box(self) -> None:
        image = np.zeros((24, 32, 3), dtype=np.uint8)
        image[8:16, 5:20] = (220, 40, 30)  # BGR for configured #1E28DC.
        image[2:6, 22:27] = (30, 220, 40)  # Other bright text/art should not win over the larger match.
        character = DialogueProcessor._detect_character_color(
            image, (0, 0, 32, 24), [{"name": "Mauricio", "color": "#1E28DC", "tolerance": 8}],
        )
        self.assertEqual(character, "Mauricio")

    def test_color_detection_is_independent_of_separator_and_speaker_roi(self) -> None:
        config = validate_regions([{
            "name": "Legenda geral", "roi_id": "dialogue-roi", "x": .1, "y": .5,
            "width": .8, "height": .4,
            "character_detection": {
                "enabled": False, "prefix_before_colon": False, "color_enabled": True,
                "color_rules": [{"name": "Marihá", "color": "#1E28DC", "tolerance": 8}],
            },
        }])[0]

        class Store:
            draft = None
            profile = None

            def ensure_roi_character(self, roi_id: str, name: str, notes: str) -> dict:
                self.profile = {"roi_id": roi_id, "name": name, "character_id": "mariha-id", "notes": notes}
                return self.profile

            def add_event(self, _session_id: str, draft: dict,
                          _replace_scope: dict | None = None) -> tuple[str, bool]:
                self.draft = draft
                return "event-color", False

        class Source:
            def __init__(self, frame: FramePacket) -> None:
                self.frame = frame

            def frame_near(self, _source_time: float) -> FramePacket:
                return self.frame

        frame_image = np.zeros((100, 200, 3), dtype=np.uint8)
        frame_image[55:65, 40:65] = (220, 40, 30)
        frame = FramePacket(frame_image, "test", "live", 1, 1.0,
                            datetime.now(timezone.utc), 1_000_000_000)
        raw = "Estou bem, você já viu como está nosso carro hoje?"
        candidate = Candidate(raw, .93, (20, 50, 100, 22), frame,
                              frame_image[50:72, 20:120].copy(), "0000000000000000", raw_text=raw)
        store = Store()
        with tempfile.TemporaryDirectory() as directory:
            processor = DialogueProcessor(store, "test", Path(directory),
                                          [Region.from_dict(config)], "pt", ocr=object())
            processor.trackers["Legenda geral"].active = Active(candidate, 1.0)
            draft = processor.trackers["Legenda geral"]._start(candidate, {})
            self.assertEqual(processor._save_start(draft, Source(frame)), "event-color")

        self.assertEqual(store.draft["character"], "Marihá")
        self.assertEqual(store.draft["processed_text"], raw)
        self.assertEqual(store.draft["original_text"], raw)
        self.assertEqual(store.draft["character_profile_id"], "mariha-id")
        self.assertIn("cor das letras", store.profile["notes"])

    def test_color_rules_from_legacy_config_remain_enabled_without_new_flag(self) -> None:
        rules = [{"name": "Mauricio", "color": "#1E28DC"}]
        config = validate_regions([{
            "x": .1, "y": .5, "width": .8, "height": .4,
            "character_detection": {
                "enabled": False,
                "color_rules": rules,
            },
        }])[0]
        self.assertTrue(config["character_detection"]["color_enabled"])

        disabled = validate_regions([{
            "x": .1, "y": .5, "width": .8, "height": .4,
            "character_detection": {
                "enabled": False, "color_enabled": False, "color_rules": rules,
            },
        }])[0]
        self.assertFalse(disabled["character_detection"]["color_enabled"])

    def test_live_source_keeps_user_selected_sampling_rate(self) -> None:
        class EmptyOcr:
            def open(self) -> None:
                pass

        class LiveSource:
            is_live = True
            sample_fps = 5.0
            last_source_time = 0.0
            frames_read = 0

            def iter_frames(self):
                return iter(())

            def close(self) -> None:
                pass

        source = LiveSource()
        processor = DialogueProcessor(None, "live-test", Path("."), [], "en", ocr=EmptyOcr(),
                                      settings={"detection": {"analysis_fps": 8}})
        processor.run(source)
        self.assertEqual(source.sample_fps, 5.0)

    def test_processor_skips_ocr_outside_lifetime_and_uses_moving_box(self) -> None:
        config = validate_regions([{
            "x": .1, "y": .1, "width": .3, "height": .2,
            "lifetime": {"enabled": True, "windows": [{"mode": "absolute", "start": 10, "end": 12}]},
            "motion": {"enabled": True, "keyframes": [
                {"mode": "absolute", "time": 10, "x": .2, "y": .2, "width": .4, "height": .3},
            ]},
        }])[0]

        class RecordingOcr:
            def __init__(self) -> None:
                self.shapes: list[tuple[int, ...]] = []

            def recognize(self, crop: np.ndarray) -> list:
                self.shapes.append(crop.shape)
                return []

        ocr = RecordingOcr()
        processor = DialogueProcessor(None, "roi-test", Path("."), [Region.from_dict(config)], "en", ocr=ocr)
        for at in (9.0, 10.0, 12.1):
            frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "segment", int(at * 30),
                                at, datetime.now(timezone.utc), int(at * 1_000_000_000))
            processor._inspect(frame, None)
        self.assertEqual(ocr.shapes, [(30, 80, 3)])

    def test_zero_periodic_ocr_skips_unchanged_roi_but_positive_period_retries(self) -> None:
        config = validate_regions([{"name": "dialogue", "x": .1, "y": .5, "width": .8, "height": .4}])[0]
        frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", 50,
                            5.0, datetime.now(timezone.utc), 5_000_000_000)

        class RecordingOcr:
            def __init__(self) -> None:
                self.calls = 0

            def recognize(self, _crop: np.ndarray) -> list:
                self.calls += 1
                return []

        live_ocr = RecordingOcr()
        live_processor = DialogueProcessor(
            None, "live-test", Path("."), [Region.from_dict(config)], "en", ocr=live_ocr,
            settings={"detection": {"periodic_ocr_seconds": 0}},
        )
        live_processor.visual.changed = lambda _key, _roi: False
        live_processor.last_ocr_at["dialogue"] = 0.0
        live_processor._inspect(frame, None)

        video_ocr = RecordingOcr()
        video_processor = DialogueProcessor(
            None, "video-test", Path("."), [Region.from_dict(config)], "en", ocr=video_ocr,
            settings={"detection": {"periodic_ocr_seconds": 1.25}},
        )
        video_processor.visual.changed = lambda _key, _roi: False
        video_processor.last_ocr_at["dialogue"] = 0.0
        video_processor._inspect(frame, None)

        self.assertEqual(live_ocr.calls, 0)
        self.assertEqual(video_ocr.calls, 1)

    def test_live_ocr_waits_for_a_stable_frame_during_subtitle_animation(self) -> None:
        config = validate_regions([{
            "name": "dialogue", "x": .1, "y": .5, "width": .8, "height": .4,
        }])[0]

        class RecordingOcr:
            def __init__(self) -> None:
                self.calls = 0

            def recognize(self, _crop: np.ndarray) -> list:
                self.calls += 1
                return []

        class LiveSource:
            is_live = True

        ocr = RecordingOcr()
        processor = DialogueProcessor(None, "live-stability-test", Path("."),
                                      [Region.from_dict(config)], "en", ocr=ocr,
                                      settings={"detection": {"periodic_ocr_seconds": 0}})
        changes = iter((True, True, False, True, False))
        processor.visual.changed = lambda _key, _roi: next(changes)
        source = LiveSource()

        for index in range(1, 4):
            frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", index,
                                index / 10, datetime.now(timezone.utc), index * 100_000_000)
            processor._inspect(frame, source)
            if index < 3:
                self.assertEqual(ocr.calls, 0)

        self.assertEqual(ocr.calls, 1)
        for index in range(4, 6):
            frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", index,
                                index / 10, datetime.now(timezone.utc), index * 100_000_000)
            processor._inspect(frame, source)
            self.assertEqual(ocr.calls, 1 if index == 4 else 2)
        self.assertEqual(ocr.calls, 2)

    def test_live_ocr_limits_attempts_during_long_motion_and_resets_after_stability(self) -> None:
        config = validate_regions([{
            "name": "dialogue", "x": .1, "y": .5, "width": .8, "height": .4,
        }])[0]

        class RecordingOcr:
            calls = 0

            def recognize(self, _crop: np.ndarray) -> list:
                self.calls += 1
                return []

        class LiveSource:
            is_live = True

        ocr = RecordingOcr()
        processor = DialogueProcessor(None, "live-motion-test", Path("."),
                                      [Region.from_dict(config)], "en", ocr=ocr,
                                      settings={"detection": {"periodic_ocr_seconds": 0}})
        source = LiveSource()
        index = 0

        def inspect(changed: bool) -> None:
            nonlocal index
            index += 1
            processor.visual.changed = lambda _key, _roi: changed
            frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "live", index,
                                index / 10, datetime.now(timezone.utc), index * 100_000_000)
            processor._inspect(frame, source)

        # One long transition can produce many different frames. Allow a
        # single early attempt after the bounded settle window, then suppress
        # OCR for the rest of this movement episode.
        for frame_in_episode in range(1, 41):
            inspect(changed=True)
            self.assertEqual(ocr.calls, 1 if frame_in_episode >= 3 else 0)

        # The first stable frame is checked once, even though the change
        # detector itself no longer reports a difference.
        inspect(changed=False)
        self.assertEqual(ocr.calls, 2)

        # Stability closes the previous episode. A later animation gets its
        # own one bounded attempt, followed by one stable-frame retry.
        for frame_in_episode in range(1, 41):
            inspect(changed=True)
            self.assertEqual(ocr.calls, 3 if frame_in_episode >= 3 else 2)
        inspect(changed=False)
        self.assertEqual(ocr.calls, 4)

    def test_speaker_ocr_is_saved_separately_with_original_crop(self) -> None:
        config = validate_regions([{
            "name": "dialogue", "x": .1, "y": .5, "width": .8, "height": .4,
            "speaker_enabled": True,
            "speaker_region": {"x": .1, "y": .1, "width": .3, "height": .12},
        }])[0]

        class Store:
            draft = None

            def add_event(self, session_id: str, draft: dict,
                          replace_scope: dict | None = None) -> tuple[str, bool]:
                self.draft = draft
                return "event-one", False

            def roi_characters(self, roi_id: str) -> list[dict]:
                return []

        class SpeakerOcr:
            def recognize(self, crop: np.ndarray) -> list[OcrLine]:
                return [OcrLine("MARA", .96, (0, 0, crop.shape[1], crop.shape[0]))]

        class Source:
            def __init__(self, frame: FramePacket) -> None:
                self.frame = frame

            def frame_near(self, source_time: float) -> FramePacket:
                return self.frame

        frame = FramePacket(np.zeros((100, 200, 3), np.uint8), "test", "segment", 30,
                            1.0, datetime.now(timezone.utc), 1_000_000_000)
        candidate = Candidate("Leave now.", .93, (20, 55, 100, 22), frame,
                              frame.image[55:77, 20:120].copy(), "0000000000000000")
        candidate.ocr_observations.append({"source_time": 1.0, "text": "Leave now.", "confidence": .93})
        store = Store()
        with tempfile.TemporaryDirectory() as directory:
            processor = DialogueProcessor(store, "test", Path(directory), [Region.from_dict(config)],
                                          "en", ocr=SpeakerOcr())
            tracker = processor.trackers["dialogue"]
            tracker.active = Active(candidate, 1.0)
            draft = tracker._start(candidate, {})
            self.assertEqual(processor._save_start(draft, Source(frame)), "event-one")
            self.assertEqual(store.draft["character"], "MARA")
            self.assertTrue(any(item.get("kind") == "speaker" for item in store.draft["ocr_observations"]))
            speaker_asset = next(item for item in store.draft["assets"] if item["kind"] == "speaker_crop_original")
            self.assertTrue((Path(directory) / speaker_asset["path"]).exists())


if __name__ == "__main__":
    unittest.main()
