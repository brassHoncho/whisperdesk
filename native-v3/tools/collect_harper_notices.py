"""Collect an offline, conservative Harper notice inventory; never clear distribution gates."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import tarfile
import tomllib

SOURCE_COMMIT = "8d78fe55ba2bdc0349b75418d307cb3a35e474ed"
LOCK_SHA256 = "a42696a938577f94c3700b6d5aa690fbfb0e27de60fbd7def349fedd7289dd41"
REGISTRY = "registry+https://github.com/rust-lang/crates.io-index"
MAX_INPUT = 16 * 1024 * 1024
MAX_ARCHIVE = 32 * 1024 * 1024
MAX_ARCHIVES_TOTAL = 256 * 1024 * 1024
MAX_NOTICE = 2 * 1024 * 1024
MAX_NOTICES_TOTAL = 32 * 1024 * 1024
SUPPLEMENTAL_ROOT = Path(__file__).resolve().parents[1] / "packaging" / "harper" / "supplemental"
SUPPLEMENTAL_SHA256 = "91b87252947ce92f7ee4d536bf36c09836e4804b8db294daf228448bcc652891"


class InventoryError(ValueError):
    pass


def require(condition: bool, message: str) -> None:
    if not condition:
        raise InventoryError(message)


def no_links(path: Path) -> None:
    for part in (path, *path.parents):
        if part.exists() or part.is_symlink():
            info = part.lstat()
            require(not part.is_symlink() and not (getattr(info, "st_file_attributes", 0) & 0x400),
                    f"Linked path is not allowed: {part}")


def bounded_read(path: Path, limit: int = MAX_INPUT) -> bytes:
    no_links(path)
    require(path.is_file() and path.stat().st_size <= limit, f"Missing or oversized input: {path}")
    with path.open("rb") as source:
        data = source.read(limit + 1)
    require(len(data) <= limit, f"Input grew beyond bound: {path}")
    return data


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def safe_relative(value: str) -> str:
    path = PurePosixPath(value)
    require(bool(value) and not path.is_absolute() and "\\" not in value and ":" not in value,
            f"Invalid relative path: {value}")
    require(all(part not in ("", ".", "..") and part.rstrip(". ") == part
                and part.split(".")[0].upper() not in
                {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}
                for part in value.split("/")), f"Unsafe path component: {value}")
    return value


def tree_pairs(data: bytes) -> set[tuple[str, str]]:
    result = set()
    for line in data.decode("utf-8").splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r"([A-Za-z0-9_-]+) v([A-Za-z0-9_.+-]+)(?: \([^\r\n]*\))?(?: \(\*\))?", line)
        require(match is not None, f"Unrecognized Cargo tree line: {line[:150]}")
        result.add((match[1], match[2]))
    require(1 <= len(result) <= 1000 and ("harper-ls", "2.6.0") in result, "Invalid Harper tree root/count")
    return result


def is_notice(relative: str, explicit: str | None) -> bool:
    if relative == explicit:
        return True
    return any(re.match(r"^(licen[cs]e|copying|copyright|notice)(?:$|[._-]|s$)", part, re.I)
               for part in PurePosixPath(relative).parts)


def crate_notices(archive: Path, name: str, version: str, expected_hash: str) -> tuple[dict, dict[str, bytes], dict]:
    raw = bounded_read(archive, MAX_ARCHIVE)
    require(digest(raw) == expected_hash, f"Crate checksum mismatch: {name} {version}")
    # Open the verified bytes, not a second path read that could observe a replacement.
    import io
    prefix = f"{name}-{version}/"
    entries = {}
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as source:
        total = entry_count = 0
        for entry in source:
            entry_count += 1
            require(entry_count <= 20000, f"Too many crate entries: {name}")
            require(entry.name.startswith(prefix), f"Unexpected crate root: {name}")
            relative = entry.name[len(prefix):].rstrip("/")
            if entry.isdir():
                if relative:
                    safe_relative(relative)
                continue
            safe_relative(relative)
            require(entry.isfile(), f"Non-regular crate entry: {name}/{relative}")
            require(relative not in entries, f"Duplicate crate entry: {name}/{relative}")
            total += entry.size
            require(0 <= entry.size <= 200 * 1024 * 1024 and total <= 256 * 1024 * 1024,
                    f"Crate expansion limit: {name}")
            entries[relative] = entry
        require("Cargo.toml" in entries, f"Crate has no manifest: {name}")

        def read_entry(entry: tarfile.TarInfo, limit: int) -> bytes:
            require(entry.size <= limit, f"Oversized notice/manifest: {name}/{entry.name}")
            with source.extractfile(entry) as stream:
                data = stream.read(limit + 1)
            require(len(data) == entry.size and len(data) <= limit, f"Invalid crate entry bytes: {name}")
            return data

        manifest = tomllib.loads(read_entry(entries["Cargo.toml"], MAX_NOTICE).decode("utf-8"))
        package = manifest["package"]
        require(package["name"] == name and package["version"] == version, f"Crate identity mismatch: {name}")
        explicit = package.get("license-file")
        if explicit:
            safe_relative(explicit)
        notices = {}
        notice_names = set()
        for entry in entries.values():
            relative = entry.name[len(prefix):]
            if is_notice(relative, explicit):
                # Crates can contain README/readme source files. Only extracted
                # notices need unique Windows destination names.
                require(relative.casefold() not in notice_names, f"Colliding notice paths: {name}/{relative}")
                notice_names.add(relative.casefold())
                notices[relative] = read_entry(entry, MAX_NOTICE)
                require(len(notices) <= 200 and sum(map(len, notices.values())) <= 8 * 1024 * 1024,
                        f"Too much notice material: {name}")
        vcs = (json.loads(read_entry(entries[".cargo_vcs_info.json"], MAX_NOTICE))
               if ".cargo_vcs_info.json" in entries else {})
        return package, notices, vcs


def supplemental_sources() -> dict[tuple[str, str], list[tuple[dict, dict, bytes]]]:
    """Load only the committed, pinned acquisition manifest and exact notice bytes."""
    raw = bounded_read(SUPPLEMENTAL_ROOT / "sources.json", MAX_NOTICE)
    require(digest(raw) == SUPPLEMENTAL_SHA256, "Supplemental manifest pin mismatch")
    manifest = json.loads(raw)
    require(manifest["schema_version"] == 1 and manifest["applicability_review"] == "pending",
            "Unexpected supplemental manifest status")
    require(0 < len(manifest["files"]) <= 200, "Supplemental file count limit")
    result = {}
    total = 0
    for entry in manifest["files"]:
        relative = safe_relative(entry["file"])
        notice_name = safe_relative(entry["name"])
        require(is_notice(notice_name, None), "Supplemental file is not notice material")
        require(re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/[0-9a-f]{40}", entry["upstream"]) is not None,
                "Supplemental source must use an immutable GitHub commit")
        require(entry["url"] == f"https://raw.githubusercontent.com/{entry['upstream']}/{notice_name}",
                "Supplemental URL disagreement")
        data = bounded_read(SUPPLEMENTAL_ROOT / relative, MAX_NOTICE)
        require(len(data) == entry["bytes"] and digest(data) == entry["sha256"].lower(),
                "Supplemental notice bytes mismatch")
        total += len(data)
        require(total <= MAX_NOTICES_TOTAL, "Supplemental byte limit")
        require(0 < len(entry["packages"]) <= 1000, "Supplemental package count limit")
        for binding in entry["packages"]:
            result.setdefault((binding["name"], binding["version"]), []).append((entry, binding, data))
    return result


def supplemental_notices(sources: dict, name: str, version: str, checksum: str | None,
                         package: dict, vcs: dict) -> dict[str, tuple[bytes, dict]]:
    result = {}
    names = set()
    for entry, binding, data in sources.get((name, version), []):
        require(checksum is not None and binding["crate_sha256"] == checksum,
                f"Supplemental crate binding mismatch: {name}")
        require(binding["repository"] == package.get("repository") and binding["license"] == package.get("license"),
                f"Supplemental package declaration mismatch: {name}")
        require(binding["vcs"] == vcs and vcs.get("git", {}).get("sha1") == entry["upstream"].split("/")[-1],
                f"Supplemental VCS binding mismatch: {name}")
        repository = re.fullmatch(r"https://github.com/([^/]+)/([^/]+)(?:/.*)?", package["repository"])
        require(repository is not None, f"Unreviewed supplemental repository: {name}")
        expected_repo = f"{repository[1]}/{repository[2].removesuffix('.git')}".casefold()
        require(entry["upstream"].rsplit("/", 1)[0].casefold() == expected_repo,
                f"Supplemental repository mismatch: {name}")
        relative = "upstream/" + safe_relative(entry["name"])
        require(relative.casefold() not in names, f"Duplicate supplemental notice: {name}")
        names.add(relative.casefold())
        result[relative] = (data, {"origin": "upstream_at_crate_revision", "url": entry["url"],
                                  "commit": vcs["git"]["sha1"], "path_in_vcs": vcs.get("path_in_vcs", ""),
                                  "applicability_review": "pending"})
    return result


def collect(source: Path, metadata_path: Path, tree_path: Path, cargo_home: Path, output: Path) -> dict:
    for path in (source, metadata_path, tree_path, cargo_home, output):
        require(path.is_absolute(), "All input/output paths must be absolute")
        no_links(path)
    require(not output.exists() and output.parent.is_dir(), "Output must be a fresh directory under an existing parent")
    lock_bytes = bounded_read(source / "Cargo.lock", 1024 * 1024)
    require(digest(lock_bytes) == LOCK_SHA256, "Harper lockfile pin mismatch")
    lock = tomllib.loads(lock_bytes.decode("utf-8"))
    metadata_bytes, tree_bytes = bounded_read(metadata_path), bounded_read(tree_path)
    metadata = json.loads(metadata_bytes)
    require(metadata.get("version") == 1, "Unsupported Cargo metadata format")
    selected = tree_pairs(tree_bytes)
    metadata_map = {}
    for package in metadata["packages"]:
        key = (package["name"], package["version"])
        if key in selected:
            require(key not in metadata_map, "Ambiguous package identity in metadata")
            metadata_map[key] = package
    require(set(metadata_map) == selected, "Tree packages missing from metadata")
    lock_map = {}
    for package in lock["package"]:
        key = (package["name"], package["version"])
        if key in selected:
            require(key not in lock_map, "Ambiguous locked package identity")
            lock_map[key] = package
    require(set(lock_map) == selected, "Tree packages missing from locked source")
    root_license = bounded_read(source / "LICENSE", MAX_NOTICE)
    require(digest(root_license) == "516659b5ebca507444fa0fc6ed97a01863ce081c2a04771c6f0cd7befcef1008", "Root license pin mismatch")
    supplements = supplemental_sources()
    require(set(supplements).issubset(selected), "Supplemental packages absent from selected tree")
    output.mkdir()
    records, missing = [], []
    total_archives = total_notices = 0
    for name, version in sorted(selected):
        locked, meta = lock_map[(name, version)], metadata_map[(name, version)]
        require(locked.get("source") == meta.get("source"), f"Package source disagreement: {name}")
        if locked.get("source") is None:
            # Workspace names are fixed by the pinned lock; ignore arbitrary metadata paths.
            local_path = source / name / "Cargo.toml"
            package = tomllib.loads(bounded_read(local_path, MAX_NOTICE).decode("utf-8"))["package"]
            require(package["name"] == name and package["version"] == version, "Local package identity mismatch")
            notices = {"LICENSE": root_license}
            archive_hash = None
            vcs = {}
        else:
            require(locked["source"] == REGISTRY, "Unreviewed package registry")
            candidates = list((cargo_home / "registry" / "cache").glob(f"*/{name}-{version}.crate"))
            require(len(candidates) == 1, f"Expected one cached crate: {name} {version}")
            total_archives += candidates[0].stat().st_size
            require(total_archives <= MAX_ARCHIVES_TOTAL, "Aggregate crate archive limit")
            archive_hash = locked["checksum"]
            package, notices, vcs = crate_notices(candidates[0], name, version, archive_hash)
        require(package.get("license") == meta.get("license"), f"License declaration disagreement: {name}")
        explicit = package.get("license-file")
        archive_notice_missing = not notices or (explicit is not None and explicit not in notices)
        additions = supplemental_notices(supplements, name, version, archive_hash, package, vcs)
        require(not ({path.casefold() for path in notices} & {path.casefold() for path in additions}),
                f"Supplemental destination collision: {name}")
        # An explicitly required license-file must still be present at its archive path.
        absent = (not notices and not additions) or (explicit is not None and explicit not in notices)
        notices.update({path: value[0] for path, value in additions.items()})
        if absent:
            missing.append(f"{name} {version}")
        files = []
        for relative, data in sorted(notices.items()):
            total_notices += len(data)
            require(total_notices <= MAX_NOTICES_TOTAL, "Aggregate notice byte limit")
            destination = output / "licenses" / f"{name}-{version}" / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            with destination.open("xb") as stream:
                stream.write(data)
            origin = additions[relative][1] if relative in additions else {
                "origin": "crate_archive" if archive_hash else "harper_root_license"}
            files.append({"path": destination.relative_to(output).as_posix(), "bytes": len(data), "sha256": digest(data), **origin})
        records.append({"name": name, "version": version, "source": locked.get("source"),
                        "crate_sha256": archive_hash, "declared_license": package.get("license"),
                        "license_file": explicit, "notice_files": files,
                        "archive_notice_missing": archive_notice_missing,
                        "notice_status": "missing" if absent else "collected_unreviewed"})
    result = {"schema_version": 1, "source_commit": SOURCE_COMMIT, "lock_sha256": LOCK_SHA256,
              "tree_sha256": digest(tree_bytes), "metadata_sha256": digest(metadata_bytes),
              "supplemental_manifest_sha256": SUPPLEMENTAL_SHA256,
              "inventory_scope": "Conservative normal/build packages from the supplied rooted Cargo tree; not a measured binary closure.",
              "package_count": len(records), "notice_file_count": sum(len(x["notice_files"]) for x in records),
              "notice_bytes": total_notices, "archive_bytes_verified": total_archives,
              "missing_notice_packages": missing, "notice_closure": "pending", "distribution_ready": False,
              "limitations": ["Embedded data provenance is separate and unresolved.",
                              "Supplemental texts match the crate's declared repository and VCS revision; applicability still requires review.",
                              "Collected files require review; license declarations alone do not clear redistribution conditions.",
                              "Caller-supplied Cargo metadata/tree are evidence inputs, not proof of binary linkage."],
              "packages": records}
    (output / "inventory.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    return result


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    for argument in ("source", "metadata", "tree", "cargo-home", "output"):
        parser.add_argument("--" + argument, required=True, type=Path)
    args = parser.parse_args()
    try:
        result = collect(args.source, args.metadata, args.tree, args.cargo_home, args.output)
        print(json.dumps({key: value for key, value in result.items() if key != "packages"}, indent=2))
        return 0
    except (InventoryError, OSError, ValueError, KeyError, tarfile.TarError) as error:
        print(json.dumps({"collection_pass": False, "error": str(error)}))
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
