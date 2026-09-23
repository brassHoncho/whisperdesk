"""Read-only native package input audit, not Microsoft certification.

Usage: python audit_package.py <extracted-package-or-staging-directory> --profile base|speech-cpu-v1 [--inputs PATH]
Base package deliberately includes no user data or model weights.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import stat
import xml.etree.ElementTree as ET


PRIVATE_MARKER = re.compile(rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----")
DISALLOWED_EXTENSIONS = {
    ".gguf", ".onnx", ".tflite", ".pt", ".pth", ".safetensors", ".bin",
    ".wav", ".mp3", ".flac", ".db", ".sqlite", ".sqlite3", ".pfx",
    ".p12", ".pem", ".key", ".snk", ".py", ".pyc", ".msi", ".msix",
    ".obj", ".pdb", ".jsonl",
}
DISALLOWED_NAMES = ("qtwebengine", "webview2", "cefsharp", "libcef", "chromium",
                    "whisperdesksetup", "python3", "license_private", "private_key",
                    "history.json", "vocabulary.json", "credentials.json",
                    "fake-speech", "fake_speech", "insertion-host", "insertion-preview", "speech-smoke",
                    "speech-tests", "speech-host-tests", "speech-wire-tests")
DISALLOWED_DIRECTORIES = {"models", "recordings", "userdata", "user-data", "transcripts",
                          "source", "sources", "src", "build", "obj"}
APPROVED_PRIVATE_MARKER_LITERAL = {
    "profile": "speech-cpu-v1",
    "path": "NSec.Cryptography.dll",
    "bytes": 278528,
    "sha256": "eb62dd1c769f9970654ad968fb8b373b33b3a77f883db5f8f88f508cb74a053f",
    "rationale": ("Reviewed NSec.Cryptography 26.4.0 ReadyToRun output contains exactly one each "
                  "of the adjacent PEM begin/end public/private formatting labels; this tuple does "
                  "not approve other builds, paths, profiles, or marker-bearing bytes."),
}

_STAGE_SCRIPT = Path(__file__).resolve().with_name("stage_native_runtime.py")
_stage_spec = importlib.util.spec_from_file_location("_whisperdesk_stage_native_runtime", _STAGE_SCRIPT)
stage = importlib.util.module_from_spec(_stage_spec)
_stage_spec.loader.exec_module(stage)

_notice_spec = importlib.util.spec_from_file_location(
    "_whisperdesk_model_notices", Path(__file__).resolve().with_name("stage_model_notices.py"))
model_notices = importlib.util.module_from_spec(_notice_spec)
_notice_spec.loader.exec_module(model_notices)


def has_private_key(path):
    tail = b""
    with path.open("rb") as stream:
        while chunk := stream.read(65536):
            combined = tail + chunk
            if PRIVATE_MARKER.search(combined):
                return True
            tail = combined[-128:]
    return False


def linked(path):
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & 0x400)


def hash_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while chunk := stream.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def approved_private_marker_literal(profile, relative, byte_length, sha256):
    approved = APPROVED_PRIVATE_MARKER_LITERAL
    return (profile == approved["profile"] and relative == approved["path"] and
            byte_length == approved["bytes"] and sha256 == approved["sha256"])


def package_files(root, errors):
    def failed(_error):
        raise OSError("Package directory could not be read")
    for directory, dirs, names in os.walk(root, followlinks=False, onerror=failed):
        dirs.sort()
        for name in dirs[:]:
            path = Path(directory) / name
            if linked(path):
                errors.append({"path": path.relative_to(root).as_posix(),
                               "reason": "linked package input is not allowed"})
                dirs.remove(name)
        for name in sorted(names):
            path = Path(directory) / name
            if linked(path):
                errors.append({"path": path.relative_to(root).as_posix(),
                               "reason": "linked package input is not allowed"})
            else:
                yield path


def _error(errors, path, reason):
    errors.append({"path": path, "reason": reason})


def _admitted_regular_file(root, relative, admitted_files, errors, reason):
    path = admitted_files.get(relative)
    if path is None:
        _error(errors, relative, f"{reason}: required regular file missing or linked")
        return None
    current = path
    while current != root:
        try:
            if linked(current):
                _error(errors, relative, f"{reason}: linked path component is not allowed")
                return None
        except OSError:
            _error(errors, relative, f"{reason}: path component could not be inspected")
            return None
        current = current.parent
    try:
        resolved = path.resolve(strict=True)
        resolved.relative_to(root)
    except (OSError, ValueError):
        _error(errors, relative, f"{reason}: path escapes the inspected package root")
        return None
    if resolved != path or not path.is_file():
        _error(errors, relative, f"{reason}: required regular file missing or linked")
        return None
    return path


def _verify_pinned_file(root, relative, expected_bytes, expected_hash,
                        admitted_files, errors, reason):
    path = _admitted_regular_file(root, relative, admitted_files, errors, reason)
    if path is None:
        return False
    if path.stat().st_size != expected_bytes:
        _error(errors, relative, f"{reason}: byte length differs from reviewed pin")
        return False
    if hash_file(path) != expected_hash:
        _error(errors, relative, f"{reason}: SHA-256 differs from reviewed pin")
        return False
    return True


def _parse_package_manifest(root, admitted_files, errors):
    relative = stage.MANIFEST_DESTINATION
    path = _admitted_regular_file(root, relative, admitted_files, errors, "runtime manifest")
    if path is None:
        return False, None, None
    if path.stat().st_size > stage.MAX_JSON_BYTES:
        _error(errors, relative, "runtime manifest exceeds 128 KiB inspection limit")
        return False, None, None
    try:
        raw = path.read_bytes()
        data = json.loads(raw.decode("utf-8"), object_pairs_hook=stage._pairs_without_duplicates)
    except (OSError, UnicodeDecodeError, json.JSONDecodeError, stage.InputError):
        _error(errors, relative, "runtime manifest is not valid bounded duplicate-free UTF-8 JSON")
        return False, None, None
    digest = hashlib.sha256(raw).hexdigest()
    if not isinstance(data, dict):
        _error(errors, relative, "runtime manifest root must be a JSON object")
        return False, None, digest
    return True, data, digest


def _audit_speech_profile(root, inputs_path, errors, admitted_files):
    if inputs_path is None:
        raise ValueError("speech-cpu-v1 audit requires --inputs.")
    runtime_result = {"profile": "speech-cpu-v1", "file_count": 0, "total_bytes": 0,
                      "manifest_path": stage.MANIFEST_DESTINATION, "manifest_sha256": None,
                      "independent_inputs_sha256": None}
    offline_result = {"dependency_count": 0, "dependencies": [],
                      "notice_path": stage.NOTICE_DESTINATIONS[-1]}
    try:
        inputs = stage.load_inputs(inputs_path)
        runtime_result["independent_inputs_sha256"] = hash_file(inputs_path)
    except (stage.InputError, stage.StageError, OSError) as error:
        _error(errors, str(inputs_path), f"independent runtime inputs are invalid: {error}")
        return runtime_result, offline_result
    expected_manifest = stage.runtime_manifest(inputs)
    manifest_parsed, package_manifest, manifest_hash = _parse_package_manifest(
        root, admitted_files, errors)
    runtime_result["manifest_sha256"] = manifest_hash
    if manifest_parsed and package_manifest != expected_manifest:
        _error(errors, stage.MANIFEST_DESTINATION,
               "runtime manifest disagrees with independent reviewed inputs")

    expected_runtime_tree = {stage.MANIFEST_DESTINATION}
    for item in inputs["files"]:
        relative = item["destination"]
        if relative.startswith("Runtime/speech-cpu/"):
            expected_runtime_tree.add(relative)
        pin_reason = ("offline licensing notice" if relative == stage.NOTICE_DESTINATIONS[-1]
                      else "runtime closure")
        if _verify_pinned_file(root, relative, item["bytes"], item["sha256"],
                               admitted_files, errors, pin_reason):
            runtime_result["file_count"] += 1
            runtime_result["total_bytes"] += item["bytes"]
    all_relative_files = list(admitted_files)
    actual_runtime_tree = {relative for relative in all_relative_files
                           if relative.startswith("Runtime/speech-cpu/")}
    for relative in sorted(actual_runtime_tree - expected_runtime_tree):
        _error(errors, relative, "unknown file in dedicated speech runtime tree")
    for relative in sorted(expected_runtime_tree - actual_runtime_tree):
        if relative != stage.MANIFEST_DESTINATION or manifest_parsed:
            _error(errors, relative, "fixed speech runtime member missing from package inventory")

    protected_names = {Path(relative).name.casefold() for relative in stage.RUNTIME_DESTINATIONS}
    canonical = {relative.casefold() for relative in stage.RUNTIME_DESTINATIONS}
    for relative in all_relative_files:
        if Path(relative).name.casefold() in protected_names and relative.casefold() not in canonical:
            _error(errors, relative, "extra copy of a speech production binary outside its fixed path")

    dependencies = inputs["offline_licensing"]["dependencies"]
    for dependency in dependencies:
        relative = dependency["package_path"]
        accepted = _verify_pinned_file(root, relative, dependency["bytes"], dependency["sha256"],
                                       admitted_files, errors, "offline licensing dependency")
        dependency_path = admitted_files.get(relative) if accepted else None
        marker_literal = bool(dependency_path and has_private_key(dependency_path))
        marker_approved = (marker_literal and approved_private_marker_literal(
            "speech-cpu-v1", relative, dependency["bytes"], dependency["sha256"]))
        offline_result["dependencies"].append({"name": dependency["name"],
                                                "version": dependency["version"],
                                                "package_path": relative,
                                                "verified": accepted,
                                                "private_key_marker_literal": marker_literal,
                                                "marker_policy": ("accepted_fixed_reviewed_tuple"
                                                                  if marker_approved else "normal_scan")})
        if accepted:
            offline_result["dependency_count"] += 1
        for candidate in all_relative_files:
            if Path(candidate).name.casefold() == Path(relative).name.casefold() and candidate.casefold() != relative.casefold():
                _error(errors, candidate, "extra copy of pinned offline licensing dependency")
    return runtime_result, offline_result


def _audit_model_notices(root, admitted_files, errors):
    directory = model_notices.PACKAGE_DIRECTORY
    expected = {directory + "/" + name for name in model_notices.FILES | {"manifest.json"}}
    result = {"model_id": model_notices.MODEL_ID, "file_count": 0,
              "manifest_sha256": None, "verified": False}
    prior_errors = len(errors)
    rejected_member = any(
        error["path"].casefold() == directory.casefold() or
        error["path"].casefold().startswith(directory.casefold() + "/")
        for error in errors)
    # Case-insensitive subtree inspection also rejects differently cased extras.
    for relative in sorted(admitted_files):
        if relative.casefold().startswith(directory.casefold() + "/") and relative not in expected:
            _error(errors, relative, "unknown file in fixed model notice bundle")
    for relative in sorted(expected):
        _admitted_regular_file(root, relative, admitted_files, errors, "model notice bundle")
    if rejected_member or len(errors) != prior_errors:
        return result
    try:
        verified = model_notices.verified_bundle(root / directory)
    except (OSError, ValueError) as error:
        _error(errors, directory, f"model notice bundle failed verification: {error}")
        return result
    result.update(file_count=len(verified), manifest_sha256=model_notices.MANIFEST_SHA256,
                  verified=True)
    return result


def audit(root, profile="base", inputs_path=None):
    if profile not in ("base", "speech-cpu-v1"):
        raise ValueError("Profile must be base or speech-cpu-v1.")
    if linked(Path(root)):
        raise ValueError("Package root cannot be a link.")
    root = Path(root).resolve(strict=True)
    if not root.is_dir():
        raise ValueError("Package input must be a directory.")
    errors = []
    count = 0
    size = 0
    admitted_files = {}
    for path in package_files(root, errors):
        relative = path.relative_to(root).as_posix()
        if not path.is_file():
            continue
        admitted_files[relative] = path
        count += 1
        size += path.stat().st_size
        if path.suffix.lower() in DISALLOWED_EXTENSIONS or any(
                value in relative.lower() for value in DISALLOWED_NAMES) or any(
                part.lower() in DISALLOWED_DIRECTORIES for part in path.relative_to(root).parts[:-1]):
            errors.append({"path": relative, "reason": "excluded model, user data, secret, installer, or legacy/browser runtime"})
        if has_private_key(path):
            marker_approved = approved_private_marker_literal(
                profile, relative, path.stat().st_size, hash_file(path))
            if not marker_approved:
                errors.append({"path": relative, "reason": "private key marker detected; content not included in report"})
    all_relative_files = list(admitted_files)
    if profile == "base":
        for relative in all_relative_files:
            if relative.startswith("Runtime/speech-cpu/"):
                _error(errors, relative, "base profile must not contain the speech runtime tree")
    manifest = root / "AppxManifest.xml"
    identity = None
    if not manifest.is_file() or linked(manifest):
        errors.append({"path": "AppxManifest.xml", "reason": "package manifest missing"})
    else:
        if manifest.stat().st_size > 16 * 1024 * 1024:
            raise ValueError("Manifest exceeds inspection limit.")
        tree = ET.parse(manifest)
        identity_node = tree.find("{*}Identity")
        if identity_node is None:
            errors.append({"path": "AppxManifest.xml", "reason": "package identity missing"})
        else:
            identity = {key: identity_node.get(key) for key in
                        ("Name", "Publisher", "Version", "ProcessorArchitecture")}
            if any(not value for value in identity.values()):
                errors.append({"path": "AppxManifest.xml", "reason": "package identity fields missing"})
            if identity["ProcessorArchitecture"] != "x64":
                errors.append({"path": "AppxManifest.xml", "reason": "only x64 is supported by current build"})
    runtime_closure = None
    offline_licensing = None
    if profile == "speech-cpu-v1":
        runtime_closure, offline_licensing = _audit_speech_profile(
            root, inputs_path, errors, admitted_files)
    notice_bundle = _audit_model_notices(root, admitted_files, errors)
    return {"schema_version": 1, "file_count": count, "total_bytes": size,
            "identity": identity, "audit_pass": not errors, "errors": errors,
            "profile": profile, "runtime_closure": runtime_closure,
            "offline_licensing": offline_licensing,
            "model_notices": notice_bundle,
            "audit_scope": "whole-package known-pattern denylist, pinned model notices, and profile-aware exact speech/crypto closure; does not prove absence of all secrets or redistribution approval",
            "store_certification": "not_evaluated", "model_bundle_policy": "none"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--profile", choices=("base", "speech-cpu-v1"), required=True)
    parser.add_argument("--inputs", type=Path)
    args = parser.parse_args()
    try:
        report = audit(args.directory, profile=args.profile, inputs_path=args.inputs)
    except (OSError, ValueError, ET.ParseError, stage.InputError, stage.StageError) as error:
        print(json.dumps({"audit_pass": False, "error_type": type(error).__name__,
                          "message": "Package input could not be completely inspected."}))
        return 1
    print(json.dumps(report, indent=2))
    return 0 if report["audit_pass"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
