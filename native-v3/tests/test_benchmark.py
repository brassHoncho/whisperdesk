import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
import wave
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parents[1] / "tools"))
import benchmark  # noqa: E402


class BenchmarkTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.audio = self.root / "clip.wav"
        with wave.open(str(self.audio), "wb") as wav:
            wav.setnchannels(1)
            wav.setsampwidth(2)
            wav.setframerate(16000)
            wav.writeframes(b"\0\0" * 160)

    def tearDown(self):
        self.temp.cleanup()

    def write_jsonl(self, name, records):
        path = self.root / name
        path.write_text("".join(json.dumps(item) + "\n" for item in records), encoding="utf-8")
        return path

    def record(self, ident="one", **overrides):
        item = {"id": ident, "audio_path": "clip.wav", "reference": "Hello, world!", "category": "short", "consent": True,
                "sha256": hashlib.sha256(self.audio.read_bytes()).hexdigest()}
        item.update(overrides)
        return item

    def test_valid_corpus(self):
        records, errors = benchmark.validate_corpus(self.write_jsonl("corpus.jsonl", [self.record()]))
        self.assertEqual(len(records), 1)
        self.assertEqual(errors, [])

    def test_duplicate_ids_bad_hash_and_format(self):
        bad = self.record(sha256="0" * 64)
        path = self.write_jsonl("corpus.jsonl", [bad, bad])
        _, errors = benchmark.validate_corpus(path)
        self.assertTrue(any("duplicate id" in error for error in errors))
        self.assertTrue(any("sha256 does not match" in error for error in errors))
        with wave.open(str(self.audio), "wb") as wav:
            wav.setnchannels(2); wav.setsampwidth(1); wav.setframerate(8000); wav.writeframes(b"\0" * 10)
        _, errors = benchmark.validate_corpus(self.write_jsonl("format.jsonl", [self.record(sha256=hashlib.sha256(self.audio.read_bytes()).hexdigest())]))
        self.assertTrue(any("16-kHz mono PCM16" in error for error in errors))

    def test_path_escape_and_false_consent(self):
        record = self.record(audio_path="../outside.wav", consent=False)
        _, errors = benchmark.validate_corpus(self.write_jsonl("corpus.jsonl", [record]))
        self.assertTrue(any("escapes corpus directory" in error for error in errors))
        self.assertTrue(any("consent must be true" in error for error in errors))

    def test_prediction_missing_unknown_and_nan_timing(self):
        corpus_path = self.write_jsonl("corpus.jsonl", [self.record(), self.record("two")])
        corpus, errors = benchmark.validate_corpus(corpus_path)
        self.assertFalse(errors)
        predictions, errors = benchmark.load_predictions(self.write_jsonl("predictions.jsonl", [{"id": "one", "text": "x", "elapsed_ms": float("nan")}, {"id": "bad", "text": "x", "elapsed_ms": 1}]), {x["id"] for x in corpus})
        self.assertIn("one", predictions)
        self.assertTrue(any("finite nonnegative" in error for error in errors))
        self.assertTrue(any("unknown prediction id" in error for error in errors))
        self.assertTrue(any("missing ids" in error for error in errors))

    def test_weighted_wer_and_hallucination(self):
        corpus = [self.record("short", reference="one two", category="short"), self.record("silence", reference="", category="silence")]
        predictions = {"short": {"text": "one three", "elapsed_ms": 10}, "silence": {"text": "phantom", "elapsed_ms": 20}}
        report = benchmark.score(corpus, predictions)
        self.assertEqual(report["total_reference_words"], 2)
        self.assertEqual(report["aggregate_wer"], 0.5)
        self.assertEqual(report["per_category"]["silence"]["wer"], None)
        self.assertEqual(report["hallucination_count"], 1)
        self.assertEqual(report["timing_ms"], {"median": 15.0, "p95": 19.5})

    def test_normalization_retains_contractions(self):
        self.assertEqual(benchmark._words("DON'T, café."), ["don't", "café"])
        self.assertEqual(benchmark._words("don't"), benchmark._words("don’t"))

    def test_score_cli_rejects_malformed_ids_without_traceback(self):
        script = Path(benchmark.__file__)
        for malformed in ({"audio_path": "clip.wav", "reference": "x", "category": "short", "consent": True,
                           "sha256": hashlib.sha256(self.audio.read_bytes()).hexdigest()},
                          {"id": 17, "audio_path": "clip.wav", "reference": "x", "category": "short", "consent": True,
                           "sha256": hashlib.sha256(self.audio.read_bytes()).hexdigest()}):
            corpus = self.write_jsonl("bad-corpus.jsonl", [malformed])
            result = subprocess.run([sys.executable, str(script), "score", str(corpus), str(self.root / "missing.jsonl"),
                                     "--output", str(self.root / "report.json")], capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("id must be a nonempty string", result.stderr)
            self.assertNotIn("Traceback", result.stderr)


if __name__ == "__main__":
    unittest.main()
