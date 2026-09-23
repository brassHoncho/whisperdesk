"""Strict, aggregate-only comparison for supplied offline ASR benchmark runs."""

from __future__ import annotations

import json
import re
import wave
from collections import Counter
from decimal import Decimal, DecimalException, localcontext
from fractions import Fraction
from pathlib import Path
from typing import Any

import benchmark

SCHEMA_VERSION = 1
TIMING_DEFINITION = "annotated-speech-end-to-final-v1"
TOP_LEVEL_FIELDS = {"schema_version", "metadata", "predictions"}
METADATA_FIELDS = {
    "corpus_version", "corpus_sha256", "evaluation_split", "postprocessing_sha256",
    "machine_id", "hardware_tier", "pacing", "model_sha256", "runtime_sha256",
    "quantization", "requested_backend", "actual_backend", "timing",
}
TIMING_FIELDS = {"definition", "clock", "resolution_ms"}
PREDICTION_FIELDS = {"id", "status", "text", "speech_end_to_final_ms"}
REQUIRED_EQUAL_METADATA = (
    "corpus_version", "corpus_sha256", "evaluation_split", "postprocessing_sha256",
    "machine_id", "hardware_tier", "pacing",
)
CATEGORY_MINIMUMS = {
    "short": 150, "punctuation": 75, "vocabulary": 75, "technical": 50,
    "command": 50, "noisy": 50, "long": 25, "silence": 25,
}
_HEX_64 = re.compile(r"[0-9a-fA-F]{64}")
MAX_TIMING_COEFFICIENT_DIGITS = 128
MIN_TIMING_EXPONENT = -1000
MAX_TIMING_EXPONENT = 1000
MAX_JSON_NESTING = 64


class ComparisonInputError(ValueError):
    """Input validation failure whose reasons are finite and privacy-safe."""

    def __init__(self, reasons: list[str]):
        self.reasons = list(dict.fromkeys(reasons))[:20]
        super().__init__("; ".join(self.reasons))


class _DuplicateKey(ValueError):
    pass


class _NestingTooDeep(ValueError):
    pass


def _strict_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise _DuplicateKey
        result[key] = value
    return result


def _reject_constant(_value: str) -> None:
    raise ValueError


def _strict_json(raw: str) -> Any:
    depth = 0
    in_string = False
    escaped = False
    for character in raw:
        if in_string:
            if escaped:
                escaped = False
            elif character == "\\":
                escaped = True
            elif character == '"':
                in_string = False
        elif character == '"':
            in_string = True
        elif character in "[{":
            depth += 1
            if depth > MAX_JSON_NESTING:
                raise _NestingTooDeep
        elif character in "]}":
            depth -= 1
    return json.loads(
        raw,
        object_pairs_hook=_strict_object,
        parse_float=Decimal,
        parse_constant=_reject_constant,
    )


def _canonical_decimal(value: Decimal) -> str:
    if value == 0:
        return "0"
    rendered = format(value, "f")
    if "." in rendered:
        rendered = rendered.rstrip("0").rstrip(".")
    return rendered


def _ratio(numerator: int, denominator: int) -> str | None:
    if not denominator:
        return None
    with localcontext() as context:
        context.prec = 28
        return _canonical_decimal(Decimal(numerator) / Decimal(denominator))


def _is_number(value: Any) -> bool:
    try:
        return isinstance(value, (int, Decimal)) and not isinstance(value, bool) and Decimal(value).is_finite()
    except (DecimalException, OverflowError, ValueError):
        return False


def _timing_in_numeric_domain(value: Any) -> bool:
    if not _is_number(value):
        return False
    parts = Decimal(value).as_tuple()
    return (len(parts.digits) <= MAX_TIMING_COEFFICIENT_DIGITS
            and MIN_TIMING_EXPONENT <= parts.exponent <= MAX_TIMING_EXPONENT)


def _as_fraction(value: int | Decimal) -> Fraction:
    parts = Decimal(value).as_tuple()
    coefficient = 0
    for digit in parts.digits:
        coefficient = coefficient * 10 + digit
    if parts.sign:
        coefficient = -coefficient
    if parts.exponent >= 0:
        return Fraction(coefficient * (10 ** parts.exponent), 1)
    return Fraction(coefficient, 10 ** (-parts.exponent))


