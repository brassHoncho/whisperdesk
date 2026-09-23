"""Validate and stage the pinned Harper grammar runtime closure."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import hashlib
import json
from pathlib import Path
import shutil
import stat


PINNED_VERSION = "2.6.0"
PINNED_EXECUTABLE_SIZE = 58_918_400
PINNED_EXECUTABLE_SHA256 = "2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038"
PINNED_LICENSE_SIZE = 11_343
PINNED_LICENSE_SHA256 = "516659B5EBCA507444FA0FC6ED97A01863CE081C2A04771C6F0CD7BEFCEF1008"
PINNED_RECEIPT_SIZE = 1_058
PINNED_RECEIPT_SHA256 = "AE42385E1AA597DB975FBE5473B3A77FE813C4417110558BF52AF188F69CF385"
CANONICAL_RECEIPT_PATH = (
    Path(__file__).resolve().parents[1] / "packaging" / "harper" / "runtime-receipt.json"
)
UPSTREAM_RELEASE_URL = (
    "https://github.com/Automattic/harper/releases/download/v2.6.0/"
    "harper-ls-x86_64-pc-windows-msvc.zip"
)
EXECUTABLE_NAME = "harper-ls.exe"
LICENSE_NAME = "harper-ls-LICENSE.txt"
RECEIPT_NAME = "harper-ls-receipt.json"


class StageError(RuntimeError):
    """The requested stage cannot be produced safely."""


@dataclass(frozen=True)
class _Pins:
    version: str = PINNED_VERSION
    executable_size: int = PINNED_EXECUTABLE_SIZE
    executable_sha256: str = PINNED_EXECUTABLE_SHA256
    license_size: int = PINNED_LICENSE_SIZE
    license_sha256: str = PINNED_LICENSE_SHA256
    receipt_path: Path = CANONICAL_RECEIPT_PATH
    receipt_size: int = PINNED_RECEIPT_SIZE
    receipt_sha256: str = PINNED_RECEIPT_SHA256
    release_url: str = UPSTREAM_RELEASE_URL


_PINS = _Pins()


def _linked(path: Path) -> bool:
    try:
        info = path.lstat()
    except FileNotFoundError:
        return False
    return path.is_symlink() or bool(getattr(info, "st_file_attributes", 0) & 0x400)


def _reject_link_chain(path: Path, label: str) -> None:
    current = path
    chain = [current, *current.parents]
    for candidate in chain:
        if (candidate.exists() or candidate.is_symlink()) and _linked(candidate):
            raise StageError(f"{label} cannot contain a symlink or reparse point: {candidate}")


def _hash_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest().upper()


def _source_file(path: Path, label: str) -> Path:
    if not path.is_absolute():
        raise StageError(f"{label} must be an absolute path.")
    _reject_link_chain(path, label)
    if not path.is_file():
        raise StageError(f"{label} must be an existing regular file.")
    return path


def _verify_executable(path: Path, pins: _Pins) -> dict[str, object]:
    size = path.stat().st_size
    digest = _hash_file(path)
    if size != pins.executable_size:
        raise StageError(f"Harper executable size mismatch: expected {pins.executable_size}, got {size}.")
    if digest != pins.executable_sha256.upper():
        raise StageError("Harper executable SHA-256 mismatch.")
    return {"name": EXECUTABLE_NAME, "bytes": size, "sha256": digest}


def _verify_license(path: Path, pins: _Pins) -> dict[str, object]:
    size = path.stat().st_size
    if size != pins.license_size:
        raise StageError(f"Harper license size mismatch: expected {pins.license_size}, got {size}.")
    digest = _hash_file(path)
    if digest != pins.license_sha256.upper():
        raise StageError("Harper license SHA-256 mismatch.")
    return {"name": LICENSE_NAME, "bytes": size, "sha256": digest}


def _verify_receipt(path: Path, pins: _Pins) -> tuple[bytes, dict[str, object]]:
    size = path.stat().st_size
    if size > 8192 or size != pins.receipt_size:
        raise StageError(f"Harper receipt size mismatch: expected {pins.receipt_size}, got {size}.")
    try:
        with path.open("rb") as stream:
            receipt_bytes = stream.read(8193)
    except OSError as error:
        raise StageError("Harper receipt could not be read.") from error
    if len(receipt_bytes) > 8192:
        raise StageError("Harper receipt exceeds the bounded read limit.")
    if len(receipt_bytes) != size:
        raise StageError("Harper receipt changed while it was being read.")
    digest = hashlib.sha256(receipt_bytes).hexdigest().upper()
    if digest != pins.receipt_sha256.upper():
        raise StageError("Harper receipt SHA-256 mismatch.")
    try:
        receipt = json.loads(receipt_bytes.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as error:
        raise StageError("Harper receipt is not valid UTF-8 JSON.") from error
    if not isinstance(receipt, dict):
        raise StageError("Harper receipt must be a JSON object.")
    expected_executable = {
        "name": EXECUTABLE_NAME,
        "bytes": pins.executable_size,
        "sha256": pins.executable_sha256.upper(),
    }
    expected_license = {
        "name": LICENSE_NAME,
        "bytes": pins.license_size,
        "sha256": pins.license_sha256.upper(),
    }
    if (receipt.get("schema_version") != 1
            or receipt.get("artifact") != "harper-ls"
            or receipt.get("version") != pins.version
            or receipt.get("executable") != expected_executable
            or receipt.get("license") != expected_license
            or receipt.get("upstream_release_url") != pins.release_url
            or not isinstance(receipt.get("source_artifact_archive"), str)
            or not receipt["source_artifact_archive"].strip()):
        raise StageError("Harper receipt identity does not match the pinned runtime.")
    return receipt_bytes, receipt


def _copy_verified(source: Path, destination: Path, expected: dict[str, object]) -> None:
    destination.parent.mkdir(parents=True, exist_ok=True)
    with source.open("rb") as reader, destination.open("xb") as writer:
        shutil.copyfileobj(reader, writer, length=1024 * 1024)
    if destination.stat().st_size != expected["bytes"] or _hash_file(destination) != expected["sha256"]:
        raise StageError(f"Staged file verification failed: {destination.name}.")


def _stage(executable_path: Path, license_path: Path, output: Path,
           source_artifact_archive: str, pins: _Pins = _PINS) -> dict[str, object]:
    if not isinstance(source_artifact_archive, str) or not source_artifact_archive.strip():
        raise StageError("source_artifact_archive must be a non-empty recovery label.")
    executable = _source_file(Path(executable_path), "Harper executable path")
    license_file = _source_file(Path(license_path), "Harper license path")
    receipt_file = _source_file(Path(pins.receipt_path), "Harper receipt path")
    output = Path(output)
    if not output.is_absolute():
        raise StageError("Output path must be absolute.")
    if output.exists() or output.is_symlink():
        raise StageError("Output path already exists; staging never overwrites.")
    if not output.parent.is_dir():
        raise StageError("Output parent must already exist.")
    _reject_link_chain(output.parent, "Output parent")

    executable_record = _verify_executable(executable, pins)
    license_record = _verify_license(license_file, pins)
    receipt_bytes, receipt = _verify_receipt(receipt_file, pins)
    output.mkdir()
    _copy_verified(executable, output / EXECUTABLE_NAME, executable_record)
    _copy_verified(license_file, output / LICENSE_NAME, license_record)
    _copy_verified(receipt_file, output / RECEIPT_NAME,
                   {"bytes": len(receipt_bytes), "sha256": hashlib.sha256(receipt_bytes).hexdigest().upper()})
    return {"stage_pass": True, "output": str(output.resolve()), **receipt,
            "recovery_label": source_artifact_archive}


def stage_grammar_runtime(executable_path: Path, license_path: Path, output: Path,
                          source_artifact_archive: str) -> dict[str, object]:
    """Stage using the immutable public Harper pins."""
    return _stage(executable_path, license_path, output, source_artifact_archive, _PINS)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", required=True, type=Path)
    parser.add_argument("--license", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--source-artifact-archive", required=True)
    args = parser.parse_args()
    try:
        result = stage_grammar_runtime(args.executable, args.license, args.output,
                                       args.source_artifact_archive)
    except (StageError, OSError) as error:
        print(json.dumps({"stage_pass": False, "error_type": type(error).__name__,
                          "message": str(error)}))
        return 1
    print(json.dumps(result, indent=2, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
