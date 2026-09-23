"""Synthetic contract tests for the annotation-aware offline ASR metrics."""

from __future__ import annotations

import hashlib
import builtins
import contextlib
import copy
import io
import itertools
import json
import os
import subprocess
import sys
import tempfile
import unittest
from decimal import localcontext
from fractions import Fraction
from unittest import mock
from pathlib import Path


TOOLS = Path(__file__).parents[1] / "tools"
sys.path.insert(0, str(TOOLS))

import benchmark_annotations  # noqa: E402


class AnnotatedQualityTests(unittest.TestCase):
    def setUp(self) -> None:
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def write_json(self, name: str, value: object) -> Path:
        path = self.root / name
        path.write_text(json.dumps(value, ensure_ascii=False), encoding="utf-8")
        return path

    def corpus(self, rows: list[tuple[str, str, str]]) -> Path:
        path = self.root / "corpus.jsonl"
        lines = [json.dumps({"id": ident, "audio_path": "missing.wav", "reference": reference,
                             "category": category, "consent": True, "sha256": "a" * 64}, ensure_ascii=False)
                 for ident, reference, category in rows]
        path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        return path

    def write_run(self, name: str, corpus: Path, texts: dict[str, str], postprocessing: str = "b" * 64) -> Path:
        digest = hashlib.sha256(corpus.read_bytes()).hexdigest()
        metadata = {
            "corpus_version": "v1", "corpus_sha256": digest, "evaluation_split": "heldout",
            "postprocessing_sha256": postprocessing, "machine_id": "machine", "hardware_tier": "tier",
            "pacing": "file", "model_sha256": "c" * 64, "runtime_sha256": "d" * 64,
            "quantization": "q", "requested_backend": "local", "actual_backend": None, "timing": None,
        }
        predictions = [{"id": ident, "status": "success", "text": text,
                        "speech_end_to_final_ms": None} for ident, text in texts.items()]
        return self.write_json(name,
                               {"schema_version": 1, "metadata": metadata, "predictions": predictions})

    def annotations(self, corpus: Path, items: list[object]) -> Path:
        return self.write_json("annotations.json", {
            "schema_version": 1, "algorithm": "annotated-orthography-v1",
            "unicode_version": benchmark_annotations.UNICODE_VERSION,
            "corpus_sha256": hashlib.sha256(corpus.read_bytes()).hexdigest(),
            "annotation_version": "v1", "evaluation_split": "heldout", "items": items,
        })

    def item(self, reference, ident="one", terms=None, **changes):
        value = {"id": ident, "reference_sha256": hashlib.sha256(reference.encode()).hexdigest(),
                 "terms_reviewed": True, "terms": terms or [], "punctuation_scope": "all",
                 "punctuation_reviewed": True, "case_scope": "all", "case_reviewed": True}
        value.update(changes)
        return value

    def term(self, start, end, ident="term", classes=None):
        return {"occurrence_id": ident, "term_id": ident, "classes": classes or ["proper_noun"],
                "start_atom": start, "end_atom": end}

    def fixture(self, reference="Hello, world.", before="hello world!", after="Hello, world.", terms=None):
        corpus = self.corpus([("one", reference, "punctuation")])
        annotation = self.annotations(corpus, [self.item(reference, terms=terms)])
        first = self.write_run("before.json", corpus, {"one": before})
        last = self.write_run("after.json", corpus, {"one": after})
        return corpus, first, last, annotation

    def mutate(self, path, change):
        value = json.loads(path.read_text(encoding="utf-8-sig"))
        change(value)
        path.write_text(json.dumps(value), encoding="utf-8")

    def evidence(self, paths, operations=None, status="applied"):
        corpus, first, last, annotation = paths
        self.mutate(last, lambda v: v["metadata"].update(postprocessing_sha256="e" * 64))
        prior = json.loads(first.read_text(encoding="utf-8"))["predictions"][0]["text"]
        final = json.loads(last.read_text(encoding="utf-8"))["predictions"][0]["text"]
        return self.write_json("edits.json", {
            "schema_version": 1, "algorithm": "edit-evidence-v1", "stage": "grammar_edit",
            "before_run_sha256": hashlib.sha256(first.read_bytes()).hexdigest(),
            "after_run_sha256": hashlib.sha256(last.read_bytes()).hexdigest(),
            "corpus_sha256": hashlib.sha256(corpus.read_bytes()).hexdigest(),
            "annotations_sha256": hashlib.sha256(annotation.read_bytes()).hexdigest(),
            "editor_id": "PRIVATE-EDITOR", "editor_policy_sha256": "e" * 64,
            "items": [{"id": "one", "status": status,
                       "before_text_sha256": hashlib.sha256(prior.encode()).hexdigest(),
                       "after_text_sha256": hashlib.sha256(final.encode()).hexdigest(),
                       "edits": operations if operations is not None else [
                           {"start": 0, "end": 1, "replacement": "H"},
                           {"start": 5, "end": 5, "replacement": ","},
                           {"start": 11, "end": 12, "replacement": "."}]}]})

    def test_public_unicode_term_and_case_vectors(self):
        vectors = [("New York", "New big York", 2, 1, "0"), ("C++", "C#", 3, 1, "0"),
                   ("José", "Jose\u0301", 1, 0, "0"), ("José", "Jose", 1, 1, None),
                   ("O’Neil", "O'Neil", 1, 0, "0"), ("Ada", "ADA", 1, 0, "1"),
                   ("Straße", "Strasse", 1, 0, "0"), ("Straße", "STRASSE", 1, 0, "1"),
                   ("ǅuro", "ǆuro", 1, 0, "1"), ("Ａda", "Ada", 1, 1, None),
                   ("New\u0085York", "New York", 2, 0, "0")]
        for reference, hypothesis, end, errors, case_rate in vectors:
            with self.subTest(reference=reference, hypothesis=hypothesis):
                paths = self.fixture(reference, hypothesis, hypothesis, [self.term(0, end)])
                report = benchmark_annotations.quality_files(*paths)
                term = report["metrics"]["terms"]["pooled"]["baseline"]
                self.assertEqual((term["expected"], term["known_error"], term["unresolved"]), (1, errors, 0))
                self.assertEqual(report["metrics"]["capitalization"]["baseline"]["error_rate"], case_rate)

    def test_quality_counts_cased_scalars_without_mapping(self):
        for scalar in ("\u00aa", "\u02b0"):
            for reference, hypothesis, correct, error, rate in (
                    (scalar, scalar, 1, 0, "0"),
                    ("Hello " + scalar, "hello " + scalar, 1, 1, "0.5")):
                with self.subTest(scalar=ascii(scalar), mixed=bool(error)):
                    paths = self.fixture(reference, hypothesis, hypothesis)
                    report = benchmark_annotations.quality_files(*paths)
                    metric = report["metrics"]["capitalization"]
                    for view in (metric, metric["per_category"]["punctuation"]):
                        for run in ("baseline", "candidate"):
                            population = view[run]
                            self.assertEqual(population["expected"], correct + error)
                            self.assertEqual(population["known_correct"], correct)
                            self.assertEqual(population["known_error"], error)
                            self.assertEqual(population["unresolved"], 0)
                            self.assertEqual(population["error_rate"], rate)
                            self.assertIsNone(population["reason"])

    def test_corrections_count_cased_scalars_without_mapping(self):
        for scalar in ("\u00aa", "\u02b0"):
            for mixed in (False, True):
                with self.subTest(scalar=ascii(scalar), mixed=mixed):
                    reference = "Hello " + scalar if mixed else scalar
                    before = "hello " + scalar if mixed else scalar
                    paths = self.fixture(reference, before, reference)
                    operations = [{"start": 0, "end": 1, "replacement": "H"}] if mixed else []
                    evidence = self.evidence(paths, operations, "applied" if mixed else "unchanged")
                    report = benchmark_annotations.corrections_files(*paths, evidence)
                    self.assertTrue(report["edit_linkage_valid"])
                    for quality in (report["quality"], report["quality"]["per_category"]["punctuation"]):
                        self.assertEqual(quality["before"]["capitalization"]["expected"], 2 if mixed else 1)
                        self.assertEqual(quality["before"]["capitalization"]["error_rate"], "0.5" if mixed else "0")
                        self.assertEqual(quality["after"]["capitalization"]["error_rate"], "0")
                    metric = report["corrections"]["capitalization"]
                    for population in (metric, metric["per_category"]["punctuation"]):
                        self.assertEqual(population["expected"], 2 if mixed else 1)
                        self.assertEqual(population["fixed"], int(mixed))
                        self.assertEqual(population["preserved"], 1)
                        self.assertEqual(population["remaining"], 0)
                        self.assertEqual(population["introduced"], 0)
                        self.assertEqual(population["unresolved"], 0)
                        self.assertEqual(population["correction_denominator"], int(mixed))
                        self.assertEqual(population["new_error_denominator"], 1)
                        self.assertEqual(population["correction_rate"], "1" if mixed else None)
                        self.assertEqual(population["new_error_rate"], "0")
                        self.assertEqual(population["before_error_rate"], "0.5" if mixed else "0")
                        self.assertEqual(population["after_error_rate"], "0")
                        self.assertEqual(population["net_errors_removed"], int(mixed))
                        self.assertEqual(population["reason"], None if mixed else "no_baseline_errors")

    def test_public_empty_spurious_and_edge_insertion_vectors(self):
        for reference, hypothesis, punctuation, case in [
                ("", "", (1, 0, 0), (0, 0, 0)), ("", "!", (1, 1, 0), (0, 0, 0)),
                ("", "go", (1, 0, 1), (0, 0, 0)), ("go", "", (2, 0, 2), (1, 0, 1)),
                ("go", "go!", (2, 1, 0), (1, 0, 0)), ("猫", "猫", (2, 0, 0), (0, 0, 0)),
                ("go", "extra go", (2, 0, 1), (1, 0, 0)),
                ("go", "go extra", (2, 0, 1), (1, 0, 0)),
                ("go go", "go", (3, 0, 3), (2, 0, 2)),
                ("go", "$go+", (2, 0, 0), (1, 0, 0))]:
            with self.subTest(reference=reference, hypothesis=hypothesis):
                result = benchmark_annotations.quality_files(*self.fixture(reference, hypothesis, hypothesis))
                for key, expected in (("punctuation", punctuation), ("capitalization", case)):
                    value = result["metrics"][key]["baseline"]
                    self.assertEqual(tuple(value[k] for k in ("expected", "known_error", "unresolved")), expected)
                    if expected[0] == 0:
                        self.assertEqual(value["reason"], "empty_population")

    def test_term_outer_insertions_and_dual_class_deduplication(self):
        paths = self.fixture("Ada", "hi Ada bye", "Ada", [self.term(0, 1, classes=list(benchmark_annotations.TERM_CLASSES))])
        result = benchmark_annotations.quality_files(*paths)
        for key in (*benchmark_annotations.TERM_CLASSES, "pooled"):
            self.assertEqual(result["metrics"]["terms"][key]["baseline"]["expected"], 1)
            self.assertEqual(result["metrics"]["terms"][key]["baseline"]["known_correct"], 1)

    def test_population_missing_failed_review_and_exclusions(self):
        rows = [(str(i), "Ada Ada", category) for i, category in enumerate(
            ("short", "punctuation", "vocabulary", "technical", "command", "noisy"))]
        corpus = self.corpus(rows)
        items = [self.item(ref, ident, [self.term(0, 1, "a"), self.term(1, 2, "b")]) for ident, ref, _ in rows]
        items[2]["terms_reviewed"] = False
        items[2]["punctuation_reviewed"] = False
        items[2]["case_reviewed"] = False
        items[3]["punctuation_scope"] = items[3]["case_scope"] = "excluded"
        annotations = self.annotations(corpus, items)
        run = self.write_run("population.json", corpus, {str(i): "Ada Ada" for i in range(1, 6)})
        self.mutate(run, lambda v: v["predictions"][0].update(status="failure", text=None))
        result = benchmark_annotations.quality_files(corpus, run, run, annotations)
        terms = result["metrics"]["terms"]["pooled"]["baseline"]
        self.assertIsNone(terms["expected"])
        self.assertIsNone(terms["lower_error_bound"])
        self.assertEqual((terms["missing_items"], terms["failed_items"], terms["unreviewed_items"]), (1, 1, 1))
        self.assertEqual(terms["declared_sites"], 12)
        punc = result["metrics"]["punctuation"]["baseline"]
        self.assertEqual((punc["expected"], punc["known_correct"], punc["unresolved"]), (15, 6, 9))
        self.assertEqual((punc["expected_items"], punc["excluded_items"]), (5, 1))
        self.assertFalse(punc["full_corpus_coverage"])
        self.assertEqual(result["metrics"]["punctuation"]["per_category"]["technical"]["baseline"]["expected"], 0)
        self.mutate(annotations, lambda v: v["items"].pop())
        result = benchmark_annotations.quality_files(corpus, run, run, annotations)
        punc = result["metrics"]["punctuation"]["baseline"]
        self.assertIsNone(punc["expected"])
        self.assertIsNone(punc["upper_error_bound"])
        self.assertEqual(punc["missing_annotation_items"], 1)

    def test_exact_ratios_outward_bounds_and_unrounded_delta(self):
        with localcontext() as context:
            context.prec = 2
            result = benchmark_annotations.quality_files(*self.fixture())
            punc = result["metrics"]["punctuation"]
            self.assertEqual(punc["baseline"]["error_rate"], "0.666666666667")
            self.assertEqual(punc["baseline"]["lower_error_bound"], "0.666666666666")
            self.assertEqual(punc["baseline"]["upper_error_bound"], "0.666666666667")
            self.assertEqual(punc["delta"]["error_rate_delta"], "-0.666666666667")
            pop = benchmark_annotations._population(3, 1, 1, 1)
            self.assertEqual((pop["lower_error_bound"], pop["upper_error_bound"]), ("0.333333333333", "0.666666666667"))
            for fraction, expected in [(Fraction(1, 2 * 10**12), "0"), (Fraction(3, 2 * 10**12), "0.000000000002"), (Fraction(-1, 2 * 10**12), "0")]:
                self.assertEqual(benchmark_annotations._round_fraction(fraction), expected)
            first = {"error_rate": "0.333333333333", "expected": 3, "known_error": 1}
            second = {"error_rate": "0.666666666667", "expected": 3, "known_error": 2}
            self.assertEqual(benchmark_annotations._delta(first, second, True)["error_rate_delta"], "0.333333333333")

    def test_unicode_mismatch_still_validates_structure_and_hash(self):
        paths = self.fixture(terms=[self.term(0, 1)])
        self.mutate(paths[3], lambda v: v.update(unicode_version="different"))
        self.mutate(paths[3], lambda v: v["items"][0]["terms"][0].update(end_atom=4000))
        with mock.patch.object(benchmark_annotations, "atoms", side_effect=AssertionError("wrong Unicode version used")):
            report = benchmark_annotations.quality_files(*paths)
        for key in ("punctuation", "capitalization"):
            for population in [report["metrics"][key]["baseline"], report["metrics"][key]["per_category"]["punctuation"]["baseline"]]:
                self.assertEqual(population["reason"], "unicode_version_mismatch")
                self.assertIsNone(population["error_rate"])
        self.mutate(paths[3], lambda v: v["items"][0].update(reference_sha256="f" * 64))
        with self.assertRaises(benchmark_annotations.InputError):
            benchmark_annotations.quality_files(*paths)

    def test_strict_json_and_nested_schema_admission(self):
        for raw in [b'{"a":1,"a":2}', b'{"x":NaN}', b'{"x":Infinity}', b'{"x":1,}',
                    b'{/* PRIVATE */"x":1}', b'{"x":"\\ud800"}', b'{"\\udfff":1}',
                    b'\xff', b'[' * 17 + b'0' + b']' * 17]:
            with self.subTest(raw=raw), self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations._strict_json(raw, "run")
        changes = [lambda v: v.update(schema_version=True), lambda v: v.update(schema_version=1.0),
                   lambda v: v.update(PRIVATE=1), lambda v: v["metadata"].update(PRIVATE=1),
                   lambda v: v["metadata"].update(machine_id=" "), lambda v: v["metadata"].update(machine_id="a\u0085b"),
                   lambda v: v["predictions"][0].update(status=[]),
                   lambda v: v["predictions"][0].update(PRIVATE=1),
                   lambda v: v["predictions"][0].update(speech_end_to_final_ms=True),
                   lambda v: v["predictions"][0].update(speech_end_to_final_ms=10**129),
                   lambda v: v["predictions"].append(copy.deepcopy(v["predictions"][0])),
                   lambda v: v["predictions"][0].update(id="FOREIGN")]
        for change in changes:
            paths = self.fixture()
            self.mutate(paths[1], change)
            with self.subTest(change=change), self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.quality_files(*paths)
        for literal in ("1e1001", "1e-1001", "0." + "1" * 129, "-1"):
            paths = self.fixture()
            raw = paths[1].read_text().replace('"speech_end_to_final_ms": null', '"speech_end_to_final_ms": ' + literal)
            paths[1].write_text(raw)
            with self.subTest(literal=literal), self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.quality_files(*paths)
        paths = self.fixture()
        for path in paths:
            path.write_bytes(b'\xef\xbb\xbf' + path.read_bytes())
        self.mutate(paths[1], lambda v: v["metadata"].update(corpus_sha256=hashlib.sha256(paths[0].read_bytes()).hexdigest()))
        self.mutate(paths[2], lambda v: v["metadata"].update(corpus_sha256=hashlib.sha256(paths[0].read_bytes()).hexdigest()))
        self.mutate(paths[3], lambda v: v.update(corpus_sha256=hashlib.sha256(paths[0].read_bytes()).hexdigest()))
        self.assertTrue(benchmark_annotations.quality_files(*paths)["paired_compatible"])

    def test_annotation_rejects_all_structural_span_and_identity_failures(self):
        changes = [lambda v: v.update(schema_version=True), lambda v: v.update(PRIVATE=1),
                   lambda v: v["items"][0].update(terms_reviewed=1),
                   lambda v: v["items"][0].update(punctuation_scope=[]),
                   lambda v: v["items"][0]["terms"][0].update(start_atom=True),
                   lambda v: v["items"][0]["terms"][0].update(end_atom=0),
                   lambda v: v["items"][0]["terms"][0].update(end_atom=99),
                   lambda v: v["items"][0]["terms"][0].update(classes=[[]]),
                   lambda v: v["items"][0]["terms"][0].update(classes=["proper_noun", "proper_noun"]),
                   lambda v: v["items"][0]["terms"][0].update(PRIVATE=True),
                   lambda v: v["items"][0]["terms"].append(self.term(0, 2, "overlap")),
                   lambda v: v["items"][0]["terms"].append(self.term(1, 2, "term")),
                   lambda v: v["items"].append(copy.deepcopy(v["items"][0])),
                   lambda v: v["items"][0].update(id="FOREIGN")]
        for change in changes:
            paths = self.fixture("Ada Bob", "Ada Bob", "Ada Bob", [self.term(0, 1)])
            self.mutate(paths[3], change)
            with self.subTest(change=change), self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.quality_files(*paths)
        corpus = self.corpus([("one", "Ada", "short"), ("two", "Bob", "short")])
        ann = self.annotations(corpus, [self.item("Ada", "one", [self.term(0, 1)]), self.item("Bob", "two", [self.term(0, 1)])])
        run = self.write_run("x.json", corpus, {})
        with self.assertRaises(benchmark_annotations.InputError):
            benchmark_annotations.quality_files(corpus, run, run, ann)

    def test_limits_discard_whole_item_across_both_runs_and_order(self):
        paths = self.fixture("Ada Bob", "Ada Bob", "Ada Bob", [self.term(0, 1, "a"), self.term(1, 2, "b")])
        for constant, limit in [("MAX_DP_CELLS", 3), ("MAX_SITE_TRANSITIONS", 1), ("MAX_BUILD_TRANSITIONS", 1)]:
            with self.subTest(constant=constant), mock.patch.object(benchmark_annotations, constant, limit):
                report = benchmark_annotations.quality_files(*paths)
                for metric in [report["metrics"]["terms"]["pooled"], report["metrics"]["punctuation"], report["metrics"]["capitalization"]]:
                    for run in ("baseline", "candidate"):
                        pop = metric[run]
                        self.assertEqual(pop["limit_items"], 1)
                        self.assertEqual(pop["known_correct"], 0)
                        self.assertEqual(pop["unresolved"], pop["expected"])
                        self.assertEqual(pop["reason"], "alignment_limit")
        seen = []
        original = benchmark_annotations.Budget.consume
        def record(budget, amount):
            seen.append((id(budget), amount))
            return original(budget, amount)
        with mock.patch.object(benchmark_annotations.Budget, "consume", record):
            benchmark_annotations.quality_files(*paths)
        # The same item's two runs and all sites consume a single budget.
        self.assertEqual(len({ident for ident, _ in seen}), 1)
        total = sum(amount for _, amount in seen)
        with mock.patch.object(benchmark_annotations, "MAX_SITE_TRANSITIONS", total - 1):
            first = benchmark_annotations.quality_files(*paths)
            self.mutate(paths[3], lambda v: v["items"][0]["terms"].reverse())
            second = benchmark_annotations.quality_files(*paths)
        self.assertEqual(first, second)
        self.assertEqual(first["metrics"]["terms"]["pooled"]["baseline"]["known_correct"], 0)
        with mock.patch.object(benchmark_annotations, "MAX_ATOMS", 1):
            report = benchmark_annotations.quality_files(*paths)
            self.assertEqual(report["metrics"]["punctuation"]["baseline"]["reason"], "alignment_limit")

    def test_file_item_text_term_and_replacement_caps(self):
        paths = self.fixture(terms=[self.term(0, 1)])
        for constant, limit in [("MAX_FILE_BYTES", 16), ("MAX_ITEMS", 0), ("MAX_TEXT_SCALARS", 2),
                                ("MAX_TERM_PER_ITEM", 0), ("MAX_TERM_PER_DOCUMENT", 0)]:
            with self.subTest(constant=constant), mock.patch.object(benchmark_annotations, constant, limit):
                with self.assertRaises(benchmark_annotations.InputError):
                    benchmark_annotations.quality_files(*paths)

    def test_corrections_missing_failed_declined_and_introduced_outcomes(self):
        for mode in ("missing", "failure", "unchanged", "declined", "introduced", "remaining"):
            prior, final = ("Hello", "hello") if mode == "introduced" else ("hello", "hello") if mode == "remaining" else ("Hello", "Hello")
            paths = self.fixture("Hello", prior, final)
            operations = [{"start": 0, "end": 1, "replacement": "h"}] if mode == "introduced" else []
            evidence = self.evidence(paths, operations, "applied" if mode == "introduced" else "unchanged" if mode != "declined" else "declined")
            if mode == "missing":
                self.mutate(evidence, lambda v: v.update(items=[]))
            if mode == "failure":
                self.mutate(evidence, lambda v: v["items"][0].update(status="failure", before_text_sha256=None, after_text_sha256=None, edits=None))
            report = benchmark_annotations.corrections_files(*paths, evidence)
            case = report["corrections"]["capitalization"]
            with self.subTest(mode=mode):
                self.assertEqual(report["quality"]["after"]["capitalization"]["error_rate"], "1" if mode in ("introduced", "remaining") else "0")
                if mode in ("missing", "failure"):
                    self.assertEqual(case["unresolved"], 1)
                    self.assertIsNone(case["correction_rate"])
                    self.assertIsNone(case["net_errors_removed"])
                elif mode == "introduced":
                    self.assertEqual((case["introduced"], case["new_error_rate"], case["net_errors_removed"]), (1, "1", -1))
                elif mode == "remaining":
                    self.assertEqual((case["remaining"], case["correction_rate"], case["reason"]), (1, "0", "no_initially_correct_sites"))
                else:
                    self.assertEqual((case["preserved"], case["reason"], case["new_error_rate"]), (1, "no_baseline_errors", "0"))
                self.assertEqual(case["per_category"]["punctuation"]["expected"], 1)

    def test_correction_scope_review_missing_annotations_and_unicode(self):
        for change, expected, reason in [
                (lambda v: v["items"][0].update(case_reviewed=False), 2, "unresolved_transitions"),
                (lambda v: v["items"][0].update(case_scope="excluded"), 0, "empty_population"),
                (lambda v: v.update(items=[]), None, "denominator_unknown"),
                (lambda v: v.update(unicode_version="other"), None, "unicode_version_mismatch")]:
            paths = self.fixture()
            self.mutate(paths[3], change)
            evidence = self.evidence(paths)
            result = benchmark_annotations.corrections_files(*paths, evidence)
            case = result["corrections"]["capitalization"]
            self.assertEqual((case["expected"], case["reason"]), (expected, reason))
            self.assertIsNone(case["correction_rate"])

    def test_corrections_require_every_original_asr_provenance_field(self):
        for field in ("corpus_version", "corpus_sha256", "evaluation_split", "machine_id", "hardware_tier", "pacing",
                      "model_sha256", "runtime_sha256", "quantization", "requested_backend", "actual_backend", "postprocessing_sha256"):
            paths = self.fixture()
            evidence = self.evidence(paths)
            self.mutate(paths[2], lambda v: v["metadata"].update({field: "f" * 64 if field.endswith("sha256") else "different"}))
            self.mutate(evidence, lambda v: v.update(after_run_sha256=hashlib.sha256(paths[2].read_bytes()).hexdigest()))
            report = benchmark_annotations.corrections_files(*paths, evidence)
            with self.subTest(field=field):
                self.assertFalse(report["edit_linkage_valid"])
                self.assertIsNone(report["corrections"]["punctuation"]["correction_rate"])
                self.assertEqual(report["quality"]["after"]["punctuation"]["error_rate"], "0")
        paths = self.fixture()
        for path in paths[1:3]:
            self.mutate(path, lambda v: v["metadata"].update(corpus_sha256="f" * 64))
        evidence = self.evidence(paths)
        self.assertFalse(benchmark_annotations.corrections_files(*paths, evidence)["edit_linkage_valid"])

    def test_edit_replay_raw_unicode_offsets_and_invalid_evidence(self):
        paths = self.fixture("É 😀", "e\u0301 😀", "E\u0301 😀")
        evidence = self.evidence(paths, [{"start": 0, "end": 1, "replacement": "E"}])
        self.assertEqual(benchmark_annotations.corrections_files(*paths, evidence)["corrections"]["capitalization"]["fixed"], 1)
        changes = [lambda v: v.update(before_run_sha256="f" * 64), lambda v: v.update(after_run_sha256="f" * 64),
                   lambda v: v.update(corpus_sha256="f" * 64), lambda v: v.update(annotations_sha256="f" * 64),
                   lambda v: v["items"][0].update(before_text_sha256="f" * 64),
                   lambda v: v["items"][0].update(after_text_sha256="f" * 64),
                   lambda v: v["items"][0]["edits"][0].update(replacement="X"),
                   lambda v: v["items"][0]["edits"].reverse(),
                   lambda v: v["items"][0].update(edits=[]),
                   lambda v: v["items"][0].update(status="declined"),
                   lambda v: v["items"][0]["edits"].append({"start": 11, "end": 11, "replacement": ""}),
                   lambda v: v["items"][0]["edits"].insert(2, {"start": 5, "end": 5, "replacement": ""})]
        for change in changes:
            paths = self.fixture()
            evidence = self.evidence(paths)
            self.mutate(evidence, change)
            with self.subTest(change=change):
                result = benchmark_annotations.corrections_files(*paths, evidence)
                self.assertFalse(result["edit_linkage_valid"])
                self.assertIsNone(result["corrections"]["punctuation"]["correction_rate"])
                self.assertEqual(result["quality"]["after"]["punctuation"]["error_rate"], "0")

    def test_no_audio_open_stat_and_cli_errors_are_private(self):
        paths = self.fixture()
        audio = self.root / "missing.wav"
        original_open, original_stat = Path.open, Path.stat
        def guarded_open(path, *args, **kwargs):
            self.assertNotEqual(str(path), str(audio), "audio opened")
            return original_open(path, *args, **kwargs)
        def guarded_stat(path, *args, **kwargs):
            self.assertNotEqual(str(path), str(audio), "audio stated")
            return original_stat(path, *args, **kwargs)
        builtin_open, os_open, os_stat = builtins.open, os.open, os.stat
        def guarded(function):
            def check(path, *args, **kwargs):
                self.assertNotEqual(str(path), str(audio), "audio accessed")
                return function(path, *args, **kwargs)
            return check
        with mock.patch.object(Path, "open", guarded_open), mock.patch.object(Path, "stat", guarded_stat), \
                mock.patch.object(builtins, "open", guarded(builtin_open)), mock.patch.object(os, "open", guarded(os_open)), mock.patch.object(os, "stat", guarded(os_stat)):
            self.assertEqual(benchmark_annotations.quality_files(*paths)["audio_verification"], "not_performed")
            evidence = self.evidence(paths)
            self.assertEqual(benchmark_annotations.corrections_files(*paths, evidence)["audio_verification"], "not_performed")
        marker = "PRIVATE-MARKER-NOT-FOR-OUTPUT"
        bad_args = [[marker], ["quality", marker], ["quality", *map(str, paths[:3]), "--annotations", str(paths[3]), "--output", str(self.root / "out"), "--output", marker]]
        for argv in bad_args:
            completed = subprocess.run([sys.executable, "-I", "-B", str(TOOLS / "benchmark_annotations.py"), *argv], capture_output=True, text=True, timeout=10)
            self.assertEqual(completed.returncode, 2)
            self.assertNotIn(marker, completed.stdout + completed.stderr)
            self.assertEqual(completed.stderr.strip(), "annotations: usage_invalid")
        with mock.patch.object(Path, "open", side_effect=AssertionError("help read")), contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(benchmark_annotations.main(["--help"]), 0)

    def test_corrections_cli_and_all_input_output_collisions(self):
        paths = self.fixture()
        evidence = self.evidence(paths)
        args = ["corrections", *map(str, paths[:3]), "--annotations", str(paths[3]), "--edits", str(evidence), "--output"]
        result = self.root / "public.json"
        completed = subprocess.run([sys.executable, "-I", "-B", str(TOOLS / "benchmark_annotations.py"), *args, str(result)], capture_output=True, text=True, timeout=10)
        self.assertEqual(completed.returncode, 0, completed.stderr)
        public = json.loads(result.read_text())
        self.assertEqual(public["corrections"]["punctuation"]["correction_rate"], "1")
        self.assertEqual(public["corrections"]["capitalization"]["new_error_rate"], "0")
        self.assertNotIn("PRIVATE-EDITOR", result.read_text() + completed.stdout + completed.stderr)
        for target in (*paths, evidence, result):
            before = target.read_bytes()
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(benchmark_annotations.main([*args, str(target)]), 2)
            self.assertEqual(target.read_bytes(), before)
        alias = self.root / "symlink.json"
        try:
            alias.symlink_to(paths[0])
        except OSError:
            # No Windows symlink privilege: exercise the resolved alias contract.
            resolve = Path.resolve
            with mock.patch.object(Path, "resolve", lambda p, *a, **k: paths[0] if p == alias else resolve(p, *a, **k)), contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(benchmark_annotations.main([*args, str(alias)]), 2)
        else:
            with contextlib.redirect_stderr(io.StringIO()):
                self.assertEqual(benchmark_annotations.main([*args, str(alias)]), 2)

    def test_public_invariant_and_conflicting_mapping_counts(self):
        for hypothesis, rate, unresolved in [("Ada Ada", "0", 0), ("Ada ada", None, 1)]:
            paths = self.fixture("Ada", hypothesis, hypothesis, [self.term(0, 1)])
            report = benchmark_annotations.quality_files(*paths)
            case = report["metrics"]["capitalization"]["baseline"]
            self.assertEqual((case["error_rate"], case["unresolved"], case["ambiguous_mapping_sites"]), (rate, unresolved, 1))
            term = report["metrics"]["terms"]["pooled"]["baseline"]
            self.assertEqual((term["error_rate"], term["unresolved"], term["ambiguous_mapping_sites"]), ("0", 0, 1))

    def test_quality_provenance_delta_and_optional_v1_rows(self):
        for field in benchmark_annotations._REQUIRED_EQUAL:
            paths = self.fixture()
            self.mutate(paths[2], lambda v: v["metadata"].update({field: "f" * 64 if field.endswith("sha256") else "other"}))
            report = benchmark_annotations.quality_files(*paths)
            self.assertFalse(report["paired_compatible"])
            self.assertTrue(report["descriptive_only"])
            self.assertEqual(report["metrics"]["punctuation"]["candidate"]["error_rate"], "0")
            self.assertIsNone(report["metrics"]["punctuation"]["delta"]["error_rate_delta"])
        paths = self.fixture()
        self.mutate(paths[1], lambda v: v["predictions"][0].pop("speech_end_to_final_ms"))
        self.mutate(paths[2], lambda v: v["predictions"][0].update(status="failure"))
        self.mutate(paths[2], lambda v: v["predictions"][0].pop("text"))
        report = benchmark_annotations.quality_files(*paths)
        self.assertTrue(report["paired_compatible"])
        self.assertEqual(report["metrics"]["punctuation"]["candidate"]["failed_items"], 1)
        self.assertIsNone(report["metrics"]["punctuation"]["delta"]["error_rate_delta"])

    def test_strict_corpus_paths_ids_hashes_and_category(self):
        invalid = [("id", ""), ("id", " "), ("id", "a\u0085b"), ("id", "x" * 257),
                   ("category", []), ("category", "PRIVATE-category"), ("consent", 1),
                   ("sha256", "A" * 64), ("sha256", "a" * 63), ("reference", "\udfff")]
        invalid += [("audio_path", path) for path in ("../PRIVATE.wav", "/PRIVATE.wav", "C:/PRIVATE.wav", "x/../../p.wav", "x\\p.wav", "x//p.wav", "x/./p.wav", "x/.. /p.wav", "x\x00.wav")]
        for field, value in invalid:
            paths = self.fixture()
            self.mutate(paths[0], lambda row: row.update({field: value}))
            with self.subTest(field=field, value=value):
                with self.assertRaises(benchmark_annotations.InputError) as failure:
                    benchmark_annotations.quality_files(*paths)
                self.assertTrue(all(code.startswith("corpus_") for code in failure.exception.reasons))
        paths = self.fixture()
        self.mutate(paths[0], lambda row: row.update(PRIVATE=1))
        with self.assertRaises(benchmark_annotations.InputError):
            benchmark_annotations.quality_files(*paths)
        paths = self.fixture()
        paths[0].write_bytes(paths[0].read_bytes() * 2)
        with self.assertRaises(benchmark_annotations.InputError):
            benchmark_annotations.quality_files(*paths)

    def test_numeric_admitted_extremes_and_timing_schema(self):
        for number in ("1e1000", "1e-1000", "9" * 128, "-0.0"):
            paths = self.fixture()
            raw = paths[1].read_text(encoding="utf-8").replace('"speech_end_to_final_ms": null', '"speech_end_to_final_ms": ' + number)
            paths[1].write_text(raw, encoding="utf-8")
            self.assertEqual(benchmark_annotations.quality_files(*paths)["metrics"]["punctuation"]["baseline"]["known_error"], 2)
        for timing in ({"definition": "PRIVATE", "clock": "clock", "resolution_ms": 1},
                       {"definition": "annotated-speech-end-to-final-v1", "clock": "clock", "resolution_ms": 0},
                       {"definition": "annotated-speech-end-to-final-v1", "clock": "clock", "resolution_ms": True},
                       {"definition": "annotated-speech-end-to-final-v1", "clock": "clock", "resolution_ms": 1, "PRIVATE": 1}):
            paths = self.fixture()
            self.mutate(paths[1], lambda v: v["metadata"].update(timing=timing))
            with self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.quality_files(*paths)

    def test_strict_edits_objects_and_caps_even_with_missing_run(self):
        changes = [lambda v: v.update(schema_version=True), lambda v: v.update(schema_version=1.0),
                   lambda v: v.update(stage="manual_edit"), lambda v: v.update(PRIVATE=1),
                   lambda v: v["items"][0].update(PRIVATE=1), lambda v: v["items"][0].update(id="FOREIGN"),
                   lambda v: v["items"].append(copy.deepcopy(v["items"][0])),
                   lambda v: v["items"][0].update(status=[]),
                   lambda v: v["items"][0]["edits"][0].update(start=True),
                   lambda v: v["items"][0]["edits"][0].update(end=-1),
                   lambda v: v["items"][0]["edits"][0].update(PRIVATE=1),
                   lambda v: v["items"][0]["edits"][0].update(replacement="\ud800"),
                   lambda v: v["items"][0]["edits"][0].update(replacement="x" * 32769),
                   lambda v: v["items"][0].update(edits=[{"start": 0, "end": 0, "replacement": ""}] * 65),
                   lambda v: v["items"][0].update(edits=[{"start": 0, "end": 1, "replacement": "x" * 20000}, {"start": 2, "end": 3, "replacement": "x" * 20000}]),
                   lambda v: v["items"][0].update(status="failure")]
        for change in changes:
            paths = self.fixture()
            evidence = self.evidence(paths)
            self.mutate(evidence, change)
            with self.subTest(change=change), self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.corrections_files(*paths, evidence)
        paths = self.fixture()
        evidence = self.evidence(paths)
        self.mutate(paths[1], lambda v: v.update(predictions=[]))
        self.mutate(evidence, lambda v: v["items"][0]["edits"][0].update(PRIVATE=True))
        with self.assertRaises(benchmark_annotations.InputError):
            benchmark_annotations.corrections_files(*paths, evidence)

    def test_edit_boundary_and_noop_linkage_failures(self):
        cases = [("ab", "ab", "applied", [{"start": 0, "end": 1, "replacement": "a"}]),
                 ("ab", "Ab", "unchanged", []),
                 ("ab", "Ab", "applied", [{"start": 0, "end": 1, "replacement": "A"}, {"start": 1, "end": 1, "replacement": ""}]),
                 ("ab", "Ab", "applied", [{"start": 0, "end": 0, "replacement": ""}, {"start": 0, "end": 1, "replacement": "A"}]),
                 ("ab", "Ab", "applied", [{"start": 3, "end": 3, "replacement": "A"}]),
                 ("ab", "Ab", "applied", [{"start": 0, "end": 2, "replacement": "A"}, {"start": 1, "end": 2, "replacement": "b"}])]
        for prior, final, status, operations in cases:
            paths = self.fixture("Ab", prior, final)
            evidence = self.evidence(paths, operations, status)
            result = benchmark_annotations.corrections_files(*paths, evidence)
            self.assertFalse(result["edit_linkage_valid"])
            self.assertEqual(result["corrections"]["capitalization"]["reason"], "edit_linkage_invalid")

    def test_corrections_missing_failed_rows_do_not_remove_other_items(self):
        for side, status in ((1, "missing"), (2, "missing"), (1, "failure"), (2, "failure")):
            paths = self.fixture()
            evidence = self.evidence(paths)
            for path in paths[1:3]:
                self.mutate(path, lambda v: v["predictions"].append({**v["predictions"][0], "id": "two"}))
            self.mutate(evidence, lambda v: v["items"].append({**v["items"][0], "id": "two"}))
            self.mutate(paths[3], lambda v: v["items"].append({**v["items"][0], "id": "two"}))
            self.corpus([("one", "Hello, world.", "punctuation"), ("two", "Hello, world.", "short")])
            digest = hashlib.sha256(paths[0].read_bytes()).hexdigest()
            for path in paths[1:3]:
                self.mutate(path, lambda v: v["metadata"].update(corpus_sha256=digest))
            self.mutate(paths[3], lambda v: v.update(corpus_sha256=digest))
            if status == "missing":
                self.mutate(paths[side], lambda v: v["predictions"].pop(0))
            else:
                self.mutate(paths[side], lambda v: v["predictions"][0].update(status="failure", text=None))
            self.mutate(evidence, lambda v: v.update(corpus_sha256=digest,
                before_run_sha256=hashlib.sha256(paths[1].read_bytes()).hexdigest(),
                after_run_sha256=hashlib.sha256(paths[2].read_bytes()).hexdigest(),
                annotations_sha256=hashlib.sha256(paths[3].read_bytes()).hexdigest()))
            report = benchmark_annotations.corrections_files(*paths, evidence)
            punc = report["corrections"]["punctuation"]
            self.assertTrue(report["edit_linkage_valid"])
            self.assertEqual((punc["expected"], punc["fixed"], punc["unresolved"]), (6, 2, 3))
            self.assertEqual(punc[status + "_items" if status == "missing" else "failed_items"], 1)
            self.assertEqual(punc["per_category"]["short"]["correction_rate"], "1")
            self.assertIsNone(punc["correction_rate"])

    def test_correction_lexical_rewrites_remain_unresolved_and_wrong_punctuation_remains(self):
        paths = self.fixture("Hello.", "Hello!", "Goodbye?")
        evidence = self.evidence(paths, [{"start": 0, "end": 6, "replacement": "Goodbye?"}])
        result = benchmark_annotations.corrections_files(*paths, evidence)
        self.assertEqual(result["corrections"]["punctuation"]["unresolved"], 2)
        self.assertEqual(result["corrections"]["punctuation"]["fixed"], 0)
        paths = self.fixture("Hello.", "Hello!", "Hello?")
        evidence = self.evidence(paths, [{"start": 5, "end": 6, "replacement": "?"}])
        result = benchmark_annotations.corrections_files(*paths, evidence)
        self.assertEqual((result["corrections"]["punctuation"]["fixed"], result["corrections"]["punctuation"]["remaining"]), (0, 1))

    def test_private_malformed_inputs_never_create_numeric_cli_report(self):
        for selected in range(5):
            paths = self.fixture()
            evidence = self.evidence(paths)
            inputs = (*paths, evidence)
            inputs[selected].write_text('{"PRIVATE-UNIQUE-MARKER":[],"PRIVATE-UNIQUE-MARKER":1}', encoding="utf-8")
            output = self.root / "PRIVATE-report.json"
            argv = ["corrections", *map(str, paths[:3]), "--annotations", str(paths[3]), "--edits", str(evidence), "--output", str(output)]
            completed = subprocess.run([sys.executable, "-I", "-B", str(TOOLS / "benchmark_annotations.py"), *argv], capture_output=True, text=True, timeout=10)
            self.assertEqual(completed.returncode, 2)
            self.assertFalse(output.exists())
            self.assertEqual(completed.stdout, "")
            self.assertNotIn("PRIVATE", completed.stderr)
            self.assertNotIn("Traceback", completed.stderr)

    def test_input_reads_are_bounded_once_and_file_limits_precede_parsing(self):
        paths = self.fixture()
        read_sizes = []
        opened = []
        original = Path.open
        class Guard:
            def __init__(self, stream): self.stream = stream
            def __enter__(self): return self
            def __exit__(self, *args): self.stream.close()
            def read(self, size=-1):
                read_sizes.append(size)
                return self.stream.read(size)
        def open_guard(path, *args, **kwargs):
            opened.append(path)
            return Guard(original(path, *args, **kwargs))
        with mock.patch.object(Path, "open", open_guard):
            benchmark_annotations.quality_files(*paths)
        self.assertCountEqual(opened, paths)
        self.assertEqual(read_sizes, [benchmark_annotations.MAX_FILE_BYTES + 1] * 4)
        with mock.patch.object(benchmark_annotations, "MAX_FILE_BYTES", 1), mock.patch.object(benchmark_annotations, "_strict_json", side_effect=AssertionError("parsed oversized file")):
            with self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations.quality_files(*paths)

    def test_alignment_storage_reference_and_hypothesis_caps_and_correction_limits(self):
        from array import array
        alignment = benchmark_annotations._alignment(benchmark_annotations.atoms("a b"), benchmark_annotations.atoms("a"))
        self.assertIsInstance(alignment.forward, array)
        self.assertIsInstance(alignment.backward, array)
        self.assertEqual((alignment.forward.typecode, alignment.backward.typecode), ("I", "I"))
        for reference, hypothesis in (("a b", "a"), ("a", "a b")):
            paths = self.fixture(reference, hypothesis, hypothesis)
            with mock.patch.object(benchmark_annotations, "MAX_ATOMS", 1):
                result = benchmark_annotations.quality_files(*paths)
                self.assertEqual(result["metrics"]["punctuation"]["baseline"]["limit_items"], 1)
                self.assertEqual(result["metrics"]["punctuation"]["candidate"]["known_correct"], 0)
        paths = self.fixture()
        evidence = self.evidence(paths)
        for constant in ("MAX_SITE_TRANSITIONS", "MAX_BUILD_TRANSITIONS", "MAX_DP_CELLS"):
            with mock.patch.object(benchmark_annotations, constant, 1):
                result = benchmark_annotations.corrections_files(*paths, evidence)
                for key in ("punctuation", "capitalization"):
                    value = result["corrections"][key]
                    self.assertEqual(value["limit_items"], 1)
                    self.assertEqual(value["reason"], "alignment_limit")
                    self.assertIsNone(value["correction_rate"])
                    self.assertEqual(value["fixed"], 0)

    def test_bom_on_every_json_document_and_timing_difference_does_not_block_edits(self):
        paths = self.fixture()
        evidence = self.evidence(paths)
        self.mutate(paths[2], lambda v: v["metadata"].update(timing={"definition": "annotated-speech-end-to-final-v1", "clock": "supplied", "resolution_ms": 1}))
        self.mutate(paths[2], lambda v: v["predictions"][0].update(speech_end_to_final_ms=999))
        for path in paths[1:]:
            path.write_bytes(b'\xef\xbb\xbf' + path.read_bytes())
        self.mutate(evidence, lambda v: v.update(before_run_sha256=hashlib.sha256(paths[1].read_bytes()).hexdigest(),
            after_run_sha256=hashlib.sha256(paths[2].read_bytes()).hexdigest(),
            annotations_sha256=hashlib.sha256(paths[3].read_bytes()).hexdigest()))
        evidence.write_bytes(b'\xef\xbb\xbf' + evidence.read_bytes())
        result = benchmark_annotations.corrections_files(*paths, evidence)
        self.assertTrue(result["edit_linkage_valid"])
        self.assertEqual(result["corrections"]["punctuation"]["correction_rate"], "1")

    def test_scalar_and_nesting_caps_precede_json_allocation(self):
        for text in ("x", "😀", "\n"):
            raw = json.dumps(text * 32768).encode()
            self.assertEqual(benchmark_annotations._strict_json(raw, "run"), text * 32768)
            with mock.patch.object(benchmark_annotations.json, "loads", side_effect=AssertionError("allocated oversized string")):
                with self.assertRaises(benchmark_annotations.InputError):
                    benchmark_annotations._strict_json(json.dumps(text * 32769).encode(), "run")
        self.assertEqual(benchmark_annotations._strict_json(b"[" * 16 + b"0" + b"]" * 16, "run"), [[[[[[[[[[[[[[[[0]]]]]]]]]]]]]]]])
        with mock.patch.object(benchmark_annotations.json, "loads", side_effect=AssertionError("allocated deep graph")):
            with self.assertRaises(benchmark_annotations.InputError):
                benchmark_annotations._strict_json(b"[" * 17 + b"0" + b"]" * 17, "run")
        paths = self.fixture("a\u2028b", "a b", "a b")
        self.assertEqual(benchmark_annotations.quality_files(*paths)["metrics"]["capitalization"]["baseline"]["error_rate"], "0")

    def test_cli_io_failures_and_existing_output_are_sanitized(self):
        paths = self.fixture()
        args = ["quality", *map(str, paths[:3]), "--annotations", str(paths[3]), "--output"]
        for output in (self.root / "PRIVATE-parent" / "report.json", self.root):
            stdout, stderr = io.StringIO(), io.StringIO()
            with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
                self.assertEqual(benchmark_annotations.main([*args, str(output)]), 2)
            self.assertNotIn("PRIVATE", stdout.getvalue() + stderr.getvalue())
            self.assertNotIn(str(self.root), stdout.getvalue() + stderr.getvalue())
        paths[1].unlink()
        with contextlib.redirect_stderr(io.StringIO()) as stderr:
            self.assertEqual(benchmark_annotations.main([*args, str(self.root / "report.json")]), 2)
        self.assertEqual(stderr.getvalue().strip(), "annotations: run_unreadable")

    def test_quality_scores_annotated_term_occurrences(self) -> None:
        corpus = self.corpus([("one", "Ada met Ada", "vocabulary")])
        annotations = self.annotations(corpus, [{
            "id": "one", "reference_sha256": hashlib.sha256(b"Ada met Ada").hexdigest(),
            "terms_reviewed": True,
            "terms": [
                {"occurrence_id": "first", "term_id": "ada", "classes": ["proper_noun"], "start_atom": 0, "end_atom": 1},
                {"occurrence_id": "second", "term_id": "ada", "classes": ["proper_noun"], "start_atom": 2, "end_atom": 3},
            ],
            "punctuation_scope": "all", "punctuation_reviewed": False,
            "case_scope": "all", "case_reviewed": False,
        }])
        baseline = self.write_run("baseline.json", corpus, {"one": "Ada met Ava"})
        candidate = self.write_run("candidate.json", corpus, {"one": "Ada met Ada"})

        report = benchmark_annotations.quality_files(corpus, baseline, candidate, annotations)

        self.assertEqual(report["metrics"]["terms"]["proper_noun"]["baseline"]["known_error"], 1)
        self.assertEqual(report["metrics"]["terms"]["proper_noun"]["candidate"]["known_correct"], 2)
        self.assertEqual(report["metrics"]["terms"]["proper_noun"]["candidate"]["error_rate"], "0")

    def test_quality_scores_reference_punctuation_and_case_sites(self) -> None:
        corpus = self.corpus([("one", "Hello, world.", "punctuation")])
        annotations = self.annotations(corpus, [{
            "id": "one", "reference_sha256": hashlib.sha256("Hello, world.".encode()).hexdigest(),
            "terms_reviewed": True, "terms": [], "punctuation_scope": "all", "punctuation_reviewed": True,
            "case_scope": "all", "case_reviewed": True,
        }])
        baseline = self.write_run("punctuation-base.json", corpus, {"one": "hello world!"})
        candidate = self.write_run("punctuation-candidate.json", corpus, {"one": "Hello, world."})

        report = benchmark_annotations.quality_files(corpus, baseline, candidate, annotations)

        self.assertEqual(report["metrics"]["punctuation"]["baseline"]["known_error"], 2)
        self.assertEqual(report["metrics"]["punctuation"]["baseline"]["expected"], 3)
        self.assertEqual(report["metrics"]["capitalization"]["baseline"]["known_error"], 1)
        self.assertEqual(report["metrics"]["punctuation"]["candidate"]["known_correct"], 3)

    def test_quality_exposes_category_population_without_creating_evidence(self) -> None:
        corpus = self.corpus([("one", "Ada", "vocabulary"), ("two", "Hello.", "punctuation")])
        annotations = self.annotations(corpus, [
            {"id": "one", "reference_sha256": hashlib.sha256(b"Ada").hexdigest(), "terms_reviewed": True,
             "terms": [{"occurrence_id": "ada", "term_id": "ada", "classes": ["proper_noun"], "start_atom": 0, "end_atom": 1}],
             "punctuation_scope": "all", "punctuation_reviewed": False, "case_scope": "all", "case_reviewed": False},
            {"id": "two", "reference_sha256": hashlib.sha256(b"Hello.").hexdigest(), "terms_reviewed": True,
             "terms": [], "punctuation_scope": "all", "punctuation_reviewed": True, "case_scope": "all", "case_reviewed": True},
        ])
        run = self.write_run("categories.json", corpus, {"one": "Ada", "two": "Hello"})

        report = benchmark_annotations.quality_files(corpus, run, run, annotations)

        vocabulary = report["metrics"]["terms"]["proper_noun"]["per_category"]["vocabulary"]["baseline"]
        punctuation = report["metrics"]["punctuation"]["per_category"]["punctuation"]["baseline"]
        self.assertEqual((vocabulary["expected"], vocabulary["known_correct"]), (1, 1))
        self.assertEqual((punctuation["expected"], punctuation["known_error"]), (2, 1))

    def test_repeated_term_uses_all_optimal_paths_not_a_tiebreak(self) -> None:
        corpus = self.corpus([("one", "Ada Ada", "vocabulary")])
        annotations = self.annotations(corpus, [{
            "id": "one", "reference_sha256": hashlib.sha256(b"Ada Ada").hexdigest(), "terms_reviewed": True,
            "terms": [
                {"occurrence_id": "one", "term_id": "ada", "classes": ["proper_noun"], "start_atom": 0, "end_atom": 1},
                {"occurrence_id": "two", "term_id": "ada", "classes": ["proper_noun"], "start_atom": 1, "end_atom": 2},
            ], "punctuation_scope": "all", "punctuation_reviewed": False, "case_scope": "all", "case_reviewed": False,
        }])
        run = self.write_run("one-ada.json", corpus, {"one": "Ada"})

        report = benchmark_annotations.quality_files(corpus, run, run, annotations)

        population = report["metrics"]["terms"]["proper_noun"]["baseline"]
        self.assertEqual((population["known_correct"], population["known_error"], population["unresolved"]), (0, 0, 2))
        self.assertIsNone(population["error_rate"])
        self.assertEqual((population["lower_error_bound"], population["upper_error_bound"]), ("0", "1"))

    def test_all_optimal_term_oracle_covers_tiny_repeated_atom_grid(self) -> None:
        def oracle(reference: tuple[str, ...], hypothesis: tuple[str, ...], start: int, end: int) -> tuple[bool, bool]:
            # Independent exhaustive path enumeration; intentionally test-only.
            table = [[0] * (len(hypothesis) + 1) for _ in range(len(reference) + 1)]
            for i in range(len(reference) + 1): table[i][0] = i
            for j in range(len(hypothesis) + 1): table[0][j] = j
            for i in range(1, len(reference) + 1):
                for j in range(1, len(hypothesis) + 1):
                    table[i][j] = min(table[i - 1][j] + 1, table[i][j - 1] + 1, table[i - 1][j - 1] + (reference[i - 1] != hypothesis[j - 1]))
            paths: list[list[tuple[int, int, int, int]]] = []
            def walk(i: int, j: int, path: list[tuple[int, int, int, int]]) -> None:
                if i == 0 and j == 0:
                    paths.append(list(reversed(path))); return
                if i and j and table[i][j] == table[i - 1][j - 1] + (reference[i - 1] != hypothesis[j - 1]): walk(i - 1, j - 1, path + [(i - 1, j - 1, i, j)])
                if i and table[i][j] == table[i - 1][j] + 1: walk(i - 1, j, path + [(i - 1, j, i, j)])
                if j and table[i][j] == table[i][j - 1] + 1: walk(i, j - 1, path + [(i, j - 1, i, j)])
            walk(len(reference), len(hypothesis), [])
            outcomes = set()
            for path in paths:
                diagonal = {(a, b): (c, d) for a, b, c, d in path if c == a + 1 and d == b + 1}
                good = all((index, next((j for (i, j), _ in diagonal.items() if i == index), -99)) in diagonal and reference[index] == hypothesis[next(j for (i, j), _ in diagonal.items() if i == index)] for index in range(start, end))
                # Internal hypothesis insertions invalidate the occurrence.
                mapped = [next(j for (i, j), _ in diagonal.items() if i == index) for index in range(start, end)] if good else []
                outcomes.add(good and mapped == list(range(mapped[0], mapped[0] + len(mapped))))
            return True in outcomes, False in outcomes
        for reference in itertools.chain.from_iterable(itertools.product("ab", repeat=size) for size in range(1, 4)):
            for hypothesis in itertools.chain.from_iterable(itertools.product("ab", repeat=size) for size in range(0, 4)):
                alignment = benchmark_annotations._alignment([benchmark_annotations.Atom(value, True, "") for value in reference], [benchmark_annotations.Atom(value, True, "") for value in hypothesis])
                for end in range(1, len(reference) + 1):
                    for start in range(end):
                        with self.subTest(reference=reference, hypothesis=hypothesis, start=start, end=end):
                            self.assertEqual(benchmark_annotations._term_outcome(alignment, start, end, benchmark_annotations.Budget()), oracle(reference, hypothesis, start, end))

    def test_exhaustive_path_oracle_for_capitalization_and_boundaries(self):
        def all_optimal_mappings(reference, hypothesis):
            # Enumerate every edit sequence, then select minimum cost. This uses
            # neither production distances nor production transition predicates.
            candidates = []
            def visit(i, j, cost, mapping):
                if i == len(reference) and j == len(hypothesis):
                    candidates.append((cost, dict(mapping)))
                    return
                if i < len(reference):
                    visit(i + 1, j, cost + 1, mapping)
                if j < len(hypothesis):
                    visit(i, j + 1, cost + 1, mapping)
                if i < len(reference) and j < len(hypothesis):
                    equal = reference[i].key == hypothesis[j].key
                    visit(i + 1, j + 1, cost + int(not equal), {**mapping, **({i: j} if equal else {})})
            visit(0, 0, 0, {})
            minimum = min(cost for cost, _ in candidates)
            return [mapping for cost, mapping in candidates if cost == minimum]
        sequences = list(itertools.chain.from_iterable(itertools.product("ab", repeat=size) for size in range(4)))
        for rkeys in sequences:
            for hkeys in sequences:
                reference = [benchmark_annotations.Atom(key, True, "U" if i % 2 else "L") for i, key in enumerate(rkeys)]
                hypothesis = [benchmark_annotations.Atom(key, True, "L" if i % 2 else "U") for i, key in enumerate(hkeys)]
                paths = all_optimal_mappings(reference, hypothesis)
                alignment = benchmark_annotations._alignment(reference, hypothesis)
                for i, atom in enumerate(reference):
                    mappings = {path[i] for path in paths if i in path}
                    expected = ({atom.signature == hypothesis[j].signature for j in mappings},
                                any(i not in path for path in paths), len(mappings) > 1)
                    with self.subTest(reference=rkeys, hypothesis=hkeys, case=i):
                        self.assertEqual(benchmark_annotations._case_outcome(alignment, i, benchmark_annotations.Budget()), expected)
                reference_gaps = ["," if i % 2 else "" for i in range(len(reference) + 1)]
                hypothesis_gaps = ["" if i % 2 else "," for i in range(len(hypothesis) + 1)]
                for boundary in range(len(reference) + 1):
                    mappings = set()
                    unanchored = False
                    for path in paths:
                        if not reference:
                            mapped = 0 if not hypothesis else None
                        elif boundary == 0:
                            mapped = 0 if path.get(0) == 0 else None
                        elif boundary == len(reference):
                            mapped = len(hypothesis) if path.get(boundary - 1) == len(hypothesis) - 1 else None
                        else:
                            left, right = path.get(boundary - 1), path.get(boundary)
                            mapped = right if left is not None and right == left + 1 else None
                        if mapped is None:
                            unanchored = True
                        else:
                            mappings.add(mapped)
                    expected = ({reference_gaps[boundary] == hypothesis_gaps[j] for j in mappings}, unanchored, len(mappings) > 1)
                    with self.subTest(reference=rkeys, hypothesis=hkeys, boundary=boundary):
                        self.assertEqual(benchmark_annotations._punc_site_outcome(alignment, boundary, reference_gaps, hypothesis_gaps, benchmark_annotations.Budget()), expected)

    def test_corrections_credit_only_linked_grammar_edits(self) -> None:
        corpus = self.corpus([("one", "Hello, world.", "punctuation")])
        annotations = self.annotations(corpus, [{
            "id": "one", "reference_sha256": hashlib.sha256("Hello, world.".encode()).hexdigest(),
            "terms_reviewed": True, "terms": [], "punctuation_scope": "all", "punctuation_reviewed": True,
            "case_scope": "all", "case_reviewed": True,
        }])
        before = self.write_run("before.json", corpus, {"one": "hello world!"}, "b" * 64)
        after = self.write_run("after.json", corpus, {"one": "Hello, world."}, "e" * 64)
        edits = self.write_json("edits.json", {
            "schema_version": 1, "algorithm": "edit-evidence-v1", "stage": "grammar_edit",
            "before_run_sha256": hashlib.sha256(before.read_bytes()).hexdigest(),
            "after_run_sha256": hashlib.sha256(after.read_bytes()).hexdigest(),
            "corpus_sha256": hashlib.sha256(corpus.read_bytes()).hexdigest(),
            "annotations_sha256": hashlib.sha256(annotations.read_bytes()).hexdigest(),
            "editor_id": "synthetic-editor", "editor_policy_sha256": "e" * 64,
            "items": [{"id": "one", "status": "applied",
                       "before_text_sha256": hashlib.sha256(b"hello world!").hexdigest(),
                       "after_text_sha256": hashlib.sha256("Hello, world.".encode()).hexdigest(),
                       "edits": [{"start": 0, "end": 1, "replacement": "H"}, {"start": 5, "end": 5, "replacement": ","}, {"start": 11, "end": 12, "replacement": "."}]}],
        })

        report = benchmark_annotations.corrections_files(corpus, before, after, annotations, edits)

        self.assertTrue(report["edit_linkage_valid"])
        self.assertEqual(report["corrections"]["punctuation"]["fixed"], 2)
        self.assertEqual(report["corrections"]["punctuation"]["preserved"], 1)
        self.assertEqual(report["corrections"]["capitalization"]["fixed"], 1)

    def test_quality_cli_uses_metadata_only_and_does_not_echo_private_markers(self) -> None:
        corpus = self.corpus([("SECRET-ID", "PRIVATE Ada", "vocabulary")])
        annotations = self.annotations(corpus, [{
            "id": "SECRET-ID", "reference_sha256": hashlib.sha256(b"PRIVATE Ada").hexdigest(),
            "terms_reviewed": True, "terms": [{"occurrence_id": "term", "term_id": "private", "classes": ["proper_noun"], "start_atom": 0, "end_atom": 1}],
            "punctuation_scope": "all", "punctuation_reviewed": False, "case_scope": "all", "case_reviewed": False,
        }])
        baseline = self.write_run("cli-base.json", corpus, {"SECRET-ID": "PRIVATE Ada"})
        candidate = self.write_run("cli-candidate.json", corpus, {"SECRET-ID": "PRIVATE Ada"})
        report = self.root / "report.json"
        script = TOOLS / "benchmark_annotations.py"

        completed = subprocess.run([sys.executable, "-I", "-B", str(script), "quality", str(corpus), str(baseline), str(candidate),
                                    "--annotations", str(annotations), "--output", str(report)], capture_output=True, text=True, timeout=10)

        self.assertEqual(completed.returncode, 0, completed.stderr)
        self.assertEqual(completed.stdout.strip(), "wrote annotated metrics report")
        self.assertNotIn("PRIVATE", report.read_text(encoding="utf-8"))
        self.assertNotIn("SECRET-ID", report.read_text(encoding="utf-8"))


if __name__ == "__main__":
    unittest.main()