def _canonical_fraction(value: Fraction) -> str:
    if value == 0:
        return "0"
    sign = "-" if value < 0 else ""
    numerator = abs(value.numerator)
    denominator = value.denominator
    twos = fives = 0
    while denominator % 2 == 0:
        denominator //= 2
        twos += 1
    while denominator % 5 == 0:
        denominator //= 5
        fives += 1
    if denominator != 1:
        raise ValueError("non-terminating decimal")
    scale = max(twos, fives)
    scaled = numerator * (2 ** (scale - twos)) * (5 ** (scale - fives))
    if scale == 0:
        return sign + str(scaled)
    digits = str(scaled).rjust(scale + 1, "0")
    rendered = digits[:-scale] + "." + digits[-scale:]
    return sign + rendered.rstrip("0").rstrip(".")


def _is_nonempty_string(value: Any) -> bool:
    return isinstance(value, str) and bool(value.strip())


def _validate_metadata(value: Any) -> list[str]:
    if not isinstance(value, dict):
        return ["metadata_not_object"]
    errors: list[str] = []
    if set(value) != METADATA_FIELDS:
        errors.append("metadata_fields_invalid")
    for field in ("corpus_version", "evaluation_split", "machine_id", "hardware_tier", "pacing",
                  "quantization", "requested_backend"):
        if not _is_nonempty_string(value.get(field)):
            errors.append(f"metadata_field_invalid:{field}")
    for field in ("corpus_sha256", "postprocessing_sha256", "model_sha256", "runtime_sha256"):
        if not isinstance(value.get(field), str) or not _HEX_64.fullmatch(value[field]):
            errors.append(f"metadata_field_invalid:{field}")
    if value.get("actual_backend") is not None and not _is_nonempty_string(value.get("actual_backend")):
        errors.append("metadata_field_invalid:actual_backend")
    timing = value.get("timing")
    if timing is not None:
        if not isinstance(timing, dict):
            errors.append("timing_not_object_or_null")
        else:
            if set(timing) != TIMING_FIELDS:
                errors.append("timing_fields_invalid")
            if timing.get("definition") != TIMING_DEFINITION:
                errors.append("timing_definition_invalid")
            if not _is_nonempty_string(timing.get("clock")):
                errors.append("timing_clock_invalid")
            resolution = timing.get("resolution_ms")
            if _is_number(resolution) and not _timing_in_numeric_domain(resolution):
                errors.append("timing_numeric_domain_invalid")
            elif not _is_number(resolution) or Decimal(resolution) <= 0:
                errors.append("timing_resolution_invalid")
    return errors


def _load_run(path: Path, corpus_ids: set[str]) -> tuple[dict[str, Any], dict[str, dict[str, Any]]]:
    try:
        value = _strict_json(path.read_text(encoding="utf-8"))
    except _NestingTooDeep:
        raise ComparisonInputError(["input_nesting_too_deep"]) from None
    except _DuplicateKey:
        raise ComparisonInputError(["duplicate_json_key"]) from None
    except (OSError, UnicodeError):
        raise ComparisonInputError(["input_unreadable"]) from None
    except (json.JSONDecodeError, DecimalException, OverflowError, ValueError):
        raise ComparisonInputError(["input_invalid_json"]) from None
    errors: list[str] = []
    if not isinstance(value, dict):
        raise ComparisonInputError(["run_not_object"])
    if set(value) != TOP_LEVEL_FIELDS:
        errors.append("top_level_fields_invalid")
    if type(value.get("schema_version")) is not int or value["schema_version"] != SCHEMA_VERSION:
        errors.append("schema_version_invalid")
    metadata = value.get("metadata")
    errors.extend(_validate_metadata(metadata))
    rows = value.get("predictions")
    if not isinstance(rows, list):
        errors.append("predictions_not_array")
        rows = []
    predictions: dict[str, dict[str, Any]] = {}
    for row in rows:
        if not isinstance(row, dict):
            errors.append("prediction_not_object")
            continue
        if not set(row).issubset(PREDICTION_FIELDS):
            errors.append("prediction_unknown_fields")
        ident = row.get("id")
        if not _is_nonempty_string(ident):
            errors.append("prediction_id_invalid")
            continue
        if ident in predictions:
            errors.append("duplicate_prediction_id")
        if ident not in corpus_ids:
            errors.append("unknown_prediction_id")
        status = row.get("status")
        if status not in ("success", "failure"):
            errors.append("prediction_status_invalid")
        text = row.get("text")
        if status == "success" and not isinstance(text, str):
            errors.append("success_text_invalid")
        if status == "failure" and text is not None:
            errors.append("failure_text_invalid")
        timing = row.get("speech_end_to_final_ms")
        if timing is not None:
            if _is_number(timing) and not _timing_in_numeric_domain(timing):
                errors.append("timing_numeric_domain_invalid")
            elif not _is_number(timing) or Decimal(timing) < 0:
                errors.append("speech_end_to_final_ms_invalid")
        predictions[ident] = row
    if errors:
        raise ComparisonInputError(errors)
    return metadata, predictions


