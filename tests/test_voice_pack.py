import json
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import numpy as np

from Dupsync.integration import detect, voice_separation
from Dupsync.integration.voice_files import BACKUP_DIR, VoicePackService, _probe, _sha256


def _tone(path: Path, seconds: float, frequency: int, channels: int = 2) -> None:
    subprocess.run(["ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                    f"sine=frequency={frequency}:duration={seconds}:sample_rate=44100", "-ac", str(channels),
                    str(path)], check=True)


def _mean_db(path: Path, start: float, length: float) -> float:
    result = subprocess.run(["ffmpeg", "-hide_banner", "-nostats", "-ss", str(start), "-t", str(length), "-i", str(path),
                             "-af", "volumedetect", "-f", "null", "-"], capture_output=True, text=True)
    line = next(item for item in result.stderr.splitlines() if "mean_volume" in item)
    return float(line.split("mean_volume:")[1].split("dB")[0])


@unittest.skipUnless(shutil.which("ffmpeg") and shutil.which("ffprobe"), "ffmpeg required")
class VoicePackTests(unittest.TestCase):
    def setUp(self):
        self.temp = Path(tempfile.mkdtemp())
        self.game = self.temp / "Game"
        (self.game / "TRACKS" / "EN").mkdir(parents=True)
        self.original = self.game / "TRACKS" / "EN" / "CLIP01.OGG"
        _tone(self.original, 6, 440)
        self.take = self.temp / "take.wav"
        _tone(self.take, 1.0, 880, channels=1)
        self.service = VoicePackService(store=None, data_root=self.temp / "data")
        self.context = {
            "project": {"project_id": "p", "slug": "game", "name": "Game", "game_title": "Game", "dub_language": "pt-BR"},
            "profile": {"install_root": str(self.game), "engine": "Test", "language": "pt-BR"},
            "mix": {"mode": "manual", "balance": 100.0, "gain_percent": 100.0},
            "clips": [{"relative": "TRACKS/EN/CLIP01.OGG", "original": self.original, "cues": [
                {"occurrence_id": "o1", "take_id": "t1", "start_ms": 2000, "end_ms": 3000,
                 "take_path": self.take, "duration_ms": 1000, "text": "Olá"}]}],
        }

    def tearDown(self):
        shutil.rmtree(self.temp, ignore_errors=True)

    def _patched(self):
        return mock.patch.multiple(self.service, _context=lambda project_id: self.context,
                                   status=lambda project_id: {})

    def test_build_keeps_name_format_and_mutes_original_only_under_the_dub(self):
        with self._patched():
            result = self.service.build("p")
        rendered = Path(result["directory"]) / "arquivos" / "TRACKS" / "EN" / "CLIP01.OGG"
        self.assertTrue(rendered.is_file())
        self.assertTrue(Path(result["zip"]).is_file())
        info = _probe(rendered)
        self.assertEqual((info["sample_rate"], info["channels"]), (44100, 2))
        self.assertAlmostEqual(info["duration"], 6, delta=0.1)
        manifest = json.loads((Path(result["directory"]) / "manifest.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["files"][0]["original_sha256"], _sha256(self.original))
        for name in ("instalar.ps1", "restaurar.ps1", "Instalar dublagem.bat", "Restaurar originais.bat"):
            self.assertTrue((Path(result["directory"]) / name).is_file())
        # Outside the dubbed window the original stays as it was.
        self.assertAlmostEqual(_mean_db(rendered, 0.5, 1.0), _mean_db(self.original, 0.5, 1.0), delta=1.0)

    def test_auto_mode_keeps_original_after_the_last_dubbed_line(self):
        self.context["mix"]["mode"] = "auto"
        with self._patched():
            result = self.service.build("p")
        rendered = Path(result["directory"]) / "arquivos" / "TRACKS" / "EN" / "CLIP01.OGG"
        self.assertAlmostEqual(_mean_db(rendered, 4.5, 1.0), _mean_db(self.original, 4.5, 1.0), delta=1.0)

    def test_build_prepares_repository_with_only_the_newest_pack(self):
        packs = self.temp / "data" / "repositorio-dublagens" / "packs"
        packs.mkdir(parents=True)
        (packs / "game-pt-br-20200101-000000.zip").write_bytes(b"old")
        (packs / "game-pt-br-extra-20200101-000000.zip").write_bytes(b"other dub")
        with self._patched():
            result = self.service.build("p")
        catalog = json.loads((packs.parent / "catalog.json").read_text(encoding="utf-8"))
        self.assertEqual(catalog["format"], "dubsync-catalog/1")
        [dub] = catalog["dubs"]
        self.assertEqual((dub["id"], dub["version"], dub["game"]["folders"]), ("game-pt-br", result["pack_id"], ["Game"]))
        self.assertEqual(dub["sha256"], _sha256(packs.parent / dub["url"]))
        self.assertEqual(sorted(item.name for item in packs.iterdir()),
                         sorted([Path(dub["url"]).name, "game-pt-br-extra-20200101-000000.zip"]))

    def test_install_keeps_other_dubs_in_the_shared_state(self):
        state = self.game / BACKUP_DIR / "dubsync-instalado.json"
        state.parent.mkdir()
        state.write_text(json.dumps({"dubs": {"other": {"version": "1", "files": 1, "hashes": {}}}}), encoding="utf-8")
        with self._patched():
            pack = self.service.build("p")
            self.service.install("p")
        dubs = json.loads(state.read_text(encoding="utf-8"))["dubs"]
        self.assertEqual(dubs["game-pt-br"]["version"], pack["pack_id"])
        self.assertIn("other", dubs)

    def test_install_backs_up_and_restore_puts_original_back(self):
        original_hash = _sha256(self.original)
        with self._patched():
            self.service.build("p")
            installed = self.service.install("p")
            self.assertEqual(installed["installed"], 1)
            self.assertNotEqual(_sha256(self.original), original_hash)
            self.assertEqual(_sha256(self.game / BACKUP_DIR / "TRACKS" / "EN" / "CLIP01.OGG"), original_hash)
            # Installing twice keeps the first (true) original in the backup.
            self.service.install("p")
            self.assertEqual(_sha256(self.game / BACKUP_DIR / "TRACKS" / "EN" / "CLIP01.OGG"), original_hash)
            restored = self.service.restore("p")
        self.assertEqual(restored["restored"], 1)
        self.assertEqual(_sha256(self.original), original_hash)


@unittest.skipUnless(shutil.which("ffmpeg") and shutil.which("ffprobe"), "ffmpeg required")
class VoiceSeparationTests(unittest.TestCase):
    RATE = 44100

    def test_only_the_voice_is_removed(self):
        rng = np.random.default_rng(7)
        count = self.RATE * 12
        time = np.arange(count) / self.RATE
        bed = (0.05 * rng.standard_normal((count, 2)) + 0.05 * np.sin(2 * np.pi * 300 * time)[:, None]).astype(np.float32)

        def voice(base):
            tone = sum(np.sin(2 * np.pi * base * k * time) for k in range(1, 5)) * 0.08
            return (tone * ((time > 4) & (time < 8)))[:, None].astype(np.float32)

        original = bed + voice(211)
        versions = []
        for index, base in enumerate((157, 263, 337, 401)):
            other = (bed + voice(base)) * (0.7 + 0.1 * index)
            versions.append(np.concatenate([np.zeros((index * 500, 2), np.float32), other]))
        background, report = voice_separation.recover_background(original, versions)
        self.assertGreaterEqual(report["versions"], 3)
        inside = slice(5 * self.RATE, 7 * self.RATE)
        spectrum = lambda audio: np.abs(np.fft.rfft(audio[inside].mean(axis=1)))
        voice_bin, bed_bin = 211 * 2, 300 * 2
        self.assertLess(spectrum(background)[voice_bin], 0.1 * spectrum(original)[voice_bin])
        self.assertGreater(spectrum(background)[bed_bin], 0.85 * spectrum(original)[bed_bin])

    def test_unrelated_versions_are_not_used(self):
        rng = np.random.default_rng(1)
        noise = [rng.standard_normal((self.RATE * 2, 2)).astype(np.float32) for _ in range(5)]
        self.assertIsNone(voice_separation.recover_background(noise[0], noise[1:]))

    def test_finds_same_file_in_other_language_folders(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            for language in ("EN", "DE", "FR", "MUSIC"):
                (root / "TRACKS" / language).mkdir(parents=True)
                (root / "TRACKS" / language / "A.OGG").write_bytes(b"x")
            found = [item.as_posix() for item in voice_separation.sibling_versions("TRACKS/EN/A.OGG", root)]
        self.assertEqual(found, ["TRACKS/DE/A.OGG", "TRACKS/FR/A.OGG"])


class EngineDetectionTests(unittest.TestCase):
    def test_detects_unreal_and_unity_layouts(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "Game" / "Content" / "Paks").mkdir(parents=True)
            (root / "Game" / "Content" / "Paks" / "pakchunk0-WindowsNoEditor.pak").write_bytes(b"x")
            (root / "Game" / "Binaries" / "Win64").mkdir(parents=True)
            (root / "Game" / "Binaries" / "Win64" / "Game-Win64-Shipping.exe").write_bytes(b"MZ")
            self.assertIn("Unreal", detect.analyze_game(root, root / "Game" / "Binaries" / "Win64" / "Game-Win64-Shipping.exe")["engine"]["name"])
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "Game_Data" / "il2cpp_data").mkdir(parents=True)
            (root / "GameAssembly.dll").write_bytes(b"MZ")
            (root / "UnityPlayer.dll").write_bytes(b"MZ")
            (root / "Game.exe").write_bytes(b"MZ")
            self.assertIn("Unity", detect.analyze_game(root, root / "Game.exe")["engine"]["name"])


if __name__ == "__main__":
    unittest.main()
