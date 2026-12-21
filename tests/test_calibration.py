from __future__ import annotations

import unittest
from pathlib import Path
from unittest.mock import patch

from Dupsync.app.settings import sanitize_settings
from Dupsync.ocr.calibration import calibrate_video


class CalibrationTests(unittest.TestCase):
    def test_uses_session_language_and_reports_progress_and_estimated_agreement(self) -> None:
        frames = [
            {"id": 1, "source_time": 12.0, "image": object(), "source_width": 1920, "source_height": 1080},
            {"id": 2, "source_time": 14.0, "image": object(), "source_width": 1920, "source_height": 1080},
            {"id": 3, "source_time": 16.0, "image": object(), "source_width": 1920, "source_height": 1080},
        ]
        analysis = {
            "samples": [
                {"id": frame["id"], "has_dialogue": True, "text": f"Fala {frame['id']}",
                 "roi": [0.1, 0.7, 0.8, 0.2]}
                for frame in frames
            ],
            "recommendation": {"contrast": 1.2, "min_confidence": 0.4},
            "notes": "Teste local.",
        }
        settings = sanitize_settings({"preprocess": {"contrast": 1.1}})
        current_region = {"x": 0.05, "y": 0.65, "width": 0.9, "height": 0.25, "enabled": True}
        reviewed_events = [
            {"review_status": "accepted", "start_time": 11.0, "end_time": 13.0,
             "processed_text": "Fala 1"},
            {"review_status": "corrected", "start_time": 13.5, "end_time": 15.0,
             "corrected_text": "Fala corrigida"},
        ]
        progress: list[tuple[int, str]] = []

        with patch("Dupsync.ocr.calibration._frames", return_value=frames), \
                patch("Dupsync.ocr.calibration._ask_vision", return_value=analysis) as ask_vision, \
                patch("Dupsync.ocr.calibration.OcrEngine") as ocr_engine, \
                patch("Dupsync.ocr.calibration._similarity_score", side_effect=[71.5, 88.2]):
            result = calibrate_video(
                path=Path("video.mp4"), start=12, duration=6, sample_count=3,
                model="gpt-vision-test", language="pt", regions=[current_region], settings=settings,
                key="test-key", progress=lambda percent, stage: progress.append((percent, stage)),
                reviewed_events=reviewed_events,
            )

        self.assertEqual(ask_vision.call_args.args[5], "pt")
        self.assertEqual(ask_vision.call_args.args[4]["preprocess"]["contrast"], 1.1)
        self.assertEqual(ocr_engine.return_value.open.call_count, 1)
        self.assertEqual(result["similarity"], {"current": 71.5, "suggested": 88.2})
        self.assertEqual(result["estimated_agreement_percent"], 88.2)
        self.assertEqual(result["reviewed_accuracy"]["exact_percent"], 50.0)
        self.assertEqual(result["reviewed_accuracy"]["correct"], 1)
        self.assertEqual(result["reviewed_accuracy"]["total"], 2)
        self.assertGreater(result["reviewed_accuracy"]["similarity_percent"], 0)
        self.assertIn("não é uma medida validada", result["agreement_method"])
        self.assertEqual(progress[0][0], 1)
        self.assertEqual(progress[-1][0], 99)
        self.assertIn("Organizando", progress[-1][1])


if __name__ == "__main__":
    unittest.main()
