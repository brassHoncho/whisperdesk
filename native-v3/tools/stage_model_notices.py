"""Stage the pinned Nemotron model notice bundle without network access."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

MODEL_ID = "nemotron-en-0.6b-q8"
MODEL_BYTES = 699872960
MODEL_SHA256 = "d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d"
FILES = {"Notice.txt", "MODEL-CARD.md", "NVIDIA-Open-Model-License.pdf", "NVIDIA-Trustworthy-AI-Terms.pdf"}
MANIFEST_SHA256 = "e8ed87ba219cbf5ddcdb58977f3c4b00497bf1d812150f6343d90609d4203e96"
PACKAGE_DIRECTORY = "Notices/" + MODEL_ID


def verified_bundle(source: Path) -> dict[str, bytes]:
    """Read and verify fixed notice bytes without changing the inspected directory."""
    source = Path(source)
    if source.is_symlink() or not source.is_dir():
        raise ValueError("Notice source must be a real directory.")
    if (source / "manifest.json").is_symlink():
        raise ValueError("Notice manifest cannot be a link.")
    with (source / "manifest.json").open("rb") as manifest_file:
        manifest_bytes = manifest_file.read(16385)
    if len(manifest_bytes) > 16384:
        raise ValueError("Notice manifest exceeds the supported bound.")
    if hashlib.sha256(manifest_bytes).hexdigest() != MANIFEST_SHA256:
        raise ValueError("Notice manifest differs from the reviewed SHA-256 pin.")
    manifest = json.loads(manifest_bytes)
    if manifest["schemaVersion"] != 1 or manifest["model"] != {
        "id": MODEL_ID, "bytes": MODEL_BYTES, "sha256": MODEL_SHA256
    } or set(manifest["files"]) != FILES:
        raise ValueError("Notice manifest does not match the fixed model bundle.")
    verified = {}
    for name in sorted(FILES):
        path = source / name
        if path.is_symlink():
            raise ValueError("Notice inputs cannot be links.")
        record = manifest["files"][name]
        if not isinstance(record["bytes"], int) or not 0 < record["bytes"] <= 1024 * 1024:
            raise ValueError("Notice input exceeds the supported bound.")
        with path.open("rb") as source_file:
            data = source_file.read(record["bytes"] + 1)
        if len(data) != record["bytes"] or hashlib.sha256(data).hexdigest() != record["sha256"]:
            raise ValueError(f"Notice input failed integrity verification: {name}")
        if name.endswith(".pdf") and not data.startswith(b"%PDF-"):
            raise ValueError("License input is not a PDF.")
        verified[name] = data
    if verified["Notice.txt"].decode("utf-8").strip() != "Licensed by NVIDIA Corporation under the NVIDIA Open Model License":
        raise ValueError("The required NVIDIA attribution is missing.")
    verified["manifest.json"] = manifest_bytes
    return verified


def stage(source: Path, output: Path, model_bytes: int, model_sha256: str) -> dict:
    if model_bytes != MODEL_BYTES or model_sha256.lower() != MODEL_SHA256:
        raise ValueError("Notice bundle does not describe the supplied model identity.")
    output = Path(output)
    if output.exists() or output.is_symlink():
        raise ValueError("Notice output must be new.")
    verified = verified_bundle(source)
    # Stage only verified in-memory bytes; inputs cannot change between verification and copying.
    output.mkdir(parents=True, exist_ok=False)
    for name, data in verified.items():
        with (output / name).open("xb") as destination:
            destination.write(data)
    return {"modelId": MODEL_ID, "files": len(FILES),
            "manifestSha256": MANIFEST_SHA256,
            "output": str(output.resolve()), "networkUsed": False}


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--model-bytes", required=True, type=int)
    parser.add_argument("--model-sha256", required=True)
    args = parser.parse_args()
    print(json.dumps(stage(args.source, args.output, args.model_bytes, args.model_sha256), indent=2))


if __name__ == "__main__":
    main()
