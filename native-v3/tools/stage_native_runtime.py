"""Validate and stage the fixed speech-cpu-v1 native runtime closure."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import stat


MAX_JSON_BYTES = 128 * 1024
MAX_FILE_RECORDS = 32
MAX_RELATIVE_PATH = 240
PROFILE = "speech-cpu-v1"
ARCHITECTURE = "x64"
MANIFEST_DESTINATION = "Runtime/speech-cpu/runtime-package.json"
VENDOR_RELEASE_ASSET = "nemo-speech-0.1.0-windows-x86_64-cpu.zip"
VENDOR_RELEASE_BYTES = 4730421
VENDOR_RELEASE_SHA256 = "5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6"
VENDOR_RELEASE_URL = "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip"
RUNTIME_DESTINATIONS = (
    "Runtime/speech-cpu/speech-host.exe",
    "Runtime/speech-cpu/runtime/nemo_speech_asr_c.dll",
    "Runtime/speech-cpu/runtime/nemo_speech_asr.dll",
    "Runtime/speech-cpu/runtime/ggml.dll",
    "Runtime/speech-cpu/runtime/ggml-base.dll",
    "Runtime/speech-cpu/runtime/ggml-cpu.dll",
    "Runtime/speech-cpu/runtime/msvcp140.dll",
    "Runtime/speech-cpu/runtime/vcruntime140.dll",
    "Runtime/speech-cpu/runtime/vcruntime140_1.dll",
    "Runtime/speech-cpu/runtime/vcomp140.dll",
)
NOTICE_DESTINATIONS = (
    "Runtime/speech-cpu/notices/nlohmann-json-LICENSE.MIT",
    "Runtime/speech-cpu/notices/nlohmann-json.md",
    "Runtime/speech-cpu/notices/nemo-speech/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/NOTICE",
    "Runtime/speech-cpu/notices/nemo-speech/THIRD_PARTY_NOTICES.md",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/cpp-httplib/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/ggml/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/llama.cpp/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/miniaudio/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/abseil/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/protobuf/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/sentencepiece/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/utf8-range/LICENSE",
    "Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md",
)
EXPECTED_DESTINATIONS = RUNTIME_DESTINATIONS + NOTICE_DESTINATIONS
LOWER_HEX_64 = re.compile(r"[0-9a-f]{64}\Z")
LOWER_HEX_40 = re.compile(r"[0-9a-f]{40}\Z")


class InputError(ValueError):
    """The reviewed input record is malformed or outside the fixed profile."""


class StageError(RuntimeError):
    """The filesystem cannot produce the exact reviewed stage."""


def _pairs_without_duplicates(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise InputError(f"Duplicate JSON key: {key}")
        result[key] = value
    return result


def _exact_keys(value, expected, label):
    if not isinstance(value, dict):
        raise InputError(f"{label} must be an object.")
    actual = set(value)
    expected = set(expected)
    if actual != expected:
        raise InputError(f"{label} keys must be exactly {sorted(expected)}.")


def _text(value, label, *, nullable=False):
    if nullable and value is None:
        return
    if not isinstance(value, str) or not value:
        raise InputError(f"{label} must be a non-empty string.")


def _integer(value, label):
    if isinstance(value, bool) or not isinstance(value, int) or value < 0:
        raise InputError(f"{label} must be a non-negative integer.")


def _digest(value, label, length=64):
    matcher = LOWER_HEX_64 if length == 64 else LOWER_HEX_40
    if not isinstance(value, str) or not matcher.fullmatch(value):
        raise InputError(f"{label} must be lowercase hexadecimal with length {length}.")


def _relative(value, label):
    _text(value, label)
    if len(value) > MAX_RELATIVE_PATH:
        raise InputError(f"{label} exceeds {MAX_RELATIVE_PATH} characters.")
    if "\\" in value or value.startswith("/") or value.startswith("//"):
        raise InputError(f"{label} must be a normalized relative POSIX path.")
    if re.match(r"^[A-Za-z]:", value):
        raise InputError(f"{label} cannot contain a drive prefix.")
    parts = PurePosixPath(value).parts
    if not parts or any(part in ("", ".", "..") for part in parts):
        raise InputError(f"{label} cannot contain traversal or empty segments.")
    return value


def _validate_components(components):
    _exact_keys(components, ("speech_host", "vendor_runtime"), "components")
    host = components["speech_host"]
    _exact_keys(host, ("name", "source_commit", "source_tree_sha256", "compiler",
                       "build_flags", "headers", "notice_destinations"), "speech_host")
    _text(host["name"], "speech_host.name")
    _digest(host["source_commit"], "speech_host.source_commit", 40)
    _digest(host["source_tree_sha256"], "speech_host.source_tree_sha256")
    compiler = host["compiler"]
    _exact_keys(compiler, ("name", "version", "target_architecture"), "speech_host.compiler")
    for key in ("name", "version"):
        _text(compiler[key], f"speech_host.compiler.{key}")
    if compiler["target_architecture"] != ARCHITECTURE:
        raise InputError("speech_host compiler target must be x64.")
    flags = host["build_flags"]
    if not isinstance(flags, list) or not flags or any(not isinstance(flag, str) or not flag for flag in flags):
        raise InputError("speech_host.build_flags must be a non-empty string list.")
    headers = host["headers"]
    if not isinstance(headers, list) or len(headers) != 2:
        raise InputError("speech_host.headers must contain exactly two reviewed headers.")
    header_names = []
    for index, header in enumerate(headers):
        _exact_keys(header, ("name", "version", "workspace_source", "bytes", "sha256"),
                    f"speech_host.headers[{index}]")
        _text(header["name"], f"speech_host.headers[{index}].name")
        _text(header["version"], f"speech_host.headers[{index}].version")
        _relative(header["workspace_source"], f"speech_host.headers[{index}].workspace_source")
        _integer(header["bytes"], f"speech_host.headers[{index}].bytes")
        _digest(header["sha256"], f"speech_host.headers[{index}].sha256")
        header_names.append(header["name"])
    if header_names != ["nlohmann-json", "nemo-speech-asr"]:
        raise InputError("speech_host headers are not the fixed reviewed pair.")
    if host["notice_destinations"] != list(NOTICE_DESTINATIONS[:2]):
        raise InputError("speech_host notice destinations do not match the fixed profile.")

    vendor = components["vendor_runtime"]
    _exact_keys(vendor, ("name", "version", "release_asset", "release_asset_bytes",
                         "release_asset_sha256", "release_url", "upstream_revision",
                         "compiler", "notice_destinations"), "vendor_runtime")
    if vendor["name"] != "NVIDIA NeMo-Speech.cpp" or vendor["version"] != "v0.1.0":
        raise InputError("vendor runtime identity must be NVIDIA NeMo-Speech.cpp v0.1.0.")
    for key in ("release_asset", "release_url"):
        _text(vendor[key], f"vendor_runtime.{key}")
    _integer(vendor["release_asset_bytes"], "vendor_runtime.release_asset_bytes")
    _digest(vendor["release_asset_sha256"], "vendor_runtime.release_asset_sha256")
    if (vendor["release_asset"] != VENDOR_RELEASE_ASSET or
            vendor["release_asset_bytes"] != VENDOR_RELEASE_BYTES or
            vendor["release_asset_sha256"] != VENDOR_RELEASE_SHA256 or
            vendor["release_url"] != VENDOR_RELEASE_URL):
        raise InputError("vendor release receipt differs from the reviewed v0.1.0 CPU asset.")
    if vendor["upstream_revision"] is not None or vendor["compiler"] is not None:
        raise InputError("unknown vendor revision and compiler must remain explicit null values.")
    if vendor["notice_destinations"] != list(NOTICE_DESTINATIONS[2:13]):
        raise InputError("vendor notice destinations do not match the fixed profile.")


def _validate_offline_licensing(value):
    _exact_keys(value, ("notice_destination", "dependencies"), "offline_licensing")
    if value["notice_destination"] != NOTICE_DESTINATIONS[-1]:
        raise InputError("offline licensing notice destination is not fixed.")
    dependencies = value["dependencies"]
    if not isinstance(dependencies, list) or len(dependencies) != 2:
        raise InputError("offline licensing must contain exactly two dependencies.")
    expected = (("NSec.Cryptography", "26.4.0", "NSec.Cryptography.dll"),
                ("libsodium", "1.0.22", "libsodium.dll"))
    for index, (dependency, identity) in enumerate(zip(dependencies, expected)):
        _exact_keys(dependency, ("name", "version", "package_path", "bytes", "sha256"),
                    f"offline_licensing.dependencies[{index}]")
        if (dependency["name"], dependency["version"], dependency["package_path"]) != identity:
            raise InputError("offline licensing dependency identity/order/package path changed.")
        _relative(dependency["package_path"], f"offline_licensing.dependencies[{index}].package_path")
        _integer(dependency["bytes"], f"offline_licensing.dependencies[{index}].bytes")
        _digest(dependency["sha256"], f"offline_licensing.dependencies[{index}].sha256")
    paths = [item["package_path"].casefold() for item in dependencies]
    if len(paths) != len(set(paths)):
        raise InputError("offline licensing package paths must be unique.")


def _expected_source(destination, bridge_directory, runtime_build_directory):
    if destination == RUNTIME_DESTINATIONS[0]:
        return f"{bridge_directory}/speech-host.exe"
    if destination.startswith("Runtime/speech-cpu/runtime/"):
        return (f"{runtime_build_directory}/runtime/"
                + PurePosixPath(destination).name)
    if destination == NOTICE_DESTINATIONS[0]:
        return f"{bridge_directory}/nlohmann-json-LICENSE.MIT"
    if destination == NOTICE_DESTINATIONS[1]:
        return f"{bridge_directory}/nlohmann-json.md"
    if destination == NOTICE_DESTINATIONS[-1]:
        return "native-v3/docs/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md"
    suffix = destination.removeprefix("Runtime/speech-cpu/notices/nemo-speech/")
    return (f"{runtime_build_directory}/"
            "upstream-share/licenses/nemo-speech/" + suffix)


def validate_inputs(data):
    _exact_keys(data, ("schema_version", "profile", "architecture", "components", "files",
                       "offline_licensing"), "input manifest")
    if data["schema_version"] != 1 or isinstance(data["schema_version"], bool):
        raise InputError("Only schema version 1 is supported.")
    if data["profile"] != PROFILE:
        raise InputError(f"Only profile {PROFILE} is supported by the stager.")
    if data["architecture"] != ARCHITECTURE:
        raise InputError("Only x64 inputs are supported.")
    _validate_components(data["components"])
    _validate_offline_licensing(data["offline_licensing"])
    files = data["files"]
    if not isinstance(files, list) or len(files) > MAX_FILE_RECORDS:
        raise InputError(f"files must be a list of at most {MAX_FILE_RECORDS} records.")
    if len(files) != len(EXPECTED_DESTINATIONS):
        raise InputError("files must contain the exact 24-file speech-cpu-v1 closure.")
    destinations = []
    for index, item in enumerate(files):
        _exact_keys(item, ("role", "source", "destination", "bytes", "sha256"), f"files[{index}]")
        if item["role"] not in ("host", "runtime", "notice"):
            raise InputError(f"files[{index}].role is unsupported.")
        _relative(item["source"], f"files[{index}].source")
        _relative(item["destination"], f"files[{index}].destination")
        _integer(item["bytes"], f"files[{index}].bytes")
        _digest(item["sha256"], f"files[{index}].sha256")
        destinations.append(item["destination"])
    if len({destination.casefold() for destination in destinations}) != len(destinations):
        raise InputError("Case-folded package destinations must be unique.")
    if destinations != list(EXPECTED_DESTINATIONS):
        raise InputError("Package destinations/order do not match the fixed profile.")
    bridge_source = files[0]["source"]
    bridge_directory = str(PurePosixPath(bridge_source).parent)
    if not re.fullmatch(r"native-v3/artifacts/speech/bridge-(?:[0-9a-f]{32}|fixture)", bridge_directory):
        raise InputError("Host source must be one explicit bridge artifact directory.")
    runtime_build_directory = str(PurePosixPath(files[1]["source"]).parent.parent)
    if not re.fullmatch(r"native-v3/artifacts/speech/build-[0-9a-f]{32}", runtime_build_directory):
        raise InputError("Runtime source must be one explicit speech build artifact directory.")
    for index, item in enumerate(files):
        destination = item["destination"]
        expected_role = "host" if index == 0 else ("runtime" if index < len(RUNTIME_DESTINATIONS) else "notice")
        if item["role"] != expected_role:
            raise InputError(f"Role for {destination} does not match the fixed profile.")
        if item["source"] != _expected_source(destination, bridge_directory, runtime_build_directory):
            raise InputError(f"Source for {destination} does not match the approved source root/path.")
    return data


def _linked(path):
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & 0x400)


def _reject_existing_links(path, label):
    current = Path(path)
    candidates = [current, *current.parents]
    for candidate in candidates:
        if candidate.exists() or candidate.is_symlink():
            if _linked(candidate):
                raise StageError(f"{label} cannot contain a link or reparse point: {candidate}")


def load_inputs(inputs_path):
    inputs_path = Path(inputs_path)
    _reject_existing_links(inputs_path, "Input manifest path")
    try:
        size = inputs_path.stat().st_size
    except OSError as error:
        raise StageError("Input manifest is unavailable.") from error
    if size > MAX_JSON_BYTES:
        raise InputError(f"Input manifest exceeds {MAX_JSON_BYTES} bytes.")
    try:
        raw = inputs_path.read_bytes()
        data = json.loads(raw.decode("utf-8"), object_pairs_hook=_pairs_without_duplicates)
    except (OSError, UnicodeDecodeError, json.JSONDecodeError) as error:
        raise InputError("Input manifest is not valid bounded UTF-8 JSON.") from error
    return validate_inputs(data)


def _sanitized_components(components):
    host = components["speech_host"]
    return {
        "speech_host": {
            "name": host["name"],
            "source_commit": host["source_commit"],
            "source_tree_sha256": host["source_tree_sha256"],
            "compiler": host["compiler"],
            "build_flags": host["build_flags"],
            "headers": [{key: header[key] for key in ("name", "version", "bytes", "sha256")}
                        for header in host["headers"]],
            "notice_destinations": host["notice_destinations"],
        },
        "vendor_runtime": components["vendor_runtime"],
    }


def runtime_manifest(inputs):
    validate_inputs(inputs)
    return {
        "schema_version": 1,
        "profile": inputs["profile"],
        "architecture": inputs["architecture"],
        "components": _sanitized_components(inputs["components"]),
        "files": [{key: item[key] for key in ("role", "destination", "bytes", "sha256")}
                  for item in inputs["files"]],
        "offline_licensing": inputs["offline_licensing"],
    }


def render_runtime_manifest(inputs):
    return (json.dumps(runtime_manifest(inputs), indent=2, sort_keys=True,
                       ensure_ascii=True, separators=(",", ": ")) + "\n").encode("utf-8")


def hash_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as stream:
        while chunk := stream.read(65536):
            digest.update(chunk)
    return digest.hexdigest()


def _verify_file(path, item, label):
    if not path.is_file() or _linked(path):
        raise StageError(f"{label} is missing, not a file, or linked: {item['source']}")
    actual_bytes = path.stat().st_size
    if actual_bytes != item["bytes"]:
        raise StageError(f"{label} length mismatch: {item['source']}")
    if hash_file(path) != item["sha256"]:
        raise StageError(f"{label} SHA-256 mismatch: {item['source']}")


def stage_runtime(workspace_root, inputs_path, output):
    inputs = load_inputs(inputs_path)
    workspace_root = Path(workspace_root)
    output = Path(output)
    _reject_existing_links(workspace_root, "Workspace root")
    if not workspace_root.is_dir():
        raise StageError("Workspace root must be an existing directory.")
    workspace_resolved = workspace_root.resolve(strict=True)
    inputs_resolved = Path(inputs_path).resolve(strict=True)
    try:
        inputs_resolved.relative_to(workspace_resolved)
    except ValueError as error:
        raise StageError("Input manifest must be within the workspace root.") from error
    if output.exists() or output.is_symlink():
        raise StageError("Output path already exists; staging never overwrites.")
    if not output.parent.is_dir():
        raise StageError("Output parent must already exist.")
    _reject_existing_links(output.parent, "Output parent")

    verified = []
    for item in inputs["files"]:
        source = workspace_resolved.joinpath(*PurePosixPath(item["source"]).parts)
        _reject_existing_links(source, "Source path")
        try:
            source.resolve(strict=True).relative_to(workspace_resolved)
        except (OSError, ValueError) as error:
            raise StageError(f"Source escapes or is unavailable: {item['source']}") from error
        _verify_file(source, item, "Source")
        verified.append((item, source))

    output.mkdir()
    total_bytes = 0
    for item, source in verified:
        destination = output.joinpath(*PurePosixPath(item["destination"]).parts)
        destination.parent.mkdir(parents=True, exist_ok=True)
        with source.open("rb") as reader, destination.open("xb") as writer:
            shutil.copyfileobj(reader, writer, length=65536)
        _verify_file(destination, item, "Staged file")
        total_bytes += item["bytes"]
    manifest_bytes = render_runtime_manifest(inputs)
    manifest_path = output.joinpath(*PurePosixPath(MANIFEST_DESTINATION).parts)
    manifest_path.parent.mkdir(parents=True, exist_ok=True)
    with manifest_path.open("xb") as stream:
        stream.write(manifest_bytes)
    return {
        "profile": PROFILE,
        "architecture": ARCHITECTURE,
        "file_count": len(verified),
        "total_bytes": total_bytes,
        "manifest_path": MANIFEST_DESTINATION,
        "manifest_bytes": len(manifest_bytes),
        "manifest_sha256": hashlib.sha256(manifest_bytes).hexdigest(),
        "output": str(output.resolve()),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--workspace-root", required=True, type=Path)
    parser.add_argument("--inputs", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    try:
        result = stage_runtime(args.workspace_root, args.inputs, args.output)
    except (InputError, StageError, OSError) as error:
        print(json.dumps({"stage_pass": False, "error_type": type(error).__name__, "message": str(error)}))
        return 1
    print(json.dumps({"stage_pass": True, **result}, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
