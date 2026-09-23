"""Strict offline annotation-aware ASR quality and edit-linkage metrics.

This module deliberately reads corpus metadata and supplied text only.  In
particular, it never calls the WAV-validating benchmark corpus loader.
"""

from __future__ import annotations

from array import array
from dataclasses import dataclass, field
from decimal import Decimal, DecimalException
from fractions import Fraction
import hashlib
import json
from pathlib import Path
import sys
import unicodedata
from typing import Any, Iterable


UNICODE_VERSION = unicodedata.unidata_version
MAX_FILE_BYTES = 128 * 1024 * 1024
MAX_ITEMS = 10_000
MAX_TEXT_SCALARS = 32_768
MAX_ATOMS = 4_096
MAX_DP_CELLS = 4_000_000
MAX_SITE_TRANSITIONS = 50_000_000
MAX_BUILD_TRANSITIONS = 100_000_000
MAX_DEPTH = 16
MAX_TERM_PER_ITEM = 4_096
MAX_TERM_PER_DOCUMENT = 40_000
CATEGORIES = {"short", "punctuation", "vocabulary", "technical", "command", "noisy", "long", "silence"}
TERM_CLASSES = ("proper_noun", "custom_vocabulary")
_HEX = set("0123456789abcdef")
_RUN_FIELDS = {"schema_version", "metadata", "predictions"}
_METADATA_FIELDS = {
    "corpus_version", "corpus_sha256", "evaluation_split", "postprocessing_sha256", "machine_id",
    "hardware_tier", "pacing", "model_sha256", "runtime_sha256", "quantization", "requested_backend",
    "actual_backend", "timing",
}
_PREDICTION_FIELDS = {"id", "status", "text", "speech_end_to_final_ms"}
_REQUIRED_EQUAL = ("corpus_version", "corpus_sha256", "evaluation_split", "postprocessing_sha256", "machine_id", "hardware_tier", "pacing")
_EDIT_EQUAL = tuple(field for field in _REQUIRED_EQUAL if field != "postprocessing_sha256") + ("model_sha256", "runtime_sha256", "quantization", "requested_backend", "actual_backend")


class InputError(ValueError):
    """Sanitized, finite input errors intended for public CLI diagnostics."""

    def __init__(self, reasons: Iterable[str]) -> None:
        self.reasons = sorted(set(reasons))[:20]
        super().__init__(self.reasons[0] if self.reasons else "input_invalid")


class _DuplicateKey(ValueError):
    pass


class _NestingTooDeep(ValueError):
    pass


def _object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise _DuplicateKey()
        result[key] = value
    return result


def _constant(_: str) -> None:
    raise ValueError()


def _has_bad_scalar(value: Any, depth: int = 0) -> bool:
    if depth > MAX_DEPTH:
        raise _NestingTooDeep()
    if isinstance(value, str):
        return any(0xD800 <= ord(char) <= 0xDFFF for char in value)
    if isinstance(value, list):
        return any(_has_bad_scalar(item, depth + 1) for item in value)
    if isinstance(value, dict):
        return any(_has_bad_scalar(key, depth + 1) or _has_bad_scalar(item, depth + 1)
                   for key, item in value.items())
    return False


def _strict_json(raw: bytes, code: str) -> Any:
    if raw.startswith(b"\xef\xbb\xbf"):
        raw = raw[3:]
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise InputError([f"{code}_invalid_utf8"]) from exc
    try:
        # Bound nesting, strings, arrays, and numeric tokens before constructing
        # an object graph. The selected bytes are read once under the file cap.
        stack: list[int] = []
        index = 0
        while index < len(text):
            character = text[index]
            if character == '"':
                index += 1
                scalar_count = 0
                while index < len(text) and text[index] != '"':
                    scalar_count += 1
                    if scalar_count > MAX_TEXT_SCALARS:
                        raise InputError([f"{code}_string_limit"])
                    if text[index] == "\\":
                        if text[index:index + 2] == "\\u":
                            digits = text[index + 2:index + 6]
                            if len(digits) != 4 or any(char not in "0123456789abcdefABCDEF" for char in digits):
                                raise ValueError()
                            scalar = int(digits, 16)
                            index += 6
                            if 0xD800 <= scalar <= 0xDBFF and text[index:index + 2] == "\\u":
                                low = text[index + 2:index + 6]
                                if len(low) == 4 and all(char in "0123456789abcdefABCDEF" for char in low) and 0xDC00 <= int(low, 16) <= 0xDFFF:
                                    index += 6
                        else:
                            index += 2
                    else:
                        index += 1
            elif character in "[{":
                stack.append(0)
                if len(stack) > MAX_DEPTH:
                    raise _NestingTooDeep()
            elif character in "]}":
                if stack:
                    stack.pop()
            elif character == "," and stack:
                stack[-1] += 1
                if stack[-1] >= max(MAX_ITEMS, MAX_TERM_PER_ITEM, 64):
                    raise InputError([f"{code}_item_limit"])
            index += 1
        def integer(token: str) -> int:
            if len(token.lstrip("-")) > 128:
                raise InputError(["timing_numeric_domain_invalid"])
            return int(token)
        def decimal(token: str) -> Decimal:
            if len(token) > 256:
                raise InputError(["timing_numeric_domain_invalid"])
            value = Decimal(token)
            if not _decimal_ok(value):
                raise InputError(["timing_numeric_domain_invalid"])
            return value
        value = json.loads(text, object_pairs_hook=_object, parse_constant=_constant, parse_float=decimal, parse_int=integer)
        if _has_bad_scalar(value):
            raise InputError([f"{code}_invalid_scalar"])
        return value
    except InputError:
        raise
    except _DuplicateKey as exc:
        raise InputError(["duplicate_json_key"]) from exc
    except _NestingTooDeep as exc:
        raise InputError([f"{code}_nesting_too_deep"]) from exc
    except (json.JSONDecodeError, ValueError, RecursionError, DecimalException) as exc:
        raise InputError([f"{code}_invalid_json"]) from exc


def _read_bytes(path: Path, code: str) -> bytes:
    try:
        with Path(path).open("rb") as stream:
            raw = stream.read(MAX_FILE_BYTES + 1)
    except (OSError, ValueError) as exc:
        raise InputError([f"{code}_unreadable"]) from exc
    if len(raw) > MAX_FILE_BYTES:
        raise InputError([f"{code}_too_large"])
    return raw


def _is_string(value: Any, minimum: int = 0, maximum: int = MAX_TEXT_SCALARS, controls: bool = False) -> bool:
    if not isinstance(value, str) or not minimum <= len(value) <= maximum:
        return False
    return not controls or bool(value.strip()) and not any(unicodedata.category(char) == "Cc" for char in value)


def _hash(value: Any) -> bool:
    return isinstance(value, str) and len(value) == 64 and set(value) <= _HEX


def _integer(value: Any, minimum: int = 0, maximum: int | None = None) -> bool:
    return isinstance(value, int) and not isinstance(value, bool) and value >= minimum and (maximum is None or value <= maximum)


def _safe_audio_path(value: Any, corpus_parent: Path) -> bool:
    if not _is_string(value, 1, 1024, True) or "\\" in value or value.startswith("/") or ":" in value:
        return False
    parts = value.split("/")
    return all(part not in ("", ".", "..") and not part.endswith((".", " ")) for part in parts)