def _load_corpus(path: Path) -> tuple[list[dict[str, Any]], dict[str, Fraction]]:
    strict_errors: list[str] = []
    try:
        for raw in path.read_text(encoding="utf-8").splitlines():
            if not raw.strip():
                continue
            try:
                value = _strict_json(raw)
            except _NestingTooDeep:
                strict_errors.append("corpus_nesting_too_deep")
                continue
            except _DuplicateKey:
                strict_errors.append("corpus_duplicate_json_key")
                continue
            except (json.JSONDecodeError, DecimalException, OverflowError, ValueError):
                strict_errors.append("corpus_invalid_json")
                continue
            if not isinstance(value, dict):
                strict_errors.append("corpus_record_not_object")
            elif set(value) != {"id", "audio_path", "reference", "category", "consent", "sha256"}:
                strict_errors.append("corpus_fields_invalid")
    except (OSError, UnicodeError):
        raise ComparisonInputError(["corpus_unreadable"]) from None
    if strict_errors:
        raise ComparisonInputError(strict_errors)
    corpus, validation_errors = benchmark.validate_corpus(path)
    if validation_errors:
        raise ComparisonInputError(["corpus_validation_failed"])
    durations: dict[str, Fraction] = {}
    for item in corpus:
        audio = (path.resolve().parent / item["audio_path"]).resolve()
        try:
            with wave.open(str(audio), "rb") as wav:
                durations[item["id"]] = Fraction(wav.getnframes(), wav.getframerate())
        except (OSError, wave.Error, ZeroDivisionError):
            raise ComparisonInputError(["corpus_wav_metadata_unavailable"]) from None
    return corpus, durations


def _availability(items: list[dict[str, Any]], predictions: dict[str, dict[str, Any]]) -> dict[str, int]:
    counts = {"success": 0, "failure": 0, "missing": 0}
    for item in items:
        prediction = predictions.get(item["id"])
        if prediction is None:
            counts["missing"] += 1
        else:
            counts[prediction["status"]] += 1
    return counts


def _population_errors(items: list[dict[str, Any]], predictions: dict[str, dict[str, Any]]) -> tuple[int, int]:
    reference_words = errors = 0
    for item in items:
        prediction = predictions[item["id"]]
        words = benchmark._words(item["reference"])
        reference_words += len(words)
        errors += benchmark.edit_distance(words, benchmark._words(prediction["text"]))
    return reference_words, errors


def _eligibility_reasons(availability: dict[str, int]) -> list[str]:
    reasons = []
    if availability["failure"]:
        reasons.append("failed_predictions")
    if availability["missing"]:
        reasons.append("missing_predictions")
    return reasons


def _percentile(values: list[Fraction], fraction: Fraction) -> Fraction | None:
    if not values:
        return None
    ordered = sorted(values)
    position = Fraction(len(ordered) - 1) * fraction
    low = position.numerator // position.denominator
    high = low if position.denominator == 1 else low + 1
    if low == high:
        return ordered[low]
    return ordered[low] + (ordered[high] - ordered[low]) * (position - low)


