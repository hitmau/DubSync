from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from Dupsync.capture.runtime_capture import RuntimeCaptureJob


class RuntimeCaptureDiagnosticsTests(unittest.TestCase):
    def make_job(self, session_dir: Path) -> RuntimeCaptureJob:
        return RuntimeCaptureJob(
            store=object(), project_id="project", session_id="session-123", hwnd=1,
            regions=[], language="pt", session_dir=session_dir, settings={},
        )

    def read_records(self, session_dir: Path) -> list[dict]:
        path = session_dir / "runtime-diagnostics.jsonl"
        return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]

    def test_records_are_appended_as_structured_jsonl(self):
        with tempfile.TemporaryDirectory() as temporary:
            session_dir = Path(temporary) / "session"
            job = self.make_job(session_dir)

            job._log_diagnostic("session_started", capture_backend="legacy", analysis_fps=8)
            job._log_diagnostic("session_resumed")

            records = self.read_records(session_dir)
        self.assertEqual([item["event"] for item in records], ["session_started", "session_resumed"])
        self.assertEqual(records[0]["session_id"], "session-123")
        self.assertEqual(records[0]["analysis_fps"], 8)
        self.assertTrue(records[0]["timestamp"].endswith("+00:00"))

    def test_roi_update_logs_only_aggregate_metadata(self):
        with tempfile.TemporaryDirectory() as temporary:
            session_dir = Path(temporary) / "session"
            job = self.make_job(session_dir)

            job.log_roi_update([{
                "name": "sensitive roi label", "enabled": True,
                "character_detection": {"color_rules": [{"name": "private character"}]},
            }, {"name": "second", "enabled": False}])

            record = self.read_records(session_dir)[0]
        self.assertEqual(record["event"], "roi_updated")
        self.assertEqual(record["revision"], 1)
        self.assertEqual(record["roi_count"], 2)
        self.assertEqual(record["enabled_roi_count"], 1)
        serialized = json.dumps(record, ensure_ascii=False)
        self.assertNotIn("sensitive roi label", serialized)
        self.assertNotIn("private character", serialized)

    def test_processor_exceptions_record_type_but_not_free_form_text(self):
        with tempfile.TemporaryDirectory() as temporary:
            session_dir = Path(temporary) / "session"
            job = self.make_job(session_dir)
            job.processor = SimpleNamespace(errors=[
                "OCR em ROI com dois pontos: @ 23.000s: ValueError: PRIVATE DIALOGUE and secret=abc123"
            ])

            # The processor reports its exception class separately from its
            # free-form error string, which may contain recognized text.
            job._log_processor_errors("Falha: ValueError")

            record = self.read_records(session_dir)[0]
        self.assertEqual(record["event"], "processing_exception")
        self.assertEqual(record["stage"], "dialogue_processor")
        self.assertEqual(record["exception_type"], "ValueError")
        self.assertEqual(record["error_index"], 1)
        serialized = json.dumps(record, ensure_ascii=False)
        self.assertNotIn("PRIVATE DIALOGUE", serialized)
        self.assertNotIn("abc123", serialized)

    def test_processing_summary_contains_ocr_and_detection_timing_aggregates(self):
        with tempfile.TemporaryDirectory() as temporary:
            session_dir = Path(temporary) / "session"
            job = self.make_job(session_dir)
            job.processor = SimpleNamespace(
                errors=[], analysis_count=25, ocr_calls=4, ocr_failures=1,
                events_created=2, detection_ms_count=10, detection_ms_total=40.0,
                ocr_ms_count=4, ocr_ms_total=100.0,
            )

            job._log_processing_summary("failed")

            record = self.read_records(session_dir)[0]
        self.assertEqual(record["event"], "processing_summary")
        self.assertEqual(record["state"], "failed")
        self.assertEqual(record["frames_analyzed"], 25)
        self.assertEqual(record["ocr_failures"], 1)
        self.assertEqual(record["detection_ms_avg"], 4.0)
        self.assertEqual(record["ocr_ms_avg"], 25.0)

    def test_unwritable_diagnostics_path_does_not_raise(self):
        with tempfile.TemporaryDirectory() as temporary:
            parent_file = Path(temporary) / "not-a-directory"
            parent_file.write_text("occupied", encoding="utf-8")
            job = self.make_job(parent_file / "session")

            job._log_diagnostic("session_started")
            job.log_roi_update([{"enabled": True}])
            job._log_processing_summary("complete")


if __name__ == "__main__":
    unittest.main()