@dataclass(frozen=True)
class CorpusItem:
    ident: str
    reference: str
    category: str


@dataclass(frozen=True)
class Atom:
    key: str
    lexical: bool
    signature: str


def _json_lines(text: str) -> Iterable[str]:
    # Avoid allocating a list for arbitrarily many blank lines. Unicode line
    # separators inside JSON strings are content, not JSONL delimiters.
    start = 0
    while start < len(text):
        end = text.find("\n", start)
        if end == -1:
            yield text[start:]
            return
        yield text[start:end]
        start = end + 1


def _load_corpus(path: Path) -> tuple[list[CorpusItem], bytes, str]:
    raw = _read_bytes(path, "corpus")
    if raw.startswith(b"\xef\xbb\xbf"):
        raw_text = raw[3:]
    else:
        raw_text = raw
    try:
        text = raw_text.decode("utf-8")
    except UnicodeDecodeError as exc:
        raise InputError(["corpus_invalid_utf8"]) from exc
    records: list[CorpusItem] = []
    seen: set[str] = set()
    for line in _json_lines(text):
        if not line.strip():
            continue
        value = _strict_json(line.encode("utf-8"), "corpus")
        if not isinstance(value, dict) or set(value) != {"id", "audio_path", "reference", "category", "consent", "sha256"}:
            raise InputError(["corpus_schema_invalid"])
        ident = value["id"]
        if not _is_string(ident, 1, 256, True) or ident in seen:
            raise InputError(["corpus_id_invalid"])
        if not _safe_audio_path(value["audio_path"], path.parent):
            raise InputError(["corpus_audio_path_invalid"])
        if not _is_string(value["reference"], 0, MAX_TEXT_SCALARS) or not isinstance(value["category"], str) or value["category"] not in CATEGORIES or value["consent"] is not True or not _hash(value["sha256"]):
            raise InputError(["corpus_schema_invalid"])
        seen.add(ident)
        records.append(CorpusItem(ident, value["reference"], value["category"]))
        if len(records) > MAX_ITEMS:
            raise InputError(["corpus_item_limit"])
    if not records:
        raise InputError(["corpus_empty"])
    return records, raw, hashlib.sha256(raw).hexdigest()


def _decimal_ok(value: Any, positive: bool = False) -> bool:
    if isinstance(value, bool) or value is None:
        return False
    if isinstance(value, int):
        return len(str(abs(value))) <= 128 and (value > 0 if positive else value >= 0)
    if not isinstance(value, Decimal) or not value.is_finite():
        return False
    digits = value.as_tuple().digits
    exponent = value.as_tuple().exponent
    if len(digits) > 128 or exponent < -1000 or exponent > 1000:
        return False
    return value > 0 if positive else value >= 0


def _metadata(value: Any) -> dict[str, Any]:
    if not isinstance(value, dict) or set(value) != _METADATA_FIELDS:
        raise InputError(["metadata_schema_invalid"])
    for field in ("corpus_version", "evaluation_split", "machine_id", "hardware_tier", "pacing", "quantization", "requested_backend"):
        if not _is_string(value[field], 1, 256, True):
            raise InputError(["metadata_field_invalid"])
    for field in ("corpus_sha256", "postprocessing_sha256", "model_sha256", "runtime_sha256"):
        if not _hash(value[field]):
            raise InputError(["metadata_hash_invalid"])
    if value["actual_backend"] is not None and not _is_string(value["actual_backend"], 1, 256, True):
        raise InputError(["metadata_field_invalid"])
    timing = value["timing"]
    if timing is not None:
        if not isinstance(timing, dict) or set(timing) != {"definition", "clock", "resolution_ms"} or timing["definition"] != "annotated-speech-end-to-final-v1" or not _is_string(timing["clock"], 1, 256, True) or not _decimal_ok(timing["resolution_ms"], True):
            raise InputError(["timing_schema_invalid"])
    return value


@dataclass(frozen=True)
class Run:
    metadata: dict[str, Any]
    rows: dict[str, tuple[str, str | None]]
    raw_sha256: str


def _load_run(path: Path, ids: set[str]) -> Run:
    raw = _read_bytes(path, "run")
    value = _strict_json(raw, "run")
    if not isinstance(value, dict) or set(value) != _RUN_FIELDS or type(value.get("schema_version")) is not int or value["schema_version"] != 1:
        raise InputError(["run_schema_invalid"])
    metadata = _metadata(value.get("metadata"))
    rows_value = value.get("predictions")
    if not isinstance(rows_value, list) or len(rows_value) > MAX_ITEMS:
        raise InputError(["prediction_schema_invalid"])
    rows: dict[str, tuple[str, str | None]] = {}
    for row in rows_value:
        if not isinstance(row, dict) or not {"id", "status"} <= set(row) <= _PREDICTION_FIELDS:
            raise InputError(["prediction_schema_invalid"])
        ident, status, text, timing = row["id"], row["status"], row.get("text"), row.get("speech_end_to_final_ms")
        if not _is_string(ident, 1, 256, True) or ident not in ids or ident in rows or status not in ("success", "failure"):
            raise InputError(["prediction_id_or_status_invalid"])
        if status == "success":
            if not _is_string(text, 0, MAX_TEXT_SCALARS):
                raise InputError(["prediction_text_invalid"])
        elif text is not None:
            raise InputError(["prediction_text_invalid"])
        if timing is not None and not _decimal_ok(timing):
            raise InputError(["timing_numeric_domain_invalid"])
        rows[ident] = (status, text)
    return Run(metadata, rows, hashlib.sha256(raw).hexdigest())


def _lexical(character: str) -> bool:
    return unicodedata.category(character)[0] in {"L", "M", "N"} or character == "_"


def _signature(raw: str) -> str:
    result: list[str] = []
    for source in raw:
        for expanded in source.casefold():
            if expanded.islower() or expanded.isupper() or unicodedata.category(expanded) == "Lt":
                category = unicodedata.category(source)
                result.append("T" if category == "Lt" else "U" if source.isupper() else "L" if source.islower() else "N")
    return "".join(result)


def atoms(text: str, *, enforce_limit: bool = True) -> list[Atom]:
    """Versioned NFC representation used by annotations; public and pure."""
    normalized = unicodedata.normalize("NFC", text)
    result: list[Atom] = []
    index = 0
    while index < len(normalized):
        character = normalized[index]
        if character.isspace():
            index += 1
            continue
        if _lexical(character):
            end = index + 1
            while end < len(normalized):
                candidate = normalized[end]
                if _lexical(candidate):
                    end += 1
                elif candidate in "\u0027\u2019" and end + 1 < len(normalized) and _lexical(normalized[end - 1]) and _lexical(normalized[end + 1]):
                    end += 1
                else:
                    break
            raw = normalized[index:end]
            key = "".join("'" if char == "\u2019" else char.casefold() for char in raw)
            result.append(Atom(key, True, _signature(raw)))
            index = end
        else:
            result.append(Atom(character, False, ""))
            index += 1
    if enforce_limit and len(result) > MAX_ATOMS:
        raise InputError(["atom_limit"])
    return result