def _timing_summary(values: list[Fraction]) -> dict[str, str | None]:
    median = _percentile(values, Fraction(1, 2))
    p95 = _percentile(values, Fraction(19, 20))
    return {
        "median": _canonical_fraction(median) if median is not None else None,
        "p95": _canonical_fraction(p95) if p95 is not None else None,
    }


def _common_reasons(baseline: dict[str, Any], candidate: dict[str, Any], actual_hash: str) -> list[str]:
    reasons = [f"metadata_mismatch:{field}" for field in REQUIRED_EQUAL_METADATA if baseline[field] != candidate[field]]
    if baseline["corpus_sha256"].lower() != actual_hash or candidate["corpus_sha256"].lower() != actual_hash:
        reasons.append("corpus_sha256_mismatch_actual")
    return reasons


def _error_criterion(items: list[dict[str, Any]], baseline_predictions: dict[str, dict[str, Any]],
                     candidate_predictions: dict[str, dict[str, Any]], common: list[str],
                     multiplier: tuple[int, int], improvement: bool = False) -> dict[str, Any]:
    baseline_availability = _availability(items, baseline_predictions)
    candidate_availability = _availability(items, candidate_predictions)
    reasons = list(common) + _eligibility_reasons(baseline_availability) + _eligibility_reasons(candidate_availability)
    result: dict[str, Any] = {
        "status": "unavailable", "reasons": list(dict.fromkeys(reasons)),
        "reference_words": sum(len(benchmark._words(item["reference"])) for item in items),
        "baseline_errors": None, "candidate_errors": None,
        "baseline_availability": baseline_availability, "candidate_availability": candidate_availability,
    }
    if result["reference_words"] == 0:
        result["reasons"].append("empty_reference_population")
    if result["reasons"]:
        return result
    reference_words, baseline_errors = _population_errors(items, baseline_predictions)
    _, candidate_errors = _population_errors(items, candidate_predictions)
    result["reference_words"] = reference_words
    result["baseline_errors"] = baseline_errors
    result["candidate_errors"] = candidate_errors
    if improvement and baseline_errors == 0:
        result["reasons"].append("baseline_errors_zero")
        return result
    left, right = multiplier
    result["status"] = "pass" if left * candidate_errors <= right * baseline_errors else "fail"
    return result


def _latency_criterion(corpus: list[dict[str, Any]], baseline_predictions: dict[str, dict[str, Any]],
                      candidate_predictions: dict[str, dict[str, Any]], baseline_metadata: dict[str, Any],
                      candidate_metadata: dict[str, Any], common: list[str]) -> dict[str, Any]:
    speech = [item for item in corpus if benchmark._words(item["reference"])]
    baseline_availability = _availability(speech, baseline_predictions)
    candidate_availability = _availability(speech, candidate_predictions)
    reasons = list(common)
    if not speech:
        reasons.append("empty_speech_population")
    if baseline_metadata["actual_backend"] is None or candidate_metadata["actual_backend"] is None:
        reasons.append("actual_backend_unknown")
    baseline_timing = baseline_metadata["timing"]
    candidate_timing = candidate_metadata["timing"]
    if baseline_timing is None or candidate_timing is None:
        reasons.append("timing_metadata_missing")
    elif baseline_timing != candidate_timing:
        reasons.append("timing_metadata_mismatch")
    reasons.extend(_eligibility_reasons(baseline_availability))
    reasons.extend(_eligibility_reasons(candidate_availability))
    baseline_values: list[Fraction] = []
    candidate_values: list[Fraction] = []
    complete_timings = True
    if not _eligibility_reasons(baseline_availability) and not _eligibility_reasons(candidate_availability):
        for item in speech:
            baseline_value = baseline_predictions[item["id"]].get("speech_end_to_final_ms")
            candidate_value = candidate_predictions[item["id"]].get("speech_end_to_final_ms")
            if baseline_value is None or candidate_value is None:
                reasons.append("speech_end_to_final_timing_missing")
                complete_timings = False
            else:
                baseline_values.append(_as_fraction(baseline_value))
                candidate_values.append(_as_fraction(candidate_value))
    if not complete_timings:
        baseline_values.clear()
        candidate_values.clear()
    result: dict[str, Any] = {
        "status": "unavailable", "reasons": list(dict.fromkeys(reasons)), "sample_count": len(speech),
        "baseline_availability": baseline_availability, "candidate_availability": candidate_availability,
        "baseline_timing_ms": _timing_summary(baseline_values),
        "candidate_timing_ms": _timing_summary(candidate_values),
        "timing_claims": {
            "definition": TIMING_DEFINITION,
            "clock_claim_supplied": baseline_timing is not None and candidate_timing is not None,
            "resolution_ms": {
                "baseline": _canonical_decimal(Decimal(baseline_timing["resolution_ms"])) if baseline_timing else None,
                "candidate": _canonical_decimal(Decimal(candidate_timing["resolution_ms"])) if candidate_timing else None,
            },
        },
    }
    if result["reasons"]:
        return result
    baseline_median = _percentile(baseline_values, Fraction(1, 2))
    candidate_median = _percentile(candidate_values, Fraction(1, 2))
    if baseline_median is None or baseline_median <= 0:
        result["reasons"].append("baseline_median_not_positive")
        return result
    result["status"] = "pass" if 10 * candidate_median <= 7 * baseline_median else "fail"
    return result


