"""Read-only verification of an explicitly supplied resident-utility candidate.

This checks the candidate's declared speech runtime, insertion helper, model and
UI artifacts against bounded receipts. It is not a release or package audit.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import sys

import stage_native_runtime as speech
import stage_model_notices as model_notices


MAX_TEXT_BYTES = 2 * 1024 * 1024
INSERTION_BYTES = 317_440
INSERTION_SHA256 = "b548fdcc24310e3038210548dd2b02e81a8c459f0058d09ca11e737120ecc2a6"
MODEL_RELATIVE = "preview-data/Models/nemotron-speech-streaming-en-0.6b.q8_0.gguf"
MODEL_BYTES = 699_872_960
MODEL_SHA256 = "d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d"
NOTICE_MANIFEST_RELATIVE = "preview-data/Models/nemotron-en-0.6b-q8-notices/manifest.json"
NOTICE_DIRECTORY_RELATIVE = "preview-data/Models/nemotron-en-0.6b-q8-notices"
REQUIRED_UI_FILES = (
    "App.xbf",
    "MainPage.xbf",
    "MainWindow.xbf",
    "RecorderHudView.xbf",
    "ClipboardPaletteView.xbf",
    "WhisperDesk.App.exe",
)
USER_DATA_EXTENSIONS = {
    ".gguf", ".onnx", ".tflite", ".pt", ".pth", ".safetensors",
    ".wav", ".mp3", ".flac", ".db", ".sqlite", ".sqlite3",
}
# The only audio shipped with the application is these two fixed UI cues. Keep
# the exception path- and identity-specific so recordings remain rejected.
SHIPPED_CUE_IDENTITIES = {
    "app/Assets/Cues/recording-start.wav": (
        18_092, "003110ee47c8e8f082e24380ffeea307e312a431328e0619ffd286591aefa1dd"),
    "app/Assets/Cues/recording-stop.wav": (
        18_092, "47a151d17008f1d0015c57cf4913d30c15e4eab73806c0310e48901e5fa53901"),
}
USER_DATA_DIRECTORIES = {"models", "recordings", "userdata", "user-data", "transcripts"}
USER_DATA_NAMES = {"history.json", "vocabulary.json", "credentials.json"}
HEX_64 = re.compile(r"[0-9a-f]{64}\Z")


class CandidateError(ValueError):
    """Candidate identity or closure failed verification."""


def _no_duplicate_keys(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise CandidateError("Duplicate JSON keys are not allowed.")
        result[key] = value
    return result


def _check_chain(path: Path, label: str) -> None:
    try:
        speech._reject_existing_links(path, label)
    except (OSError, speech.StageError) as error:
        raise CandidateError(f"{label} contains a link or reparse point.") from error


def _safe_regular_file(path: Path, label: str) -> int:
    _check_chain(path, label)
    try:
        info = path.lstat()
    except OSError as error:
        raise CandidateError(f"{label} is unavailable.") from error
    if not stat.S_ISREG(info.st_mode):
        raise CandidateError(f"{label} must be a regular file.")
    links = getattr(info, "st_nlink", None)
    if links is not None and links > 1:
        raise CandidateError(f"{label} cannot be hard-linked.")
    return info.st_size


def _read_bounded(path: Path, label: str, limit: int = MAX_TEXT_BYTES) -> bytes:
    size = _safe_regular_file(path, label)
    if size > limit:
        raise CandidateError(f"{label} exceeds the {limit}-byte read limit.")
    try:
        with path.open("rb") as stream:
            raw = stream.read(limit + 1)
    except OSError as error:
        raise CandidateError(f"{label} could not be read.") from error
    if len(raw) != size or len(raw) > limit:
        raise CandidateError(f"{label} changed or exceeded its read limit.")
    return raw


def _json_object(path: Path, label: str, limit: int = MAX_TEXT_BYTES) -> dict:
    try:
        value = json.loads(_read_bounded(path, label, limit).decode("utf-8"),
                           object_pairs_hook=_no_duplicate_keys)
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise CandidateError(f"{label} is not valid UTF-8 JSON.") from error
    if not isinstance(value, dict):
        raise CandidateError(f"{label} must contain a JSON object.")
    return value


def _hash_verified(path: Path, *, label: str, byte_count: int | None = None,
                   sha256: str | None = None) -> tuple[int, str]:
    size = _safe_regular_file(path, label)
    if byte_count is not None and size != byte_count:
        raise CandidateError(f"{label} length differs from its expected identity.")
    try:
        digest = speech.hash_file(path)
    except OSError as error:
        raise CandidateError(f"{label} could not be hashed.") from error
    if sha256 is not None and digest != sha256:
        raise CandidateError(f"{label} SHA-256 differs from its expected identity.")
    return size, digest


def _scan_candidate(candidate: Path, app: Path) -> None:
    """Reject links and model/user data in App output; permit only the one pinned model elsewhere."""
    model_paths: list[str] = []
    for base, dirs, files in os.walk(candidate, topdown=True, followlinks=False):
        directory = Path(base)
        kept = []
        for name in dirs:
            item = directory / name
            _check_chain(item, "Candidate directory")
            if name.casefold() in USER_DATA_DIRECTORIES and item.is_relative_to(app):
                raise CandidateError("App output contains a model or user-data directory.")
            kept.append(name)
        dirs[:] = kept
        for name in files:
            item = directory / name
            rel = item.relative_to(candidate).as_posix()
            size = _safe_regular_file(item, "Candidate file")
            suffix = item.suffix.casefold()
            if item.is_relative_to(app) and suffix in USER_DATA_EXTENSIONS:
                if rel == "app/Assets/Cues/recording-start.wav" or rel == "app/Assets/Cues/recording-stop.wav":
                    expected_size, expected_sha = SHIPPED_CUE_IDENTITIES[rel]
                    _hash_verified(item, label="Shipped recording cue",
                                   byte_count=expected_size, sha256=expected_sha)
                    continue
                raise CandidateError("App output contains model or user-data files.")
            if item.is_relative_to(app) and name.casefold() in USER_DATA_NAMES:
                raise CandidateError("App output contains model or user-data files.")
            if suffix == ".gguf":
                model_paths.append(rel)
                if rel != MODEL_RELATIVE or size != MODEL_BYTES:
                    raise CandidateError("Candidate contains an unapproved model file.")
    if model_paths != [MODEL_RELATIVE]:
        raise CandidateError("Candidate must contain exactly the one pinned speech model.")


def _require_pristine_preview_data(candidate: Path) -> tuple[str, int]:
    preview_data = candidate / "preview-data"
    models = preview_data / "Models"
    notices = candidate.joinpath(*PurePosixPath(NOTICE_DIRECTORY_RELATIVE).parts)
    for path, label in ((preview_data, "Preview data root"), (models, "Preview Models directory"),
                        (notices, "Pinned model notice directory")):
        _check_chain(path, label)
        if not path.is_dir():
            raise CandidateError(f"{label} is missing or not a directory.")

    if {item.name for item in preview_data.iterdir()} != {"Models"}:
        raise CandidateError("Initial preview data must contain only the Models directory; preseeded state is forbidden.")
    expected_models = {Path(MODEL_RELATIVE).name, notices.name}
    if {item.name for item in models.iterdir()} != expected_models:
        raise CandidateError("Initial Models directory must contain only the pinned model and notice bundle.")

    expected_notice_files = set(model_notices.FILES) | {"manifest.json"}
    actual_notice_files = {item.name for item in notices.iterdir()}
    if actual_notice_files != expected_notice_files:
        raise CandidateError("Pinned model notice bundle is incomplete or contains unreviewed files.")
    for name in expected_notice_files:
        _safe_regular_file(notices / name, "Pinned model notice asset")
    try:
        verified = model_notices.verified_bundle(notices)
    except (OSError, ValueError, KeyError, TypeError) as error:
        raise CandidateError("Pinned model notice assets failed the fixed bundle verification.") from error
    return hashlib.sha256(verified["manifest.json"]).hexdigest(), len(model_notices.FILES)


def verify_candidate(candidate_path: Path, inputs_path: Path) -> dict:
    if not candidate_path.is_absolute() or not inputs_path.is_absolute():
        raise CandidateError("Candidate and runtime input paths must be absolute.")
    _check_chain(candidate_path, "Candidate root")
    _check_chain(inputs_path, "Runtime input manifest")
    try:
        candidate = candidate_path.resolve(strict=True)
        inputs_file = inputs_path.resolve(strict=True)
    except OSError as error:
        raise CandidateError("Candidate or runtime input manifest is missing.") from error
    if not candidate.is_dir():
        raise CandidateError("Candidate root must be a directory.")
    _safe_regular_file(inputs_file, "Runtime input manifest")

    report_path = candidate / "build-report.json"
    report = _json_object(report_path, "build report")
    if isinstance(report.get("schemaVersion"), bool) or report.get("schemaVersion") != 1:
        raise CandidateError("Build report schema version is not 1.")
    if report.get("profile") != "resident-utility-acceptance":
        raise CandidateError("Build report profile is not resident-utility-acceptance.")
    if report.get("firstRunSettingsUnchanged") is not True:
        raise CandidateError("Build report does not confirm unchanged first-run settings.")
    inputs = speech.load_inputs(inputs_file)
    input_sha = speech.hash_file(inputs_file)
    if report.get("runtimeInputSha256") != input_sha:
        raise CandidateError("Build report runtime input hash does not match the supplied manifest.")

    inventory_path = candidate / "source-inventory.tsv"
    inventory_size = _safe_regular_file(inventory_path, "Source inventory")
    if inventory_size > MAX_TEXT_BYTES:
        raise CandidateError("Source inventory exceeds the 2 MiB read bound.")
    inventory_sha = speech.hash_file(inventory_path)
    if report.get("sourceInventorySha256") != inventory_sha:
        raise CandidateError("Build report source inventory hash does not match.")

    app = candidate / "app"
    _check_chain(app, "App output")
    if not app.is_dir():
        raise CandidateError("Candidate App output directory is missing.")
    _scan_candidate(candidate, app)

    expected_manifest = speech.render_runtime_manifest(inputs)
    runtime_manifest_path = app.joinpath(*PurePosixPath(speech.MANIFEST_DESTINATION).parts)
    actual_manifest = _read_bounded(runtime_manifest_path, "Speech runtime manifest", speech.MAX_JSON_BYTES)
    manifest_sha = hashlib.sha256(expected_manifest).hexdigest()
    if actual_manifest != expected_manifest or report.get("speechRuntimeManifestSha256") != manifest_sha:
        raise CandidateError("Speech runtime manifest differs from the explicit input closure.")

    verified_runtime_files = 0
    for item in inputs["files"]:
        destination = app.joinpath(*PurePosixPath(item["destination"]).parts)
        _hash_verified(destination, label="Staged speech runtime file",
                       byte_count=item["bytes"], sha256=item["sha256"])
        verified_runtime_files += 1

    verified_offline_dependencies = 0
    for item in inputs["offline_licensing"]["dependencies"]:
        destination = app.joinpath(*PurePosixPath(item["package_path"]).parts)
        _hash_verified(destination, label="Offline licensing dependency",
                       byte_count=item["bytes"], sha256=item["sha256"])
        verified_offline_dependencies += 1

    insertion_path = app / "Runtime" / "insertion" / "insertion-host.exe"
    insertion_bytes, insertion_sha = _hash_verified(
        insertion_path, label="Insertion helper", byte_count=INSERTION_BYTES,
        sha256=INSERTION_SHA256)
    insertion_receipt = report.get("insertionRuntime")
    if (not isinstance(insertion_receipt, dict) or
            insertion_receipt.get("bytes") != insertion_bytes or
            insertion_receipt.get("sha256") != insertion_sha):
        raise CandidateError("Build report insertion helper identity does not match the verified App copy.")

    model_path = candidate.joinpath(*PurePosixPath(MODEL_RELATIVE).parts)
    model_bytes, model_sha = _hash_verified(
        model_path, label="Pinned speech model", byte_count=MODEL_BYTES,
        sha256=MODEL_SHA256)

    notice_sha, notice_asset_count = _require_pristine_preview_data(candidate)
    if (report.get("modelNoticesRelativePath") != str(PurePosixPath(NOTICE_MANIFEST_RELATIVE).parent) or
            report.get("modelNoticeManifestSha256") != notice_sha):
        raise CandidateError("Model notice manifest hash differs from the build report.")

    for relative in REQUIRED_UI_FILES:
        _safe_regular_file(app / relative, f"Required UI artifact {relative}")

    app_dll = app / "WhisperDesk.App.dll"
    _, app_sha = _hash_verified(app_dll, label="App assembly")
    if report.get("appAssemblySha256") != app_sha:
        raise CandidateError("App assembly hash differs from the build report.")

    return {
        "schema_version": 1,
        "verification_pass": True,
        "candidate_profile": "resident-utility-acceptance",
        "runtime_profile": speech.PROFILE,
        "runtime_input_sha256": input_sha,
        "runtime_files_verified": verified_runtime_files,
        "offline_dependencies_verified": verified_offline_dependencies,
        "runtime_manifest_sha256": manifest_sha,
        "app_assembly_sha256": app_sha,
        "source_inventory_sha256": inventory_sha,
        "insertion_helper": {"bytes": insertion_bytes, "sha256": insertion_sha},
        "model": {"relative_path": MODEL_RELATIVE, "bytes": model_bytes, "sha256": model_sha},
        "model_notice_manifest_sha256": notice_sha,
        "model_notice_assets_verified": notice_asset_count,
        "required_ui_artifacts_verified": list(REQUIRED_UI_FILES),
        "scope": "Explicit resident-utility candidate closure verification only; not package, signing, redistribution, or release audit.",
    }


def _write_new_receipt(output: Path, receipt: dict) -> None:
    _check_chain(output.parent, "Receipt parent")
    if not output.parent.is_dir():
        raise CandidateError("Receipt parent directory must already exist.")
    if output.exists() or output.is_symlink():
        raise CandidateError("Receipt output already exists; verifier never overwrites.")
    data = (json.dumps(receipt, indent=2, sort_keys=True) + "\n").encode("utf-8")
    try:
        with output.open("xb") as stream:
            stream.write(data)
    except OSError as error:
        raise CandidateError("Could not create the new verification receipt.") from error


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", type=Path, help="absolute candidate root")
    parser.add_argument("--inputs", required=True, type=Path,
                        help="absolute native-runtime input manifest used by the candidate")
    parser.add_argument("--output", required=True, type=Path,
                        help="absolute new-only verification receipt path")
    args = parser.parse_args()
    try:
        if not args.output.is_absolute():
            raise CandidateError("Receipt output path must be absolute.")
        receipt = verify_candidate(args.candidate, args.inputs)
        _write_new_receipt(args.output, receipt)
    except (CandidateError, speech.InputError, speech.StageError, OSError) as error:
        receipt = {
            "schema_version": 1,
            "verification_pass": False,
            "error_type": type(error).__name__,
            "error": str(error)[:512],
            "scope": "Explicit candidate closure verification only; not package, signing, redistribution, or release audit.",
        }
        try:
            if args.output.is_absolute():
                _write_new_receipt(args.output, receipt)
        except CandidateError:
            pass
        print(json.dumps(receipt, sort_keys=True))
        return 1
    print(json.dumps(receipt, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