def _lexical_and_gaps(text: str, *, enforce_limit: bool = True) -> tuple[list[Atom], list[str]]:
    sequence = atoms(text, enforce_limit=enforce_limit)
    lexical = [atom for atom in sequence if atom.lexical]
    gaps = [""] * (len(lexical) + 1)
    position = 0
    for atom in sequence:
        if atom.lexical:
            position += 1
        elif unicodedata.category(atom.key).startswith("P"):
            gaps[position] += atom.key
    return lexical, gaps


@dataclass
class Alignment:
    reference: list[Atom]
    hypothesis: list[Atom]
    width: int
    forward: array
    backward: array
    distance: int

    def at(self, values: array, i: int, j: int) -> int:
        return values[i * self.width + j]

    def edge(self, i: int, j: int, ni: int, nj: int) -> bool:
        if ni > len(self.reference) or nj > len(self.hypothesis):
            return False
        cost = 0 if ni == i + 1 and nj == j + 1 and self.reference[i].key == self.hypothesis[j].key else 1
        return self.at(self.forward, i, j) + cost + self.at(self.backward, ni, nj) == self.distance

    def transitions(self, i: int, j: int) -> Iterable[tuple[int, int]]:
        if i < len(self.reference) and j < len(self.hypothesis) and self.edge(i, j, i + 1, j + 1):
            yield i + 1, j + 1
        if i < len(self.reference) and self.edge(i, j, i + 1, j):
            yield i + 1, j
        if j < len(self.hypothesis) and self.edge(i, j, i, j + 1):
            yield i, j + 1


def _alignment(reference: list[Atom], hypothesis: list[Atom], budget: Budget | None = None) -> Alignment:
    cells = (len(reference) + 1) * (len(hypothesis) + 1)
    if cells > MAX_DP_CELLS or max(len(reference), len(hypothesis)) > MAX_ATOMS:
        raise InputError(["alignment_limit"])
    if budget is not None:
        budget.consume_build(6 * len(reference) * len(hypothesis) + 2 * (len(reference) + len(hypothesis) + 2))
    width = len(hypothesis) + 1
    forward = array("I", [0]) * cells
    backward = array("I", [0]) * cells
    for i in range(len(reference) + 1):
        forward[i * width] = i
    for j in range(len(hypothesis) + 1):
        forward[j] = j
    for i in range(1, len(reference) + 1):
        for j in range(1, len(hypothesis) + 1):
            diagonal = forward[(i - 1) * width + j - 1] + (reference[i - 1].key != hypothesis[j - 1].key)
            forward[i * width + j] = min(diagonal, forward[(i - 1) * width + j] + 1, forward[i * width + j - 1] + 1)
    for i in range(len(reference), -1, -1):
        backward[i * width + len(hypothesis)] = len(reference) - i
    for j in range(len(hypothesis), -1, -1):
        backward[len(reference) * width + j] = len(hypothesis) - j
    for i in range(len(reference) - 1, -1, -1):
        for j in range(len(hypothesis) - 1, -1, -1):
            diagonal = backward[(i + 1) * width + j + 1] + (reference[i].key != hypothesis[j].key)
            backward[i * width + j] = min(diagonal, backward[(i + 1) * width + j] + 1, backward[i * width + j + 1] + 1)
    return Alignment(reference, hypothesis, width, forward, backward, forward[-1])


@dataclass
class Budget:
    used: int = 0
    limit: int = field(default_factory=lambda: MAX_SITE_TRANSITIONS)
    construction_used: int = 0
    construction_limit: int = field(default_factory=lambda: MAX_BUILD_TRANSITIONS)

    def consume(self, amount: int) -> None:
        self.used += amount
        if self.used > self.limit:
            raise InputError(["alignment_limit"])

    def consume_build(self, amount: int) -> None:
        self.construction_used += amount
        if self.construction_used > self.construction_limit:
            raise InputError(["alignment_limit"])


def _term_outcome(alignment: Alignment, start: int, end: int, budget: Budget, *, mappings: list[int] | None = None) -> tuple[bool, bool]:
    """Return (possible_correct, possible_incorrect) over every optimal path."""
    width = len(alignment.hypothesis)
    span = end - start
    budget.consume(4 * (width + 1) * (span + 1))
    correct = False
    for j in range(width + 1):
        if alignment.at(alignment.forward, start, j) + alignment.at(alignment.backward, start, j) != alignment.distance:
            continue
        if j + span > width:
            continue
        good = True
        for offset in range(span):
            if alignment.reference[start + offset].key != alignment.hypothesis[j + offset].key or not alignment.edge(start + offset, j + offset, start + offset + 1, j + offset + 1):
                good = False
                break
        if good and alignment.at(alignment.forward, start, j) + alignment.at(alignment.backward, end, j + span) == alignment.distance:
            correct = True
            if mappings is None:
                break
            mappings.append(j)
    incorrect = False
    for i in range(start, end):
        for j in range(width + 1):
            for ni, nj in alignment.transitions(i, j):
                if i == start and ni == i and nj == j + 1:
                    continue  # insertion at the outer left boundary is allowed
                if ni == i + 1 and nj == j + 1 and alignment.reference[i].key == alignment.hypothesis[j].key:
                    continue
                incorrect = True
                break
            if incorrect:
                break
        if incorrect:
            break
    return correct, incorrect


def _case_outcome(alignment: Alignment, index: int, budget: Budget) -> tuple[set[bool], bool, bool]:
    budget.consume((len(alignment.hypothesis) + 1) * 4)
    outcomes: set[bool] = set()
    mappings = 0
    for j in range(len(alignment.hypothesis)):
        if alignment.reference[index].key == alignment.hypothesis[j].key and alignment.edge(index, j, index + 1, j + 1):
            outcomes.add(alignment.reference[index].signature == alignment.hypothesis[j].signature)
            mappings += 1
    unanchored = False
    for j in range(len(alignment.hypothesis) + 1):
        for ni, nj in alignment.transitions(index, j):
            if ni == index:
                continue  # An insertion does not consume the reference token.
            if not (ni == index + 1 and nj == j + 1 and j < len(alignment.hypothesis) and alignment.reference[index].key == alignment.hypothesis[j].key):
                unanchored = True
                break
        if unanchored:
            break
    return outcomes, unanchored, mappings > 1


def _path_without_sequence(alignment: Alignment, first: int, second: int | None) -> bool:
    """Whether an optimal path avoids the required equal-diagonal sequence."""
    # State 0 means no eligible first edge yet, 1 means it just used first,
    # and 2 is permanently non-anchored.  Boolean reachability is sufficient.
    rows, cols = len(alignment.reference), len(alignment.hypothesis)
    states = bytearray((rows + 1) * (cols + 1))
    states[0] = 1
    width = cols + 1
    for i in range(rows + 1):
        for j in range(cols + 1):
            bits = states[i * width + j]
            if not bits:
                continue
            for ni, nj in alignment.transitions(i, j):
                next_bits = 0
                if bits & 1:
                    if i == first and ni == i + 1 and nj == j + 1 and alignment.reference[i].key == alignment.hypothesis[j].key:
                        next_bits |= 2
                    elif ni > first:
                        next_bits |= 4
                    else:
                        next_bits |= 1
                if bits & 2:
                    if second is not None and i == second and ni == i + 1 and nj == j + 1 and alignment.reference[i].key == alignment.hypothesis[j].key:
                        pass  # anchored; omit it from the non-anchor machine
                    else:
                        next_bits |= 4
                if bits & 4:
                    next_bits |= 4
                states[ni * width + nj] |= next_bits
    return bool(states[-1])