def combine_improvements(domain_status: str, latency_status: str) -> dict[str, Any]:
    if "pass" in (domain_status, latency_status):
        return {"status": "pass", "reasons": []}
    if domain_status == latency_status == "fail":
        return {"status": "fail", "reasons": []}
    if domain_status == "fail":
        reason = "domain_failed_latency_unavailable"
    elif latency_status == "fail":
        reason = "latency_failed_domain_unavailable"
    else:
        reason = "both_improvement_branches_unavailable"
    return {"status": "unavailable", "reasons": [reason]}


def _no_speech_criterion(corpus: list[dict[str, Any]], durations: dict[str, Fraction],
                         baseline_predictions: dict[str, dict[str, Any]], candidate_predictions: dict[str, dict[str, Any]],
                         common: list[str]) -> dict[str, Any]:
    silence = [item for item in corpus if item["category"] == "silence"]
    baseline_availability = _availability(silence, baseline_predictions)
    candidate_availability = _availability(silence, candidate_predictions)
    exposure = sum((durations[item["id"]] for item in silence), Fraction(0))
    reasons = list(common)
    if any(benchmark._words(item["reference"]) for item in silence):
        reasons.append("nonempty_silence_reference")
    if not silence:
        reasons.append("empty_no_speech_population")
    if exposure <= 0:
        reasons.append("no_speech_exposure_not_positive")
    reasons.extend(_eligibility_reasons(baseline_availability))
    reasons.extend(_eligibility_reasons(candidate_availability))
    baseline_hallucinations = candidate_hallucinations = None
    if not _eligibility_reasons(baseline_availability) and not _eligibility_reasons(candidate_availability):
        baseline_hallucinations = sum(bool(benchmark._words(baseline_predictions[item["id"]]["text"])) for item in silence)
        candidate_hallucinations = sum(bool(benchmark._words(candidate_predictions[item["id"]]["text"])) for item in silence)
    result = {
        "status": "unavailable", "reasons": list(dict.fromkeys(reasons)), "item_count": len(silence),
        "exposure_seconds": _canonical_fraction(exposure), "baseline_availability": baseline_availability,
        "candidate_availability": candidate_availability, "baseline_hallucinations": baseline_hallucinations,
        "candidate_hallucinations": candidate_hallucinations,
        "baseline_evaluated": baseline_availability["success"],
        "candidate_evaluated": candidate_availability["success"],
    }
    if not result["reasons"]:
        result["status"] = "pass" if candidate_hallucinations <= baseline_hallucinations else "fail"
    return result


