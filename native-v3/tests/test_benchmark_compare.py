import hashlib
import json
import os
import subprocess
import sys
import tempfile
import unittest
import wave
from decimal import getcontext
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parents[1] / "tools"))
import benchmark_compare  # noqa: E402


class BenchmarkCompareTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def wav(self, name, seconds, marker=0):
        path = self.root / name
        frame_count = int(seconds * 16000)
        with wave.open(str(path), "wb") as wav:
            wav.setnchannels(1)
            wav.setsampwidth(2)
            wav.setframerate(16000)
            first = int(marker).to_bytes(2, "little", signed=True) if frame_count else b""
            wav.writeframes(first + b"\0\0" * max(0, frame_count - 1))
        return path

    def corpus(self, specs, name="corpus.jsonl"):
        rows = []
        for index, spec in enumerate(specs):
            ident, reference, category, seconds = spec
            audio = self.wav(f"clip-{index}.wav", seconds, index)
            rows.append({
                "id": ident,
                "audio_path": audio.name,
                "reference": reference,
                "category": category,
                "consent": True,
                "sha256": hashlib.sha256(audio.read_bytes()).hexdigest(),
            })
        path = self.root / name
        path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
        return path

    def metadata(self, corpus, **overrides):
        value = {
            "corpus_version": "synthetic-v1",
            "corpus_sha256": hashlib.sha256(corpus.read_bytes()).hexdigest(),
            "evaluation_split": "synthetic-test",
            "postprocessing_sha256": "1" * 64,
            "machine_id": "PRIVATE-MACHINE-SENTINEL",
            "hardware_tier": "synthetic-tier",
            "pacing": "sequential-cold",
            "model_sha256": "2" * 64,
            "runtime_sha256": "3" * 64,
            "quantization": "q8_0",
            "requested_backend": "cuda",
            "actual_backend": "cuda",
            "timing": {
                "definition": "annotated-speech-end-to-final-v1",
                "clock": "synthetic-monotonic",
                "resolution_ms": 0.0001,
            },
        }
        value.update(overrides)
        return value

    def write_run(self, name, corpus, predictions, metadata=None):
        path = self.root / name
        payload = {
            "schema_version": 1,
            "metadata": metadata or self.metadata(corpus),
            "predictions": predictions,
        }
        path.write_text(json.dumps(payload), encoding="utf-8")
        return path

    def write_run_with_number_tokens(self, name, corpus, timing_tokens, resolution_token="0.0001"):
        metadata = self.metadata(corpus)
        metadata["timing"]["resolution_ms"] = "__RESOLUTION__"
        predictions = [self.success(ident, ident, f"__TIMING_{index}__")
                       for index, (ident, _reference, _category, _seconds) in enumerate(timing_tokens)]
        payload = {"schema_version": 1, "metadata": metadata, "predictions": predictions}
        raw = json.dumps(payload).replace('"__RESOLUTION__"', resolution_token)
        for index, (_ident, token, _category, _seconds) in enumerate(timing_tokens):
            raw = raw.replace(f'"__TIMING_{index}__"', token)
        path = self.root / name
        path.write_text(raw, encoding="utf-8")
        return path

    def compare(self, corpus, baseline_predictions, candidate_predictions, baseline_metadata=None,
                candidate_metadata=None):
        baseline = self.write_run("baseline.json", corpus, baseline_predictions, baseline_metadata)
        candidate = self.write_run("candidate.json", corpus, candidate_predictions, candidate_metadata)
        return benchmark_compare.compare_files(corpus, baseline, candidate)

    @staticmethod
    def success(ident, text, timing=10):
        return {"id": ident, "status": "success", "text": text, "speech_end_to_final_ms": timing}

    def test_exact_and_just_outside_integer_error_thresholds(self):
        reference = " ".join(f"w{i}" for i in range(100))
        corpus = self.corpus([("s", reference, "short", 1), ("v", "one two three four five six seven eight nine ten", "vocabulary", 1)])
        base = [self.success("s", " ".join(["x"] * 100)), self.success("v", "x " * 10)]
        at_boundary = [self.success("s", " ".join(["x"] * 103)), self.success("v", "x " * 9 + "ten")]
        report = self.compare(corpus, base, at_boundary)
        self.assertEqual(report["criteria"]["ordinary_short_nonregression"]["status"], "pass")
        self.assertEqual(report["criteria"]["domain_improvement"]["status"], "pass")

        outside = [self.success("s", " ".join(["x"] * 104)), self.success("v", "x " * 10)]
        report = self.compare(corpus, base, outside)
        self.assertEqual(report["criteria"]["ordinary_short_nonregression"]["status"], "fail")
        self.assertEqual(report["criteria"]["domain_improvement"]["status"], "fail")

    def test_zero_and_empty_baselines_are_not_divided_or_invented(self):
        corpus = self.corpus([("s", "hello", "short", 1), ("v", "domain", "vocabulary", 1)])
        exact = [self.success("s", "hello"), self.success("v", "domain")]
        report = self.compare(corpus, exact, exact)
        self.assertEqual(report["criteria"]["ordinary_short_nonregression"]["status"], "pass")
        self.assertEqual(report["criteria"]["domain_improvement"]["status"], "unavailable")
        self.assertIn("baseline_errors_zero", report["criteria"]["domain_improvement"]["reasons"])

        empty = self.corpus([("s", "", "short", 1)], "empty.jsonl")
        report = self.compare(empty, [self.success("s", "")], [self.success("s", "")])
        self.assertEqual(report["criteria"]["ordinary_short_nonregression"]["status"], "unavailable")
        self.assertIn("empty_reference_population", report["criteria"]["ordinary_short_nonregression"]["reasons"])

    def test_domain_gate_uses_pooled_word_errors_not_mean_category_wer(self):
        vocab_ref = " ".join(f"v{i}" for i in range(100))
        corpus = self.corpus([("v", vocab_ref, "vocabulary", 1), ("t", "term", "technical", 1)])
        baseline = [self.success("v", " ".join(["bad"] * 10 + [f"v{i}" for i in range(10, 100)])), self.success("t", "bad")]
        candidate = [self.success("v", " ".join(["bad"] * 10 + [f"v{i}" for i in range(10, 100)])), self.success("t", "term")]
        report = self.compare(corpus, baseline, candidate)
        criterion = report["criteria"]["domain_improvement"]
        self.assertEqual((criterion["reference_words"], criterion["baseline_errors"], criterion["candidate_errors"]), (101, 11, 10))
        self.assertEqual(criterion["status"], "fail")
        self.assertEqual(report["runs"]["baseline"]["per_category"]["vocabulary"]["reference_words"], 100)
        self.assertEqual(report["runs"]["baseline"]["per_category"]["technical"]["reference_words"], 1)

    def test_missing_and_failure_rows_make_only_affected_population_unavailable(self):
        corpus = self.corpus([("s", "short", "short", 1), ("v", "vocab", "vocabulary", 1)])
        baseline = [self.success("v", "wrong")]
        candidate = [self.success("s", "short"), self.success("v", "vocab")]
        report = self.compare(corpus, baseline, candidate)
        ordinary = report["criteria"]["ordinary_short_nonregression"]
        self.assertEqual(ordinary["status"], "unavailable")
        self.assertEqual(ordinary["baseline_availability"], {"success": 0, "failure": 0, "missing": 1})
        self.assertFalse(report["runs"]["baseline"]["weighted_wer"]["gate_eligible"])
        self.assertFalse(report["runs"]["baseline"]["per_category"]["short"]["gate_eligible"])

        baseline = [{"id": "s", "status": "failure", "text": None, "speech_end_to_final_ms": None}, self.success("v", "wrong")]
        report = self.compare(corpus, baseline, candidate)
        self.assertIn("failed_predictions", report["criteria"]["ordinary_short_nonregression"]["reasons"])

    def test_required_metadata_mismatches_make_paired_accuracy_unavailable(self):
        corpus = self.corpus([("s", "one", "short", 1)])
        prediction = [self.success("s", "one")]
        cases = {
            "corpus_version": "other",
            "corpus_sha256": "a" * 64,
            "evaluation_split": "other",
            "postprocessing_sha256": "b" * 64,
            "machine_id": "other-private-machine",
            "hardware_tier": "other-tier",
            "pacing": "other-pacing",
        }
        for field, different in cases.items():
            with self.subTest(field=field):
                report = self.compare(corpus, prediction, prediction, self.metadata(corpus), self.metadata(corpus, **{field: different}))
                criterion = report["criteria"]["ordinary_short_nonregression"]
                self.assertEqual(criterion["status"], "unavailable")
                self.assertIn(f"metadata_mismatch:{field}", criterion["reasons"])

        wrong_actual = self.metadata(corpus, corpus_sha256="f" * 64)
        report = self.compare(corpus, prediction, prediction, wrong_actual, wrong_actual)
        self.assertIn("corpus_sha256_mismatch_actual", report["criteria"]["ordinary_short_nonregression"]["reasons"])

    def test_latency_uses_all_speech_rows_with_exact_decimal_percentiles_and_boundaries(self):
        corpus = self.corpus([("a", "one", "short", 1), ("b", "two", "technical", 1), ("z", "", "silence", 1)])
        baseline = [self.success("a", "one", 0.1), self.success("b", "two", 0.2), self.success("z", "", 999)]
        candidate = [self.success("a", "one", 0.07), self.success("b", "two", 0.14), self.success("z", "", 1)]
        report = self.compare(corpus, baseline, candidate)
        latency = report["criteria"]["latency_improvement"]
        self.assertEqual(latency["status"], "pass")
        self.assertEqual(latency["sample_count"], 2)
        self.assertEqual(latency["baseline_timing_ms"], {"median": "0.15", "p95": "0.195"})
        self.assertEqual(latency["candidate_timing_ms"], {"median": "0.105", "p95": "0.1365"})

        outside = [self.success("a", "one", 70.0001), self.success("b", "two", 70.0001), self.success("z", "", 0)]
        base_100 = [self.success("a", "one", 100), self.success("b", "two", 100), self.success("z", "", 0)]
        report = self.compare(corpus, base_100, outside)
        self.assertEqual(report["criteria"]["latency_improvement"]["status"], "fail")

    def test_high_precision_latency_is_exact_under_changed_ambient_context(self):
        corpus = self.corpus([("a", "a", "short", 1), ("b", "b", "technical", 1)])
        low = 123456789012345678901234567890123456789
        high = low + 2
        exact_median = low + 1
        exact_candidate = exact_median * 7 // 10
        baseline = self.write_run("baseline-precision.json", corpus, [self.success("a", "a", low), self.success("b", "b", high)])
        candidate = self.write_run("candidate-precision.json", corpus, [self.success("a", "a", exact_candidate), self.success("b", "b", exact_candidate)])
        old_precision = getcontext().prec
        try:
            getcontext().prec = 6
            report = benchmark_compare.compare_files(corpus, baseline, candidate)
            self.assertEqual(report["criteria"]["latency_improvement"]["status"], "pass")
            self.assertEqual(report["criteria"]["latency_improvement"]["baseline_timing_ms"]["median"], str(exact_median))
            self.assertEqual(report["criteria"]["latency_improvement"]["candidate_timing_ms"]["median"], str(exact_candidate))

            outside = self.write_run("candidate-outside-precision.json", corpus,
                                     [self.success("a", "a", exact_candidate + 1), self.success("b", "b", exact_candidate + 1)])
            report = benchmark_compare.compare_files(corpus, baseline, outside)
            self.assertEqual(report["criteria"]["latency_improvement"]["status"], "fail")
        finally:
            getcontext().prec = old_precision

    def test_timing_numeric_domain_accepts_inclusive_bounds_and_rejects_outside(self):
        specs = [("a", "a", "short", 1), ("b", "b", "technical", 1), ("c", "c", "command", 1)]
        corpus = self.corpus(specs)
        admitted = [("a", "9" * 128, "short", 1), ("b", "1e1000", "technical", 1),
                    ("c", "1e-1000", "command", 1)]
        baseline = self.write_run_with_number_tokens("baseline-domain.json", corpus, admitted, "1e-1000")
        candidate = self.write_run_with_number_tokens("candidate-domain.json", corpus, admitted, "1e1000")
        report = benchmark_compare.compare_files(corpus, baseline, candidate)
        self.assertEqual(report["criteria"]["latency_improvement"]["sample_count"], 3)

        for index, rejected in enumerate(("9" * 129, "1e1001", "1e-1001")):
            rows = [("a", rejected, "short", 1), ("b", "1", "technical", 1), ("c", "1", "command", 1)]
            malformed = self.write_run_with_number_tokens(f"rejected-domain-{index}.json", corpus, rows)
            with self.subTest(value=index):
                with self.assertRaises(benchmark_compare.ComparisonInputError) as caught:
                    benchmark_compare.compare_files(corpus, malformed, baseline)
                self.assertIn("timing_numeric_domain_invalid", caught.exception.reasons)

        bad_resolution = self.write_run_with_number_tokens("rejected-resolution.json", corpus, admitted, "1e-1001")
        with self.assertRaises(benchmark_compare.ComparisonInputError) as caught:
            benchmark_compare.compare_files(corpus, bad_resolution, baseline)
        self.assertIn("timing_numeric_domain_invalid", caught.exception.reasons)

    def test_mixed_present_and_missing_timing_has_no_clipped_percentiles(self):
        corpus = self.corpus([("a", "one", "short", 1), ("b", "two", "technical", 1)])
        baseline = [self.success("a", "one", 10), self.success("b", "two", None)]
        candidate = [self.success("a", "one", 7), self.success("b", "two", 8)]
        report = self.compare(corpus, baseline, candidate)
        latency = report["criteria"]["latency_improvement"]
        self.assertEqual(latency["sample_count"], 2)
        self.assertEqual(latency["status"], "unavailable")
        self.assertEqual(latency["baseline_timing_ms"], {"median": None, "p95": None})
        self.assertEqual(latency["candidate_timing_ms"], {"median": None, "p95": None})

    def test_latency_unavailable_for_unknown_backend_timing_or_incomplete_speech_rows(self):
        corpus = self.corpus([("s", "speech", "short", 1)])
        prediction = [self.success("s", "speech", None)]
        metadata = self.metadata(corpus, actual_backend=None, timing=None)
        report = self.compare(corpus, prediction, prediction, metadata, metadata)
        latency = report["criteria"]["latency_improvement"]
        self.assertEqual(latency["status"], "unavailable")
        self.assertIn("actual_backend_unknown", latency["reasons"])
        self.assertIn("timing_metadata_missing", latency["reasons"])
        self.assertEqual(report["criteria"]["ordinary_short_nonregression"]["status"], "pass")

        base_meta = self.metadata(corpus)
        candidate_meta = self.metadata(corpus, timing={"definition": "annotated-speech-end-to-final-v1", "clock": "different", "resolution_ms": 0.0001})
        report = self.compare(corpus, [self.success("s", "speech")], [self.success("s", "speech")], base_meta, candidate_meta)
        self.assertIn("timing_metadata_mismatch", report["criteria"]["latency_improvement"]["reasons"])

    def test_conservative_or_pass_fail_and_unavailable(self):
        self.assertEqual(benchmark_compare.combine_improvements("pass", "unavailable")["status"], "pass")
        self.assertEqual(benchmark_compare.combine_improvements("fail", "fail")["status"], "fail")
        result = benchmark_compare.combine_improvements("fail", "unavailable")
        self.assertEqual(result["status"], "unavailable")
        self.assertEqual(result["reasons"], ["domain_failed_latency_unavailable"])

    def test_no_speech_gate_requires_identical_positive_exposure_and_complete_successes(self):
        corpus = self.corpus([("silence", "", "silence", 1)])
        report = self.compare(corpus, [self.success("silence", "ghost")], [self.success("silence", "")])
        gate = report["criteria"]["no_speech_nonregression"]
        self.assertEqual(gate["status"], "pass")
        self.assertEqual(gate["exposure_seconds"], "1")
        self.assertEqual((gate["baseline_evaluated"], gate["candidate_evaluated"]), (1, 1))
        self.assertEqual((gate["baseline_hallucinations"], gate["candidate_hallucinations"]), (1, 0))

        failure = [{"id": "silence", "status": "failure", "text": None, "speech_end_to_final_ms": None}]
        report = self.compare(corpus, failure, [self.success("silence", "")])
        self.assertEqual(report["criteria"]["no_speech_nonregression"]["status"], "unavailable")
        self.assertEqual(report["criteria"]["no_speech_nonregression"]["baseline_availability"]["failure"], 1)

        invalid = self.corpus([("silence", "spoken", "silence", 1)], "invalid-silence.jsonl")
        report = self.compare(invalid, [self.success("silence", "spoken")], [self.success("silence", "spoken")])
        self.assertIn("nonempty_silence_reference", report["criteria"]["no_speech_nonregression"]["reasons"])

    def test_normalized_cer_unicode_apostrophes_and_empty_denominator(self):
        corpus = self.corpus([("speech", "DON’T café", "short", 1), ("silence", "", "silence", 1)])
        report = self.compare(corpus, [self.success("speech", "don't cafe"), self.success("silence", "")],
                              [self.success("speech", "don't café"), self.success("silence", "")])
        baseline = report["runs"]["baseline"]
        self.assertEqual(baseline["normalized_cer"], {"reference_characters": 10, "errors": 1, "rate": "0.1", "gate_eligible": True})
        self.assertIsNone(baseline["per_category"]["silence"]["normalized_cer"]["rate"])

    def test_corpus_diagnostics_counts_duplicate_hashes_and_duration_bounds(self):
        specs = [
            ("short-low", "x", "short", 0.5), ("short-high", "x", "short", 10),
            ("short-under", "x", "short", 0.49), ("short-over", "x", "short", 10.01),
            ("long-low", "x", "long", 30), ("long-high", "x", "long", 300),
            ("long-under", "x", "long", 29.99), ("long-over", "x", "long", 300.01),
        ]
        corpus = self.corpus(specs)
        # Force one exact duplicate audio digest without exposing paths in the report.
        rows = [json.loads(line) for line in corpus.read_text(encoding="utf-8").splitlines()]
        duplicate = self.root / rows[1]["audio_path"]
        duplicate.write_bytes((self.root / rows[0]["audio_path"]).read_bytes())
        rows[1]["sha256"] = rows[0]["sha256"]
        corpus.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
        predictions = [self.success(row["id"], "x") for row in rows]
        report = self.compare(corpus, predictions, predictions)
        diag = report["corpus_diagnostics"]
        self.assertEqual(diag["record_count"], 8)
        self.assertEqual(diag["category_counts"]["short"], 4)
        self.assertEqual(diag["minimums"]["short"], 150)
        self.assertEqual(diag["duplicate_audio_hashes"], {"group_count": 1, "record_count": 2})
        self.assertEqual(diag["duration_bounds"]["short"], {"minimum_seconds": "0.5", "maximum_seconds": "10", "below_minimum_count": 1, "above_maximum_count": 1})
        self.assertEqual(diag["duration_bounds"]["long"], {"minimum_seconds": "30", "maximum_seconds": "300", "below_minimum_count": 1, "above_maximum_count": 1})
        self.assertFalse(diag["coverage_sufficient"])
        self.assertEqual(diag["adequacy"], "not_independently_verified")

    def test_malformed_versioned_inputs_have_finite_private_diagnostics(self):
        corpus = self.corpus([("SECRET-ID", "PRIVATE REFERENCE", "short", 1)])
        cases = [
            '{"schema_version":1,"schema_version":1,"metadata":{},"predictions":[]}',
            '{"schema_version":1,"metadata":{},"predictions":[{"id":"SECRET-ID","status":"success","text":"x","speech_end_to_final_ms":NaN}]}',
            '{"schema_version":1,"metadata":{},"predictions":[17]}',
        ]
        for index, raw in enumerate(cases):
            path = self.root / f"bad-{index}.json"
            path.write_text(raw, encoding="utf-8")
            good = self.write_run(f"good-{index}.json", corpus, [self.success("SECRET-ID", "PRIVATE HYPOTHESIS")])
            with self.subTest(index=index), self.assertRaises(benchmark_compare.ComparisonInputError) as caught:
                benchmark_compare.compare_files(corpus, path, good)
            diagnostic = "\n".join(caught.exception.reasons)
            self.assertNotIn("SECRET-ID", diagnostic)
            self.assertNotIn("PRIVATE", diagnostic)
            self.assertLessEqual(len(caught.exception.reasons), 20)

    def test_cli_maps_deep_and_extreme_run_and_corpus_inputs_to_private_diagnostics(self):
        corpus = self.corpus([("SECRET-ID", "PRIVATE-TEXT", "short", 1)])
        good = self.write_run("good-safe.json", corpus, [self.success("SECRET-ID", "PRIVATE-TEXT")])
        script = Path(benchmark_compare.__file__).with_name("benchmark.py")
        source_root = str(Path(benchmark_compare.__file__).parents[2])

        deep_run = self.root / "PRIVATE-DEEP-RUN.json"
        deep_run.write_text("[" * 2000 + "0" + "]" * 2000, encoding="utf-8")
        extreme_run = self.root / "PRIVATE-EXTREME-RUN.json"
        raw_run = good.read_text(encoding="utf-8").replace('"speech_end_to_final_ms": 10',
                                                           '"speech_end_to_final_ms": 1e999999999999999999999')
        extreme_run.write_text(raw_run, encoding="utf-8")

        deep_corpus = self.root / "PRIVATE-DEEP-CORPUS.jsonl"
        deep_corpus.write_text("[" * 2000 + "0" + "]" * 2000 + "\n", encoding="utf-8")
        extreme_corpus = self.root / "PRIVATE-EXTREME-CORPUS.jsonl"
        corpus_row = json.loads(corpus.read_text(encoding="utf-8"))
        corpus_row["reference"] = "__EXTREME__"
        extreme_corpus.write_text(json.dumps(corpus_row).replace('"__EXTREME__"', "1e999999999999999999999") + "\n", encoding="utf-8")

        cases = [
            (corpus, deep_run, good, "input_nesting_too_deep"),
            (corpus, extreme_run, good, "input_invalid_json"),
            (deep_corpus, good, good, "corpus_nesting_too_deep"),
            (extreme_corpus, good, good, "corpus_invalid_json"),
        ]
        for index, (case_corpus, baseline, candidate, expected_reason) in enumerate(cases):
            with self.subTest(case=index):
                result = subprocess.run(
                    [sys.executable, str(script), "compare", str(case_corpus), str(baseline), str(candidate),
                     "--output", str(self.root / f"safe-{index}.json")],
                    capture_output=True, text=True, timeout=10,
                )
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(f"compare: {expected_reason}", result.stderr)
                self.assertNotIn("Traceback", result.stderr)
                self.assertNotIn(source_root, result.stderr)
                self.assertNotIn("SECRET-ID", result.stderr)
                self.assertNotIn("PRIVATE-TEXT", result.stderr)

    def test_duplicate_unknown_and_unknown_fields_are_rejected_without_values(self):
        corpus = self.corpus([("SECRET-ID", "reference", "short", 1)])
        malformed = [
            self.success("SECRET-ID", "first"),
            self.success("SECRET-ID", "second"),
            self.success("UNKNOWN-PRIVATE-ID", "text"),
        ]
        malformed[0]["elapsed_ms"] = 1
        path = self.write_run("bad.json", corpus, malformed)
        good = self.write_run("good.json", corpus, [self.success("SECRET-ID", "ok")])
        with self.assertRaises(benchmark_compare.ComparisonInputError) as caught:
            benchmark_compare.compare_files(corpus, path, good)
        diagnostic = "\n".join(caught.exception.reasons)
        self.assertIn("prediction_unknown_fields", diagnostic)
        self.assertIn("duplicate_prediction_id", diagnostic)
        self.assertIn("unknown_prediction_id", diagnostic)
        self.assertNotIn("UNKNOWN-PRIVATE-ID", diagnostic)

    def test_schema_version_must_be_the_integer_one(self):
        corpus = self.corpus([("one", "one", "short", 1)])
        payload = {
            "schema_version": 1.0,
            "metadata": self.metadata(corpus),
            "predictions": [self.success("one", "one")],
        }
        malformed = self.root / "float-version.json"
        malformed.write_text(json.dumps(payload), encoding="utf-8")
        good = self.write_run("good-version.json", corpus, [self.success("one", "one")])
        with self.assertRaises(benchmark_compare.ComparisonInputError) as caught:
            benchmark_compare.compare_files(corpus, malformed, good)
        self.assertIn("schema_version_invalid", caught.exception.reasons)

    def test_aggregate_report_omits_identifiers_paths_text_and_backend_names(self):
        corpus = self.corpus([("SECRET-ID", "PRIVATE REFERENCE SENTINEL", "short", 1)])
        base_meta = self.metadata(corpus, actual_backend="SECRET-BASE-BACKEND")
        cand_meta = self.metadata(corpus, actual_backend="SECRET-CAND-BACKEND", model_sha256="4" * 64)
        report = self.compare(corpus, [self.success("SECRET-ID", "PRIVATE BASE TEXT")],
                              [self.success("SECRET-ID", "PRIVATE CAND TEXT")], base_meta, cand_meta)
        encoded = json.dumps(report)
        for sentinel in ("SECRET-ID", "PRIVATE", "clip-0.wav", "SECRET-BASE-BACKEND", "SECRET-CAND-BACKEND"):
            self.assertNotIn(sentinel, encoded)
        self.assertTrue(report["comparison_variables"]["actual_backend_differs"])
        self.assertEqual(report["release_gate_status"], "not_evaluated")
        self.assertEqual(report["measurement_provenance"], "supplied_not_independently_verified")

    def test_cli_refuses_collisions_and_existing_output_without_truncation(self):
        corpus = self.corpus([("one", "one", "short", 1)])
        baseline = self.write_run("baseline.json", corpus, [self.success("one", "one")])
        candidate = self.write_run("candidate.json", corpus, [self.success("one", "one")])
        script = Path(benchmark_compare.__file__).with_name("benchmark.py")
        before = baseline.read_bytes()
        collision = subprocess.run(
            [sys.executable, str(script), "compare", str(corpus), str(baseline), str(candidate), "--output", str(baseline)],
            capture_output=True, text=True, timeout=10,
        )
        self.assertNotEqual(collision.returncode, 0)
        self.assertEqual(baseline.read_bytes(), before)
        self.assertNotIn("Traceback", collision.stderr)

        output = self.root / "report.json"
        output.write_text("DO NOT OVERWRITE", encoding="utf-8")
        existing = subprocess.run(
            [sys.executable, str(script), "compare", str(corpus), str(baseline), str(candidate), "--output", str(output)],
            capture_output=True, text=True, timeout=10,
        )
        self.assertNotEqual(existing.returncode, 0)
        self.assertEqual(output.read_text(encoding="utf-8"), "DO NOT OVERWRITE")

        fresh = self.root / "PRIVATE-OUTPUT-PATH.json"
        success = subprocess.run(
            [sys.executable, str(script), "compare", str(corpus), str(baseline), str(candidate), "--output", str(fresh)],
            capture_output=True, text=True, timeout=10,
        )
        self.assertEqual(success.returncode, 0)
        self.assertNotIn(str(fresh), success.stdout)
        self.assertEqual(success.stdout.strip(), "wrote comparison report")


if __name__ == "__main__":
    unittest.main()