def _punctuation_outcome(alignment: Alignment, boundary: int, gaps: list[str], budget: Budget) -> tuple[set[bool], bool, bool]:
    rows, cols = len(alignment.reference), len(alignment.hypothesis)
    budget.consume(4 * (rows + 1) * (cols + 1) + 2 * (cols + 1))
    if rows == 0:
        return ({gaps[0] == ""} if cols == 0 else set(), cols != 0, False)
    outcomes: set[bool] = set()
    mappings = 0
    if boundary == 0:
        if cols and alignment.reference[0].key == alignment.hypothesis[0].key and alignment.edge(0, 0, 1, 1):
            outcomes.add(gaps[0] == "")
            mappings = 1
        unanchored = any(edge != (1, 1) or not cols or alignment.reference[0].key != alignment.hypothesis[0].key for edge in alignment.transitions(0, 0))
        return outcomes, unanchored, False
    if boundary == rows:
        i, j = rows - 1, cols - 1
        if cols and alignment.reference[i].key == alignment.hypothesis[j].key and alignment.edge(i, j, rows, cols):
            outcomes.add(gaps[-1] == "")
            mappings = 1
        # Inspect every optimal incoming terminal edge. Prefix insertions are
        # harmless here, but an extra hypothesis token at the end is not.
        unanchored = (alignment.edge(rows - 1, cols, rows, cols) or
                      bool(cols and alignment.edge(rows, cols - 1, rows, cols)) or
                      bool(cols and alignment.reference[-1].key != alignment.hypothesis[-1].key and alignment.edge(rows - 1, cols - 1, rows, cols)))
        return outcomes, unanchored, False
    first, second = boundary - 1, boundary
    for j in range(cols - 1):
        if (alignment.reference[first].key == alignment.hypothesis[j].key and
                alignment.reference[second].key == alignment.hypothesis[j + 1].key and
                alignment.edge(first, j, first + 1, j + 1) and alignment.edge(second, j + 1, second + 1, j + 2)):
            outcomes.add(gaps[j + 1] == "")  # replaced below with reference expectation by caller
            mappings += 1
    unanchored = _path_without_sequence(alignment, first, second)
    return outcomes, unanchored, mappings > 1


def _punc_site_outcome(alignment: Alignment, boundary: int, reference_gaps: list[str], hypothesis_gaps: list[str], budget: Budget) -> tuple[set[bool], bool, bool]:
    outcomes, unanchored, ambiguous = _punctuation_outcome(alignment, boundary, hypothesis_gaps, budget)
    # _punctuation_outcome used empty expectation to keep its path calculation
    # independent. Recalculate observed values for every possible mapping.
    rows, cols = len(alignment.reference), len(alignment.hypothesis)
    if rows == 0:
        return ({reference_gaps[0] == hypothesis_gaps[0]} if cols == 0 else set(), unanchored, ambiguous)
    result: set[bool] = set()
    if boundary == 0 and cols and alignment.reference[0].key == alignment.hypothesis[0].key and alignment.edge(0, 0, 1, 1):
        result.add(reference_gaps[0] == hypothesis_gaps[0])
    elif boundary == rows and cols and alignment.reference[-1].key == alignment.hypothesis[-1].key and alignment.edge(rows - 1, cols - 1, rows, cols):
        result.add(reference_gaps[-1] == hypothesis_gaps[-1])
    elif 0 < boundary < rows:
        for j in range(cols - 1):
            if (alignment.reference[boundary - 1].key == alignment.hypothesis[j].key and alignment.reference[boundary].key == alignment.hypothesis[j + 1].key and alignment.edge(boundary - 1, j, boundary, j + 1) and alignment.edge(boundary, j + 1, boundary + 1, j + 2)):
                result.add(reference_gaps[boundary] == hypothesis_gaps[j + 1])
    return result, unanchored, ambiguous


@dataclass(frozen=True)
class AnnotationItem:
    ident: str
    terms_reviewed: bool
    terms: tuple[tuple[str, tuple[str, ...], int, int], ...]
    punctuation_scope: str
    punctuation_reviewed: bool
    case_scope: str
    case_reviewed: bool


@dataclass(frozen=True)
class Annotations:
    items: dict[str, AnnotationItem]
    raw_sha256: str
    unicode_compatible: bool
    evaluation_split: str


def _load_annotations(path: Path, corpus: list[CorpusItem], corpus_hash: str) -> Annotations:
    raw = _read_bytes(path, "annotations")
    value = _strict_json(raw, "annotations")
    required = {"schema_version", "algorithm", "unicode_version", "corpus_sha256", "annotation_version", "evaluation_split", "items"}
    if not isinstance(value, dict) or set(value) != required or type(value.get("schema_version")) is not int or value["schema_version"] != 1 or value.get("algorithm") != "annotated-orthography-v1" or not _is_string(value.get("unicode_version"), 1, 64, True) or not _hash(value.get("corpus_sha256")) or not _is_string(value.get("annotation_version"), 1, 256, True) or not _is_string(value.get("evaluation_split"), 1, 256, True) or not isinstance(value.get("items"), list) or len(value["items"]) > MAX_ITEMS:
        raise InputError(["annotations_schema_invalid"])
    if value["corpus_sha256"] != corpus_hash:
        raise InputError(["annotations_corpus_sha256_mismatch"])
    corpus_by_id = {item.ident: item for item in corpus}
    output: dict[str, AnnotationItem] = {}
    term_definitions: dict[str, tuple[str, ...]] = {}
    total_terms = 0
    for item in value["items"]:
        fields = {"id", "reference_sha256", "terms_reviewed", "terms", "punctuation_scope", "punctuation_reviewed", "case_scope", "case_reviewed"}
        if not isinstance(item, dict) or set(item) != fields:
            raise InputError(["annotation_item_schema_invalid"])
        ident = item["id"]
        if not _is_string(ident, 1, 256, True) or ident not in corpus_by_id or ident in output or not _hash(item["reference_sha256"]):
            raise InputError(["annotation_item_id_invalid"])
        reference = corpus_by_id[ident].reference
        if item["reference_sha256"] != hashlib.sha256(reference.encode("utf-8")).hexdigest():
            raise InputError(["annotation_reference_sha256_mismatch"])
        if not all(isinstance(item[field], bool) for field in ("terms_reviewed", "punctuation_reviewed", "case_reviewed")) or item["punctuation_scope"] not in ("all", "excluded") or item["case_scope"] not in ("all", "excluded") or not isinstance(item["terms"], list) or len(item["terms"]) > MAX_TERM_PER_ITEM:
            raise InputError(["annotation_item_schema_invalid"])
        # Span validation depends on the declared Unicode database.  Still bind
        # raw reference hashes and structure if the version is incompatible.
        reference_atoms = atoms(reference, enforce_limit=False) if value["unicode_version"] == UNICODE_VERSION else []
        terms: list[tuple[str, tuple[str, ...], int, int]] = []
        occurrence_ids: set[str] = set()
        spans: list[tuple[int, int]] = []
        for term in item["terms"]:
            if not isinstance(term, dict) or set(term) != {"occurrence_id", "term_id", "classes", "start_atom", "end_atom"}:
                raise InputError(["annotation_term_schema_invalid"])
            occurrence, term_id, classes, start, end = term["occurrence_id"], term["term_id"], term["classes"], term["start_atom"], term["end_atom"]
            if not _is_string(occurrence, 1, 256, True) or occurrence in occurrence_ids or not _is_string(term_id, 1, 256, True) or not isinstance(classes, list) or not 1 <= len(classes) <= 2 or any(kind not in TERM_CLASSES for kind in classes) or len(set(classes)) != len(classes) or not _integer(start, maximum=4096) or not _integer(end, maximum=4096) or start >= end:
                raise InputError(["annotation_term_schema_invalid"])
            occurrence_ids.add(occurrence)
            if any(not (end <= other_start or start >= other_end) for other_start, other_end in spans):
                raise InputError(["annotation_term_span_invalid"])
            spans.append((start, end))
            if value["unicode_version"] == UNICODE_VERSION:
                if not (end <= len(reference_atoms) and any(atom.lexical for atom in reference_atoms[start:end])):
                    raise InputError(["annotation_term_span_invalid"])
                key = tuple(atom.key for atom in reference_atoms[start:end])
                if term_id in term_definitions and term_definitions[term_id] != key:
                    raise InputError(["annotation_term_id_inconsistent"])
                term_definitions[term_id] = key
            terms.append((term_id, tuple(classes), start, end))
            total_terms += 1
            if total_terms > MAX_TERM_PER_DOCUMENT:
                raise InputError(["annotation_term_limit"])
        output[ident] = AnnotationItem(ident, item["terms_reviewed"], tuple(terms), item["punctuation_scope"], item["punctuation_reviewed"], item["case_scope"], item["case_reviewed"])
    if len(output) > MAX_ITEMS:
        raise InputError(["annotation_item_limit"])
    return Annotations(output, hashlib.sha256(raw).hexdigest(), value["unicode_version"] == UNICODE_VERSION, value["evaluation_split"])