def _run_statistics(corpus: list[dict[str, Any]], predictions: dict[str, dict[str, Any]]) -> dict[str, Any]:
    categories: dict[str, dict[str, Any]] = {}
    total_words = total_word_errors = total_chars = total_char_errors = 0
    all_speech_complete = True
    empty_success = empty_failure = empty_missing = hallucinations = 0
    for category in benchmark.CATEGORIES:
        items = [item for item in corpus if item["category"] == category]
        availability = _availability(items, predictions)
        reference_words = word_errors = reference_chars = char_errors = 0
        for item in items:
            words = benchmark._words(item["reference"])
            normalized_reference = " ".join(words)
            prediction = predictions.get(item["id"])
            if words and (prediction is None or prediction["status"] != "success"):
                all_speech_complete = False
            if prediction is not None and prediction["status"] == "success" and words:
                normalized_hypothesis = " ".join(benchmark._words(prediction["text"]))
                reference_words += len(words)
                word_errors += benchmark.edit_distance(words, benchmark._words(prediction["text"]))
                reference_chars += len(normalized_reference)
                char_errors += benchmark.edit_distance(list(normalized_reference), list(normalized_hypothesis))
        total_words += reference_words
        total_word_errors += word_errors
        total_chars += reference_chars
        total_char_errors += char_errors
        categories[category] = {
            "corpus_count": len(items), **availability, "reference_words": reference_words,
            "word_errors": word_errors, "wer": _ratio(word_errors, reference_words),
            "normalized_cer": {"reference_characters": reference_chars, "errors": char_errors,
                               "rate": _ratio(char_errors, reference_chars)},
            "gate_eligible": availability["failure"] == 0 and availability["missing"] == 0,
        }
    for item in corpus:
        if benchmark._words(item["reference"]):
            continue
        prediction = predictions.get(item["id"])
        if prediction is None:
            empty_missing += 1
        elif prediction["status"] == "failure":
            empty_failure += 1
        else:
            empty_success += 1
            hallucinations += bool(benchmark._words(prediction["text"]))
    return {
        "prediction_counts": _availability(corpus, predictions),
        "weighted_wer": {"reference_words": total_words, "errors": total_word_errors,
                         "rate": _ratio(total_word_errors, total_words), "gate_eligible": all_speech_complete},
        "normalized_cer": {"reference_characters": total_chars, "errors": total_char_errors,
                           "rate": _ratio(total_char_errors, total_chars), "gate_eligible": all_speech_complete},
        "per_category": categories,
        "empty_reference_hallucinations": {
            "successful": empty_success, "failure": empty_failure, "missing": empty_missing,
            "hallucination_count": hallucinations, "gate_eligible": empty_failure == 0 and empty_missing == 0,
        },
    }


def _corpus_diagnostics(corpus: list[dict[str, Any]], durations: dict[str, Fraction]) -> dict[str, Any]:
    category_counts = Counter(item["category"] for item in corpus)
    hashes = Counter(item["sha256"].lower() for item in corpus)
    duplicate_groups = [count for count in hashes.values() if count > 1]
    duration_bounds: dict[str, dict[str, Any]] = {}
    for category, minimum, maximum in (("short", Decimal("0.5"), Decimal("10")),
                                       ("long", Decimal("30"), Decimal("300"))):
        values = [durations[item["id"]] for item in corpus if item["category"] == category]
        duration_bounds[category] = {
            "minimum_seconds": _canonical_decimal(minimum), "maximum_seconds": _canonical_decimal(maximum),
            "below_minimum_count": sum(value < _as_fraction(minimum) for value in values),
            "above_maximum_count": sum(value > _as_fraction(maximum) for value in values),
        }
    counts = {category: category_counts.get(category, 0) for category in benchmark.CATEGORIES}
    return {
        "record_count": len(corpus), "required_total": 500, "category_counts": counts,
        "minimums": CATEGORY_MINIMUMS,
        "coverage_sufficient": len(corpus) >= 500 and all(counts[name] >= minimum for name, minimum in CATEGORY_MINIMUMS.items()),
        "duplicate_audio_hashes": {"group_count": len(duplicate_groups), "record_count": sum(duplicate_groups)},
        "duration_bounds": duration_bounds, "adequacy": "not_independently_verified",
        "duplicate_samples_prove_independent_utterances": False,
    }


