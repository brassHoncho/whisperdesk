"""Offline corpus validation and scoring for the WhisperDesk ASR benchmark."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import sys
import wave
from pathlib import Path
from typing import Any

CATEGORIES = ("short", "punctuation", "vocabulary", "technical", "command", "noisy", "long", "silence")
_WORD = re.compile(r"[\w]+(?:'[\w]+)*", re.UNICODE)


def _read_jsonl(path: Path) -> tuple[list[tuple[int, dict[str, Any] | None]], list[str]]:
    rows: list[tuple[int, dict[str, Any] | None]] = []
    errors: list[str] = []
    try:
        with path.open("r", encoding="utf-8") as stream:
            for line_no, raw in enumerate(stream, 1):
                if not raw.strip():
                    continue
                try:
                    value = json.loads(raw)
                except json.JSONDecodeError as exc:
                    errors.append(f"line {line_no}: invalid JSON ({exc.msg})")
                    rows.append((line_no, None))
                    continue
                if not isinstance(value, dict):
                    errors.append(f"line {line_no}: record must be a JSON object")
                    rows.append((line_no, None))
                else:
                    rows.append((line_no, value))
    except OSError as exc:
        errors.append(f"{path}: cannot read file ({exc})")
    return rows, errors


def _in_corpus(path: Path, corpus_dir: Path) -> bool:
    try:
        path.relative_to(corpus_dir)
        return True
    except ValueError:
        return False


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def validate_corpus(path: Path) -> tuple[list[dict[str, Any]], list[str]]:
    corpus_dir = path.resolve().parent
    rows, errors = _read_jsonl(path)
    records: list[dict[str, Any]] = []
    seen: set[str] = set()
    for line_no, record in rows:
        if record is None:
            continue
        ident = record.get("id")
        label = f"line {line_no}" if not isinstance(ident, str) else f"line {line_no}/id {ident}"
        if not isinstance(ident, str) or not ident.strip():
            errors.append(f"{label}: id must be a nonempty string")
        elif ident in seen:
            errors.append(f"{label}: duplicate id")
        else:
            seen.add(ident)
        audio = record.get("audio_path")
        resolved: Path | None = None
        if not isinstance(audio, str) or not audio:
            errors.append(f"{label}: audio_path must be a relative string")
        else:
            candidate = Path(audio)
            if candidate.is_absolute():
                errors.append(f"{label}: audio_path must be relative")
            else:
                resolved = (corpus_dir / candidate).resolve()
                if not _in_corpus(resolved, corpus_dir):
                    errors.append(f"{label}: audio_path escapes corpus directory")
                elif not resolved.is_file():
                    errors.append(f"{label}: audio file does not exist: {audio}")
                else:
                    try:
                        with wave.open(str(resolved), "rb") as wav:
                            valid_format = (wav.getnchannels() == 1 and wav.getsampwidth() == 2 and
                                             wav.getframerate() == 16000 and wav.getcomptype() == "NONE")
                        if not valid_format:
                            errors.append(f"{label}: audio must be 16-kHz mono PCM16 WAV")
                    except (OSError, wave.Error):
                        errors.append(f"{label}: audio is not a readable WAV file")
        reference = record.get("reference")
        if not isinstance(reference, str):
            errors.append(f"{label}: reference must be a string")
        category = record.get("category")
        if category not in CATEGORIES:
            errors.append(f"{label}: category must be one of {', '.join(CATEGORIES)}")
        if record.get("consent") is not True:
            errors.append(f"{label}: consent must be true")
        expected = record.get("sha256")
        if not isinstance(expected, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", expected):
            errors.append(f"{label}: sha256 must be 64 hexadecimal characters")
        elif resolved is not None and resolved.is_file() and _in_corpus(resolved, corpus_dir):
            try:
                if _sha256(resolved).lower() != expected.lower():
                    errors.append(f"{label}: sha256 does not match audio file")
            except OSError as exc:
                errors.append(f"{label}: cannot hash audio ({exc})")
        records.append(record)
    if not records:
        errors.append("corpus: at least one record is required")
    return records, errors


def _words(text: str) -> list[str]:
    # Treat typographic and ASCII apostrophes as the same contraction marker.
    return [match.group(0).casefold() for match in _WORD.finditer(text.replace("\u2019", "'"))]


def edit_distance(reference: list[str], hypothesis: list[str]) -> int:
    previous = list(range(len(hypothesis) + 1))
    for i, ref_word in enumerate(reference, 1):
        current = [i]
        for j, hyp_word in enumerate(hypothesis, 1):
            current.append(min(current[-1] + 1, previous[j] + 1, previous[j - 1] + (ref_word != hyp_word)))
        previous = current
    return previous[-1]


def _percentile(values: list[float], fraction: float) -> float | None:
    if not values:
        return None
    ordered = sorted(values)
    position = (len(ordered) - 1) * fraction
    low = math.floor(position)
    high = math.ceil(position)
    if low == high:
        return ordered[low]
    return ordered[low] + (ordered[high] - ordered[low]) * (position - low)


def load_predictions(path: Path, corpus_ids: set[str]) -> tuple[dict[str, dict[str, Any]], list[str]]:
    rows, errors = _read_jsonl(path)
    predictions: dict[str, dict[str, Any]] = {}
    for line_no, record in rows:
        if record is None:
            continue
        ident = record.get("id")
        label = f"line {line_no}" if not isinstance(ident, str) else f"line {line_no}/id {ident}"
        if not isinstance(ident, str) or not ident:
            errors.append(f"{label}: id must be a nonempty string")
            continue
        if ident in predictions:
            errors.append(f"{label}: duplicate prediction id")
        if ident not in corpus_ids:
            errors.append(f"{label}: unknown prediction id")
        text = record.get("text")
        if not isinstance(text, str):
            errors.append(f"{label}: text must be a string")
        elapsed = record.get("elapsed_ms")
        if not isinstance(elapsed, (int, float)) or isinstance(elapsed, bool) or not math.isfinite(elapsed) or elapsed < 0:
            errors.append(f"{label}: elapsed_ms must be a finite nonnegative number")
        partial = record.get("first_partial_ms")
        if partial is not None and (not isinstance(partial, (int, float)) or isinstance(partial, bool) or not math.isfinite(partial) or partial < 0):
            errors.append(f"{label}: first_partial_ms must be a finite nonnegative number")
        predictions[ident] = record
    missing = sorted(corpus_ids - predictions.keys())
    if missing:
        errors.append("predictions: missing ids: " + ", ".join(missing))
    return predictions, errors


def score(corpus: list[dict[str, Any]], predictions: dict[str, dict[str, Any]]) -> dict[str, Any]:
    category: dict[str, dict[str, Any]] = {name: {"count": 0, "reference_words": 0, "errors": 0, "wer": None} for name in CATEGORIES}
    total_words = total_errors = hallucinations = 0
    elapsed = []
    for item in corpus:
        ident = item["id"]
        ref_words = _words(item["reference"])
        hyp_words = _words(predictions[ident]["text"])
        edits = edit_distance(ref_words, hyp_words)
        bucket = category[item["category"]]
        bucket["count"] += 1
        bucket["reference_words"] += len(ref_words)
        # Empty-reference clips are evaluated as hallucination cases separately;
        # their insertion count must not distort denominator-based WER.
        if ref_words:
            bucket["errors"] += edits
            total_words += len(ref_words)
            total_errors += edits
        if not ref_words and hyp_words:
            hallucinations += 1
        elapsed.append(float(predictions[ident]["elapsed_ms"]))
    for bucket in category.values():
        if bucket["reference_words"]:
            bucket["wer"] = bucket["errors"] / bucket["reference_words"]
    return {
        "release_gate_status": "not_evaluated",
        "clip_count": len(corpus),
        "prediction_count": len(predictions),
        "total_reference_words": total_words,
        "aggregate_wer": total_errors / total_words if total_words else None,
        "per_category": category,
        "hallucination_count": hallucinations,
        "timing_ms": {"median": _percentile(elapsed, 0.5), "p95": _percentile(elapsed, 0.95)},
        "category_counts": {name: bucket["count"] for name, bucket in category.items()},
        "sample_availability": {"minimum_records": 500, "available": len(corpus) >= 500, "is_certification": False},
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Validate and score an offline WhisperDesk ASR corpus")
    sub = parser.add_subparsers(dest="command", required=True)
    validate_parser = sub.add_parser("validate")
    validate_parser.add_argument("corpus", type=Path)
    score_parser = sub.add_parser("score")
    score_parser.add_argument("corpus", type=Path)
    score_parser.add_argument("predictions", type=Path)
    score_parser.add_argument("--output", required=True, type=Path)
    compare_parser = sub.add_parser("compare")
    compare_parser.add_argument("corpus", type=Path)
    compare_parser.add_argument("baseline", type=Path)
    compare_parser.add_argument("candidate", type=Path)
    compare_parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args(argv)
    if args.command == "compare":
        from benchmark_compare import ComparisonInputError, write_report

        try:
            write_report(args.corpus, args.baseline, args.candidate, args.output)
        except ComparisonInputError as exc:
            print("\n".join(f"compare: {reason}" for reason in exc.reasons), file=sys.stderr)
            return 1
        except (ArithmeticError, RecursionError, ValueError):
            print("compare: input_processing_failed", file=sys.stderr)
            return 1
        print("wrote comparison report")
        return 0
    corpus, errors = validate_corpus(args.corpus)
    if args.command == "validate":
        if errors:
            print("\n".join(errors), file=sys.stderr)
            return 1
        print(f"valid corpus: {len(corpus)} records")
        return 0
    # Do not inspect predictions or index malformed corpus records. Besides
    # being clearer for callers, this prevents missing/non-string IDs from
    # becoming KeyError or unhashable-value tracebacks.
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    predictions, prediction_errors = load_predictions(args.predictions, {item["id"] for item in corpus})
    errors.extend(prediction_errors)
    if errors:
        print("\n".join(errors), file=sys.stderr)
        return 1
    report = score(corpus, predictions)
    try:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        with args.output.open("w", encoding="utf-8", newline="\n") as stream:
            json.dump(report, stream, ensure_ascii=False, allow_nan=False, indent=2, sort_keys=True)
            stream.write("\n")
    except OSError as exc:
        print(f"{args.output}: cannot write report ({exc})", file=sys.stderr)
        return 1
    print(f"wrote report: {args.output}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