def _round_fraction(value: Fraction, places: int = 12, outward: int = 0) -> str:
    scale = 10 ** places
    numerator = value.numerator * scale
    denominator = value.denominator
    if outward < 0:
        whole = numerator // denominator
    elif outward > 0:
        whole = -((-numerator) // denominator)
    else:
        whole, remainder = divmod(numerator, denominator)
        twice = remainder * 2
        if twice > denominator or (twice == denominator and whole % 2):
            whole += 1
    sign = "-" if whole < 0 else ""
    whole = abs(whole)
    text = f"{whole // scale}.{whole % scale:0{places}d}".rstrip("0").rstrip(".")
    return "0" if text in {"", "-0"} else sign + text


def _population(expected: int | None, correct: int, error: int, unresolved: int, *, missing: int = 0, failed: int = 0, unreviewed: int = 0, excluded: int = 0, limited: int = 0, ambiguous: int = 0, expected_items: int = 0, missing_annotations: int = 0, declared: int | None = None, unicode_compatible: bool = True) -> dict[str, Any]:
    rate = lower = upper = None
    lower_ratio = upper_ratio = None
    if not unicode_compatible:
        reason = "unicode_version_mismatch"
    elif expected is None:
        reason = "denominator_unknown"
    elif expected == 0:
        reason = "empty_population"
    else:
        lower = _round_fraction(Fraction(error, expected), outward=-1)
        upper = _round_fraction(Fraction(error + unresolved, expected), outward=1)
        lower_ratio = {"numerator": error, "denominator": expected}
        upper_ratio = {"numerator": error + unresolved, "denominator": expected}
        reason = "alignment_limit" if limited else "unresolved_sites" if unresolved else None
        if not unresolved:
            rate = _round_fraction(Fraction(error, expected))
    if limited:
        reason = "alignment_limit"
    return {
        "expected": expected, "declared_sites": expected if declared is None else declared,
        "expected_items": expected_items, "known_correct": correct, "known_error": error, "unresolved": unresolved,
        "missing_items": missing, "failed_items": failed, "unreviewed_items": unreviewed,
        "missing_annotation_items": missing_annotations, "excluded_items": excluded,
        "limit_items": limited, "ambiguous_mapping_sites": ambiguous,
        "error_rate": rate, "lower_error_bound": lower, "upper_error_bound": upper,
        "lower_error_bound_ratio": lower_ratio, "upper_error_bound_ratio": upper_ratio,
        "reason": reason, "full_corpus_coverage": unicode_compatible and expected is not None and not excluded and not unreviewed and not missing and not failed and not limited and not missing_annotations,
    }


_METRICS = TERM_CLASSES + ("pooled", "punctuation", "capitalization")


@dataclass
class ItemScores:
    # Private in-memory site values, never serialized. One shared work budget
    # covers the item's full-atom/lexical DAGs and all sites in both runs.
    runs: tuple[dict[str, list[tuple[bool | None, bool]]], dict[str, list[tuple[bool | None, bool]]]]
    limited: bool = False


def _score_pair(corpus: list[CorpusItem], before: Run, after: Run, annotations: Annotations) -> dict[str, ItemScores]:
    result: dict[str, ItemScores] = {}
    for item in corpus:
        scores = ItemScores(({}, {}))
        result[item.ident] = scores
        annotation = annotations.items.get(item.ident)
        if annotation is None or not annotations.unicode_compatible:
            continue
        budget = Budget()
        try:
            reference_atoms = atoms(item.reference)
            reference_lexical, reference_gaps = _lexical_and_gaps(item.reference)
            for run_index, run in enumerate((before, after)):
                status, text = run.rows.get(item.ident, ("missing", None))
                if status != "success":
                    continue
                hypothesis_atoms = atoms(text or "")
                if annotation.terms_reviewed and annotation.terms:
                    alignment = _alignment(reference_atoms, hypothesis_atoms, budget)
                    values = []
                    for _, _, start, end in annotation.terms:
                        mappings: list[int] = []
                        correct, incorrect = _term_outcome(alignment, start, end, budget, mappings=mappings)
                        values.append((True if correct and not incorrect else False if incorrect and not correct else None, len(mappings) > 1 or correct and incorrect))
                    scores.runs[run_index]["terms"] = values
                if ((annotation.punctuation_scope == "all" and annotation.punctuation_reviewed) or
                        (annotation.case_scope == "all" and annotation.case_reviewed)):
                    hypothesis_lexical, hypothesis_gaps = _lexical_and_gaps(text or "")
                    alignment = _alignment(reference_lexical, hypothesis_lexical, budget)
                    for key, reviewed, scope in (("punctuation", annotation.punctuation_reviewed, annotation.punctuation_scope),
                                                 ("capitalization", annotation.case_reviewed, annotation.case_scope)):
                        if not reviewed or scope == "excluded":
                            continue
                        raw = ([_punc_site_outcome(alignment, i, reference_gaps, hypothesis_gaps, budget) for i in range(len(reference_lexical) + 1)]
                               if key == "punctuation" else
                               [_case_outcome(alignment, i, budget) for i, atom in enumerate(reference_lexical) if atom.signature])
                        scores.runs[run_index][key] = [
                            (next(iter(outcomes)) if not unanchored and len(outcomes) == 1 else None, ambiguous)
                            for outcomes, unanchored, ambiguous in raw]
        except InputError as exc:
            if not set(exc.reasons) <= {"atom_limit", "alignment_limit"}:
                raise
            # Atomic invalidation includes earlier sites and the first run.
            scores.runs = ({}, {})
            scores.limited = True
    return result


def _empty_counts() -> dict[str, int]:
    return {key: 0 for key in ("correct", "error", "unresolved", "expected", "unknown", "missing", "failed",
                               "unreviewed", "excluded", "limited", "ambiguous", "items", "missing_annotations")}


def _quality_for_run(corpus: list[CorpusItem], run: Run, annotations: Annotations,
                     scored: dict[str, ItemScores], run_index: int) -> dict[str, dict[str, Any]]:
    counts = {key: _empty_counts() for key in _METRICS}
    for item in corpus:
        annotation = annotations.items.get(item.ident)
        status, _ = run.rows.get(item.ident, ("missing", None))
        if annotation is None or not annotations.unicode_compatible:
            for key, values in counts.items():
                if annotation is not None and ((key == "punctuation" and annotation.punctuation_scope == "excluded") or
                                                (key == "capitalization" and annotation.case_scope == "excluded")):
                    values["excluded"] += 1
                    continue
                values["unknown"] += 1
                values["items"] += 1
                values["missing_annotations"] += int(annotation is None)
                values["missing"] += int(status == "missing")
                values["failed"] += int(status == "failure")
            continue
        # Text is already scalar-bounded. Count reference sites even if the
        # stricter alignment atom/cell/work limits prevent scoring them.
        reference, _ = _lexical_and_gaps(item.reference, enforce_limit=False)
        item_scores = scored[item.ident]
        for key in _METRICS:
            values = counts[key]
            term_metric = key in TERM_CLASSES + ("pooled",)
            if term_metric:
                indices = [i for i, (_, classes, _, _) in enumerate(annotation.terms) if key == "pooled" or key in classes]
                expected = len(indices)
                reviewed, scope = annotation.terms_reviewed, "all"
            else:
                expected = len(reference) + 1 if key == "punctuation" else sum(bool(atom.signature) for atom in reference)
                reviewed = annotation.punctuation_reviewed if key == "punctuation" else annotation.case_reviewed
                scope = annotation.punctuation_scope if key == "punctuation" else annotation.case_scope
            if scope == "excluded":
                values["excluded"] += 1
                continue
            values["items"] += 1
            values["expected"] += expected
            values["missing"] += int(status == "missing")
            values["failed"] += int(status == "failure")
            values["unreviewed"] += int(not reviewed)
            if term_metric and not reviewed:
                values["unknown"] += 1
            if not reviewed or status != "success":
                values["unresolved"] += expected
                continue
            if item_scores.limited:
                values["limited"] += 1
                values["unresolved"] += expected
                continue
            if term_metric:
                sites = [item_scores.runs[run_index]["terms"][i] for i in indices] if indices else []
            else:
                sites = item_scores.runs[run_index][key]
            for outcome, ambiguous in sites:
                values["ambiguous"] += int(ambiguous)
                values["unresolved" if outcome is None else "correct" if outcome else "error"] += 1
    result = {}
    for key, values in counts.items():
        result[key] = _population(None if values["unknown"] else values["expected"], values["correct"], values["error"], values["unresolved"],
            missing=values["missing"], failed=values["failed"], unreviewed=values["unreviewed"], excluded=values["excluded"],
            limited=values["limited"], ambiguous=values["ambiguous"], expected_items=values["items"],
            missing_annotations=values["missing_annotations"], declared=values["expected"], unicode_compatible=annotations.unicode_compatible)
    return result


def _delta(first: dict[str, Any], second: dict[str, Any], compatible: bool) -> dict[str, Any]:
    if not compatible:
        return {"error_rate_delta": None, "reason": "paired_inputs_incompatible"}
    if first["error_rate"] is None or second["error_rate"] is None or not first["expected"] or not second["expected"]:
        return {"error_rate_delta": None, "reason": "full_rates_unavailable"}
    value = Fraction(second["known_error"], second["expected"]) - Fraction(first["known_error"], first["expected"])
    return {"error_rate_delta": _round_fraction(value), "reason": None}


def quality_files(corpus_path: Path, baseline_path: Path, candidate_path: Path, annotations_path: Path) -> dict[str, Any]:
    corpus, _, corpus_hash = _load_corpus(Path(corpus_path))
    ids = {item.ident for item in corpus}
    baseline, candidate = _load_run(Path(baseline_path), ids), _load_run(Path(candidate_path), ids)
    annotations = _load_annotations(Path(annotations_path), corpus, corpus_hash)
    scored = _score_pair(corpus, baseline, candidate, annotations)
    baseline_quality = _quality_for_run(corpus, baseline, annotations, scored, 0)
    candidate_quality = _quality_for_run(corpus, candidate, annotations, scored, 1)
    compatible = (annotations.unicode_compatible and all(baseline.metadata[field] == candidate.metadata[field] for field in _REQUIRED_EQUAL) and
                  baseline.metadata["corpus_sha256"] == candidate.metadata["corpus_sha256"] == corpus_hash and
                  baseline.metadata["evaluation_split"] == candidate.metadata["evaluation_split"] == annotations.evaluation_split)
    metrics: dict[str, Any] = {"terms": {}}
    for key in _METRICS:
        metric = {"baseline": baseline_quality[key], "candidate": candidate_quality[key],
                  "delta": _delta(baseline_quality[key], candidate_quality[key], compatible), "per_category": {}}
        if key in TERM_CLASSES + ("pooled",):
            metrics["terms"][key] = metric
        else:
            metrics[key] = metric
    for category in sorted(CATEGORIES):
        selected = [item for item in corpus if item.category == category]
        prior = _quality_for_run(selected, baseline, annotations, scored, 0)
        final = _quality_for_run(selected, candidate, annotations, scored, 1)
        for key in _METRICS:
            metric = metrics["terms"][key] if key in TERM_CLASSES + ("pooled",) else metrics[key]
            metric["per_category"][category] = {"baseline": prior[key], "candidate": final[key], "delta": _delta(prior[key], final[key], compatible)}
    return {"schema_version": 1, "command": "quality", "algorithm": "annotated-orthography-v1",
            "algorithm_compatible": True, "unicode_compatible": annotations.unicode_compatible, "paired_compatible": compatible,
            "descriptive_only": not compatible, "release_gate_status": "not_evaluated",
            "measurement_provenance": "supplied_not_independently_verified", "automatic_model_selection": False,
            "audio_verification": "not_performed", "term_denominator": "annotated_reference_occurrences", "metrics": metrics}


def _load_edits(path: Path, corpus: list[CorpusItem], corpus_hash: str, before: Run, after: Run, annotations: Annotations) -> tuple[dict[str, dict[str, Any]], bool, str]:
    raw = _read_bytes(path, "edits")
    value = _strict_json(raw, "edits")
    fields = {"schema_version", "algorithm", "stage", "before_run_sha256", "after_run_sha256", "corpus_sha256", "annotations_sha256", "editor_id", "editor_policy_sha256", "items"}
    if not isinstance(value, dict) or set(value) != fields or type(value.get("schema_version")) is not int or value["schema_version"] != 1 or value.get("algorithm") != "edit-evidence-v1" or value.get("stage") != "grammar_edit" or not all(_hash(value.get(field)) for field in ("before_run_sha256", "after_run_sha256", "corpus_sha256", "annotations_sha256", "editor_policy_sha256")) or not _is_string(value.get("editor_id"), 1, 256, True) or not isinstance(value.get("items"), list) or len(value["items"]) > MAX_ITEMS:
        raise InputError(["edits_schema_invalid"])
    linked = (value["before_run_sha256"] == before.raw_sha256 and value["after_run_sha256"] == after.raw_sha256 and
              value["annotations_sha256"] == annotations.raw_sha256 and value["corpus_sha256"] == corpus_hash)
    ids = {item.ident for item in corpus}
    rows: dict[str, dict[str, Any]] = {}
    for row in value["items"]:
        if not isinstance(row, dict) or set(row) != {"id", "status", "before_text_sha256", "after_text_sha256", "edits"} or not _is_string(row.get("id"), 1, 256, True) or row["id"] not in ids or row["id"] in rows or row.get("status") not in ("applied", "unchanged", "declined", "failure"):
            raise InputError(["edit_item_schema_invalid"])
        status = row["status"]
        if status == "failure":
            if row["after_text_sha256"] is not None or row["edits"] is not None or row["before_text_sha256"] is not None and not _hash(row["before_text_sha256"]):
                raise InputError(["edit_item_schema_invalid"])
            rows[row["id"]] = row
            continue
        if not _hash(row["before_text_sha256"]) or not _hash(row["after_text_sha256"]) or not isinstance(row["edits"], list) or len(row["edits"]) > 64:
            raise InputError(["edit_item_schema_invalid"])
        replacement_total = 0
        previous_end = previous_start = -1
        previous_insertion = False
        for edit in row["edits"]:
            if (not isinstance(edit, dict) or set(edit) != {"start", "end", "replacement"} or
                    not _integer(edit["start"], maximum=MAX_TEXT_SCALARS) or not _integer(edit["end"], maximum=MAX_TEXT_SCALARS) or
                    edit["start"] > edit["end"] or not _is_string(edit["replacement"], 0, MAX_TEXT_SCALARS)):
                raise InputError(["edit_schema_invalid"])
            replacement_total += len(edit["replacement"])
            if replacement_total > MAX_TEXT_SCALARS:
                raise InputError(["edit_replacement_limit"])
            insertion = edit["start"] == edit["end"]
            if (edit["start"] < previous_end or insertion and edit["start"] in (previous_start, previous_end) or
                    previous_insertion and edit["start"] == previous_end):
                linked = False
            previous_start, previous_end, previous_insertion = edit["start"], edit["end"], insertion
        before_row, after_row = before.rows.get(row["id"]), after.rows.get(row["id"])
        if before_row is None or after_row is None or before_row[0] != "success" or after_row[0] != "success":
            rows[row["id"]] = row
            continue
        before_text, after_text = before_row[1] or "", after_row[1] or ""
        valid = hashlib.sha256(before_text.encode("utf-8")).hexdigest() == row["before_text_sha256"] and hashlib.sha256(after_text.encode("utf-8")).hexdigest() == row["after_text_sha256"]
        previous_start = -1
        previous_end = -1
        previous_was_insertion = False
        replacement_total = 0
        valid_edits: list[dict[str, Any]] = []
        for edit in row["edits"]:
            if not isinstance(edit, dict) or set(edit) != {"start", "end", "replacement"} or not _integer(edit["start"]) or not _integer(edit["end"]) or not _is_string(edit["replacement"], 0, MAX_TEXT_SCALARS) or not edit["start"] <= edit["end"] <= len(before_text) or edit["start"] < previous_end:
                valid = False
                break
            insertion = edit["start"] == edit["end"]
            if (insertion and edit["start"] in {previous_start, previous_end}) or (previous_was_insertion and edit["start"] == previous_end):
                valid = False
                break
            previous_start = edit["start"]
            previous_end = edit["end"]
            previous_was_insertion = insertion
            replacement_total += len(edit["replacement"])
            valid_edits.append(edit)
        replay = before_text
        for edit in reversed(valid_edits):
            replay = replay[:edit["start"]] + edit["replacement"] + replay[edit["end"]:]
        if replacement_total > MAX_TEXT_SCALARS or replay != after_text:
            valid = False
        if status == "applied" and (not row["edits"] or before_text == after_text):
            valid = False
        if status in {"unchanged", "declined"} and (row["edits"] or before_text != after_text):
            valid = False
        linked = linked and valid
        rows[row["id"]] = row
    return rows, linked, value["editor_policy_sha256"]


def corrections_files(corpus_path: Path, before_path: Path, after_path: Path, annotations_path: Path, edits_path: Path) -> dict[str, Any]:
    corpus, _, corpus_hash = _load_corpus(Path(corpus_path))
    ids = {item.ident for item in corpus}
    before, after = _load_run(Path(before_path), ids), _load_run(Path(after_path), ids)
    annotations = _load_annotations(Path(annotations_path), corpus, corpus_hash)
    edit_rows, linkage, policy_hash = _load_edits(Path(edits_path), corpus, corpus_hash, before, after, annotations)
    provenance = (all(before.metadata[field] == after.metadata[field] for field in _EDIT_EQUAL) and
                  before.metadata["postprocessing_sha256"] != after.metadata["postprocessing_sha256"] and
                  after.metadata["postprocessing_sha256"] == policy_hash and
                  before.metadata["corpus_sha256"] == after.metadata["corpus_sha256"] == corpus_hash and
                  before.metadata["evaluation_split"] == after.metadata["evaluation_split"] == annotations.evaluation_split)
    scored = _score_pair(corpus, before, after, annotations)
    before_quality = _quality_for_run(corpus, before, annotations, scored, 0)
    after_quality = _quality_for_run(corpus, after, annotations, scored, 1)

    def transition_for(selected: list[CorpusItem], key: str) -> dict[str, Any]:
        values = {name: 0 for name in ("expected", "fixed", "remaining", "introduced", "preserved", "unresolved",
            "expected_items", "missing_items", "failed_items", "unreviewed_items", "excluded_items", "limit_items",
            "missing_annotation_items", "missing_edit_items", "failed_edit_items", "ambiguous_mapping_sites")}
        unknown = False
        for item in selected:
            annotation = annotations.items.get(item.ident)
            before_row, after_row = before.rows.get(item.ident), after.rows.get(item.ident)
            evidence = edit_rows.get(item.ident)
            if annotation is None or not annotations.unicode_compatible:
                if annotation is not None and (annotation.punctuation_scope if key == "punctuation" else annotation.case_scope) == "excluded":
                    values["excluded_items"] += 1
                    continue
                unknown = True
                values["expected_items"] += 1
                values["missing_annotation_items"] += int(annotation is None)
                values["missing_items"] += int(before_row is None or after_row is None)
                values["failed_items"] += int(any(row is not None and row[0] == "failure" for row in (before_row, after_row)))
                values["missing_edit_items"] += int(evidence is None)
                values["failed_edit_items"] += int(evidence is not None and evidence["status"] == "failure")
                continue
            scope = annotation.punctuation_scope if key == "punctuation" else annotation.case_scope
            reviewed = annotation.punctuation_reviewed if key == "punctuation" else annotation.case_reviewed
            if scope == "excluded":
                values["excluded_items"] += 1
                continue
            reference, _ = _lexical_and_gaps(item.reference, enforce_limit=False)
            expected = len(reference) + 1 if key == "punctuation" else sum(bool(atom.signature) for atom in reference)
            values["expected"] += expected
            values["expected_items"] += 1
            missing = before_row is None or after_row is None
            failed = any(row is not None and row[0] == "failure" for row in (before_row, after_row))
            values["missing_items"] += int(missing)
            values["failed_items"] += int(failed)
            values["unreviewed_items"] += int(not reviewed)
            values["missing_edit_items"] += int(evidence is None)
            values["failed_edit_items"] += int(evidence is not None and evidence["status"] == "failure")
            limited = scored[item.ident].limited
            values["limit_items"] += int(limited and reviewed)
            if (not linkage or not provenance or not reviewed or missing or failed or evidence is None or
                    evidence["status"] == "failure" or limited):
                values["unresolved"] += expected
                continue
            prior = scored[item.ident].runs[0][key]
            final = scored[item.ident].runs[1][key]
            for (old, old_ambiguous), (new, new_ambiguous) in zip(prior, final):
                values["ambiguous_mapping_sites"] += int(old_ambiguous or new_ambiguous)
                if old is None or new is None:
                    values["unresolved"] += 1
                elif not old and new:
                    values["fixed"] += 1
                elif not old and not new:
                    values["remaining"] += 1
                elif old and not new:
                    values["introduced"] += 1
                else:
                    values["preserved"] += 1
        declared = values["expected"]
        if unknown:
            values["expected"] = None
        if not linkage or not provenance:
            reason = "edit_linkage_invalid"
        elif not annotations.unicode_compatible:
            reason = "unicode_version_mismatch"
        elif unknown:
            reason = "denominator_unknown"
        elif values["limit_items"]:
            reason = "alignment_limit"
        elif values["unresolved"]:
            reason = "unresolved_transitions"
        elif not values["expected"]:
            reason = "empty_population"
        else:
            reason = None
        correction_denominator = values["fixed"] + values["remaining"]
        new_error_denominator = values["introduced"] + values["preserved"]
        correction_rate = None if reason or not correction_denominator else _round_fraction(Fraction(values["fixed"], correction_denominator))
        new_error_rate = None if reason or not new_error_denominator else _round_fraction(Fraction(values["introduced"], new_error_denominator))
        return {**values, "declared_sites": declared, "correction_denominator": correction_denominator,
                "new_error_denominator": new_error_denominator, "correction_rate": correction_rate, "new_error_rate": new_error_rate,
                "correction_rate_reason": reason or ("no_baseline_errors" if not correction_denominator else None),
                "new_error_rate_reason": reason or ("no_initially_correct_sites" if not new_error_denominator else None),
                "before_error_rate": None if reason else _round_fraction(Fraction(correction_denominator, values["expected"])),
                "after_error_rate": None if reason else _round_fraction(Fraction(values["remaining"] + values["introduced"], values["expected"])),
                "net_errors_removed": None if reason else values["fixed"] - values["introduced"],
                "full_corpus_coverage": reason is None and not values["excluded_items"],
                "reason": reason or ("no_baseline_errors" if not correction_denominator else "no_initially_correct_sites" if not new_error_denominator else None)}

    transitions: dict[str, Any] = {}
    for key in ("punctuation", "capitalization"):
        transitions[key] = transition_for(corpus, key)
        transitions[key]["per_category"] = {
            category: transition_for([item for item in corpus if item.category == category], key)
            for category in sorted(CATEGORIES)
        }
    category_quality = {}
    for category in sorted(CATEGORIES):
        selected = [item for item in corpus if item.category == category]
        category_quality[category] = {"before": _quality_for_run(selected, before, annotations, scored, 0),
                                      "after": _quality_for_run(selected, after, annotations, scored, 1)}
    return {"schema_version": 1, "command": "corrections", "algorithm": "annotated-orthography-v1",
            "algorithm_compatible": True, "unicode_compatible": annotations.unicode_compatible,
            "edit_linkage_valid": linkage and provenance, "quality_descriptive_only": True,
            "release_gate_status": "not_evaluated", "measurement_provenance": "supplied_not_independently_verified",
            "automatic_model_selection": False, "audio_verification": "not_performed",
            "quality": {"before": before_quality, "after": after_quality, "per_category": category_quality},
            "corrections": transitions}


_USAGE = ("usage: benchmark_annotations.py quality CORPUS BASELINE CANDIDATE --annotations ANNOTATIONS --output REPORT\n"
          "       benchmark_annotations.py corrections CORPUS BEFORE AFTER --annotations ANNOTATIONS --edits EDIT_EVIDENCE --output REPORT")


def _parse(argv: list[str]) -> tuple[str, list[Path], Path]:
    if not argv or argv == ["--help"] or argv == ["-h"]:
        print(_USAGE)
        raise SystemExit(0)
    command = argv[0]
    if command == "quality":
        if len(argv) != 8 or argv[4] != "--annotations" or argv[6] != "--output":
            raise InputError(["usage_invalid"])
        if any(argv[index].startswith("--") for index in (1, 2, 3, 5, 7)):
            raise InputError(["usage_invalid"])
        return command, [Path(part) for part in (argv[1], argv[2], argv[3], argv[5])], Path(argv[7])
    if command == "corrections":
        if len(argv) != 10 or argv[4] != "--annotations" or argv[6] != "--edits" or argv[8] != "--output":
            raise InputError(["usage_invalid"])
        if any(argv[index].startswith("--") for index in (1, 2, 3, 5, 7, 9)):
            raise InputError(["usage_invalid"])
        return command, [Path(part) for part in (argv[1], argv[2], argv[3], argv[5], argv[7])], Path(argv[9])
    else:
        raise InputError(["usage_invalid"])


def main(argv: list[str] | None = None) -> int:
    try:
        command, inputs, output = _parse(sys.argv[1:] if argv is None else argv)
        all_inputs = [path.resolve() for path in inputs]
        resolved_output = output.resolve()
        if resolved_output in all_inputs:
            raise InputError(["output_input_path_collision"])
        if output.exists() or output.is_symlink():
            raise InputError(["output_already_exists"])
        if command == "quality":
            report = quality_files(inputs[0], inputs[1], inputs[2], inputs[3])
        else:
            report = corrections_files(inputs[0], inputs[1], inputs[2], inputs[3], inputs[4])
        encoded = json.dumps(report, ensure_ascii=True, sort_keys=True, separators=(",", ":"))
        try:
            with output.open("x", encoding="utf-8", newline="\n") as stream:
                stream.write(encoded + "\n")
        except FileExistsError as exc:
            raise InputError(["output_already_exists"]) from exc
        except OSError as exc:
            raise InputError(["output_write_failed"]) from exc
        print("wrote annotated metrics report")
        return 0
    except SystemExit:
        return 0
    except InputError as exc:
        print(f"annotations: {exc.reasons[0] if exc.reasons else 'input_invalid'}", file=sys.stderr)
        return 2
    except (OSError, ValueError, RuntimeError):
        print("annotations: input_path_invalid", file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