def compare_files(corpus_path: Path, baseline_path: Path, candidate_path: Path) -> dict[str, Any]:
    corpus_path = Path(corpus_path)
    corpus, durations = _load_corpus(corpus_path)
    corpus_ids = {item["id"] for item in corpus}
    baseline_metadata, baseline_predictions = _load_run(Path(baseline_path), corpus_ids)
    candidate_metadata, candidate_predictions = _load_run(Path(candidate_path), corpus_ids)
    actual_hash = benchmark._sha256(corpus_path).lower()
    common = _common_reasons(baseline_metadata, candidate_metadata, actual_hash)
    ordinary = _error_criterion(
        [item for item in corpus if item["category"] == "short"], baseline_predictions, candidate_predictions,
        common, (100, 103),
    )
    domain = _error_criterion(
        [item for item in corpus if item["category"] in ("vocabulary", "technical")],
        baseline_predictions, candidate_predictions, common, (100, 90), improvement=True,
    )
    latency = _latency_criterion(
        corpus, baseline_predictions, candidate_predictions, baseline_metadata, candidate_metadata, common,
    )
    improvement_or = combine_improvements(domain["status"], latency["status"])
    improvement_or["branch_reasons"] = {"domain": domain["reasons"], "latency": latency["reasons"]}
    report = {
        "schema_version": SCHEMA_VERSION,
        "release_gate_status": "not_evaluated",
        "measurement_provenance": "supplied_not_independently_verified",
        "comparison_variables": {
            "model_sha256_differs": baseline_metadata["model_sha256"] != candidate_metadata["model_sha256"],
            "runtime_sha256_differs": baseline_metadata["runtime_sha256"] != candidate_metadata["runtime_sha256"],
            "quantization_differs": baseline_metadata["quantization"] != candidate_metadata["quantization"],
            "requested_backend_differs": baseline_metadata["requested_backend"] != candidate_metadata["requested_backend"],
            "actual_backend_differs": baseline_metadata["actual_backend"] != candidate_metadata["actual_backend"],
        },
        "corpus_diagnostics": _corpus_diagnostics(corpus, durations),
        "runs": {
            "baseline": _run_statistics(corpus, baseline_predictions),
            "candidate": _run_statistics(corpus, candidate_predictions),
        },
        "criteria": {
            "ordinary_short_nonregression": ordinary,
            "domain_improvement": domain,
            "latency_improvement": latency,
            "improvement_or": improvement_or,
            "no_speech_nonregression": _no_speech_criterion(
                corpus, durations, baseline_predictions, candidate_predictions, common,
            ),
        },
        "unavailable_metrics": {
            "proper_noun_custom_term": "pending_frozen_annotations_and_alignment",
            "punctuation_capitalization": "pending_frozen_annotations_and_alignment",
            "stable_partial": "unmeasured",
            "resources": "unmeasured",
        },
        "external_acceptance_gates": [
            "real_consented_held_out_corpus", "independent_corpus_adequacy_review",
            "model_and_runtime_rights", "two_tier_real_hardware", "final_msix_installation",
            "resource_and_battery_measurement", "1000_session_lifecycle",
        ],
        "automatic_model_selection": False,
    }
    return report


def write_report(corpus: Path, baseline: Path, candidate: Path, output: Path) -> None:
    paths = [Path(corpus).resolve(), Path(baseline).resolve(), Path(candidate).resolve()]
    resolved_output = Path(output).resolve()
    if resolved_output in paths:
        raise ComparisonInputError(["output_input_path_collision"])
    if Path(output).exists():
        raise ComparisonInputError(["output_already_exists"])
    report = compare_files(Path(corpus), Path(baseline), Path(candidate))
    try:
        Path(output).parent.mkdir(parents=True, exist_ok=True)
        with Path(output).open("x", encoding="utf-8", newline="\n") as stream:
            json.dump(report, stream, ensure_ascii=False, allow_nan=False, indent=2, sort_keys=True)
            stream.write("\n")
    except FileExistsError:
        raise ComparisonInputError(["output_already_exists"]) from None
    except OSError:
        raise ComparisonInputError(["output_write_failed"]) from None
