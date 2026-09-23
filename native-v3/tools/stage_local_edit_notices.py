"""Stage pinned notice evidence for the accepted static CPU editor, without executing it."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import stat

BUNDLE_MANIFEST_SHA256 = "514fc2bed1d8d34b0860e278bafa4449d442e03bff1fb2aedbe4e11f9029f72c"
INVENTORY_SHA256 = "42c759bc051f739f6e488d37b026ef84bc9969b664d0bf9c17d54fb031fb8299"
HELPER_SHA256 = "78b35266fd38daeb0b7d11d0182571f53115bd715c848e79866029bbf5345b06"
HELPER_BYTES = 4763648
SOURCE_COMMIT = "5266f24da75dc449bd56cbed7addb9c8e4a6a73e"
FILES = {"LLAMA-MIT.txt", "LLAMA-AUTHORS.txt", "JSON-HPP-MIT.txt",
         "INLINE-ATTRIBUTIONS.txt", "ABSEIL-APACHE-2.0.txt"}
BUNDLE_DIRECTORY = "Notices/LocalEdit/llama-5266f24-cpu-static"


def plain_path(path: Path) -> Path:
    path = path.absolute()
    for part in (path, *path.parents):
        info = part.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise ValueError("Linked notice evidence paths are not supported.")
    return path


def read_pinned(path: Path, digest: str, limit: int) -> bytes:
    path = plain_path(path)
    if not path.is_file():
        raise ValueError("Evidence must be a regular file.")
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    if len(data) > limit or hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Evidence differs from its reviewed pin: {path.name}")
    return data


def verify_bundle(bundle: Path) -> dict[str, bytes]:
    manifest_bytes = read_pinned(bundle / "manifest.json", BUNDLE_MANIFEST_SHA256, 16384)
    manifest = json.loads(manifest_bytes)
    if manifest["sourceCommit"] != SOURCE_COMMIT or set(manifest["files"]) != FILES:
        raise ValueError("Notice manifest does not match the reviewed static editor.")
    result = {"manifest.json": manifest_bytes}
    for name, record in manifest["files"].items():
        data = read_pinned(bundle / name, record["sha256"], record["bytes"])
        if len(data) != record["bytes"]:
            raise ValueError("Notice size differs from its reviewed pin.")
        result[name] = data
    return result


def stage(bundle: Path, helper: Path, accepted_build: Path, accepted_build_sha256: str,
          inventory: Path, output: Path) -> dict:
    output = output.absolute()
    if output.exists() or output.is_symlink():
        raise ValueError("Notice artifact output must be new.")
    # Inputs are verified before creating output. Notice bytes are retained in memory.
    verified = verify_bundle(bundle)
    inventory_bytes = read_pinned(inventory, INVENTORY_SHA256, 256 * 1024)
    snapshot = json.loads(inventory_bytes)
    if accepted_build_sha256.lower() != snapshot["acceptedBuildSha256"]:
        raise ValueError("Accepted build differs from the notice inventory's build identity.")
    build_bytes = read_pinned(accepted_build, accepted_build_sha256.lower(), 1024 * 1024)
    build = json.loads(build_bytes)
    if (build["schema"] != "whisperdesk-local-edit-accepted-build-v4" or
            build["phase"] != "Compile" or build["source"]["commit"] != SOURCE_COMMIT or
            not build["source"]["clean"] or build["nativeBuild"]["exitCode"] != 0 or
            build["nativeBuild"]["cleanupUncertain"] or not build["nativeBuild"]["outputSettled"]):
        raise ValueError("The supplied record is not the accepted pinned editor build.")
    expected = {"bytes": HELPER_BYTES, "sha256": HELPER_SHA256}
    if snapshot["helper"] != expected or snapshot["sourceCommit"] != SOURCE_COMMIT:
        raise ValueError("Inventory does not describe the pinned editor.")
    if not any(item["name"] == "compiled-WhisperDesk.Edit.exe" and
               item["bytes"] == HELPER_BYTES and item["sha256"] == HELPER_SHA256
               for item in build["compiledBinarySources"]):
        raise ValueError("Accepted build does not contain the pinned editor identity.")
    helper = plain_path(helper)
    if not helper.is_file() or helper.stat().st_size != HELPER_BYTES:
        raise ValueError("Editor byte count differs from its accepted identity.")
    with helper.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if digest != HELPER_SHA256:
        raise ValueError("Editor SHA-256 differs from its accepted identity.")
    # Require an existing real parent; do not stage in the accepted runtime tree.
    plain_path(output.parent)
    protected = [Path(build["buildRoot"]).resolve(), Path(build["source"]["path"]).resolve(),
                 helper.parent.resolve()]
    protected.extend(Path(item["path"]).parent.resolve() for item in build["binaries"])
    resolved_output = output.resolve()
    if any(resolved_output == root or resolved_output.is_relative_to(root) for root in protected):
        raise ValueError("Stage notice evidence outside the accepted runtime and source trees.")
    destination = output / BUNDLE_DIRECTORY
    destination.mkdir(parents=True, exist_ok=False)
    for name, data in verified.items():
        with (destination / name).open("xb") as stream:
            stream.write(data)
    with (output / "dependency-inventory.json").open("xb") as stream:
        stream.write(inventory_bytes)
    report = {"schemaVersion": 1, "bundleId": "llama-5266f24-cpu-static",
              "noticeFiles": len(verified), "noticeManifestSha256": BUNDLE_MANIFEST_SHA256,
              "acceptedBuildSha256": accepted_build_sha256.lower(), "helper": expected,
              "sourceCommit": SOURCE_COMMIT, "dependencyInventorySha256": INVENTORY_SHA256,
              "upstreamDependencyFiles": len(snapshot["upstreamFiles"]),
              "noticeDirectory": BUNDLE_DIRECTORY, "helperExecuted": False,
              "modelOpened": False, "networkUsed": False,
              "distributionClearance": "not_evaluated",
              "remainingGates": ["delivery integration", "Microsoft static runtime review",
                                 "Qwen model provenance and terms", "native product acceptance"]}
    with (output / "notice-stage-report.json").open("x", encoding="utf-8", newline="\n") as stream:
        stream.write(json.dumps(report, indent=2) + "\n")
    return report


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("bundle", "helper", "accepted-build", "inventory", "output"):
        parser.add_argument("--" + name, required=True, type=Path)
    parser.add_argument("--accepted-build-sha256", required=True)
    args = parser.parse_args()
    print(json.dumps(stage(args.bundle, args.helper, args.accepted_build,
                           args.accepted_build_sha256, args.inventory, args.output), indent=2))


if __name__ == "__main__":
    main()
