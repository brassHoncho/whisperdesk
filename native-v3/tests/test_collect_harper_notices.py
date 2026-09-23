import importlib.util
import io
import json
from pathlib import Path
import sys
import tarfile
import tempfile
import unittest
from unittest import mock


SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "collect_harper_notices.py"
SPEC = importlib.util.spec_from_file_location("collect_harper_notices", SCRIPT)
MODULE = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = MODULE
SPEC.loader.exec_module(MODULE)


class HarperNoticeFixtureTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def archive(self, entries):
        path = self.root / "crate.crate"
        with tarfile.open(path, "w:gz") as output:
            for name, value in entries:
                info = tarfile.TarInfo(name)
                if isinstance(value, tuple) and value[0] == "symlink":
                    info.type = tarfile.SYMTYPE
                    info.linkname = value[1]
                    output.addfile(info)
                    continue
                data = value.encode() if isinstance(value, str) else value
                info.size = len(data)
                output.addfile(info, io.BytesIO(data))
        return path

    def manifest(self, name="tiny", version="1.2.3", repository=None):
        repository_line = f'repository = "{repository}"\n' if repository else ""
        return (
            "[package]\n"
            f'name = "{name}"\n'
            f'version = "{version}"\n'
            'license = "MIT"\n'
            f"{repository_line}"
        ).encode()

    def valid_archive(self, name="tiny", version="1.2.3", notice=b"MIT notice fixture\n"):
        prefix = f"{name}-{version}/"
        return self.archive([
            (prefix + "Cargo.toml", self.manifest(name, version)),
            (prefix + "LICENSE", notice),
            (prefix + "src/lib.rs", b"pub fn fixture() {}\n"),
        ])

    def crate_notices(self, path, name="tiny", version="1.2.3", expected=None):
        if expected is None:
            expected = MODULE.digest(path.read_bytes())
        package, notices, _ = MODULE.crate_notices(path, name, version, expected)
        return package, notices

    def test_valid_manifest_and_mit_notice_are_returned(self):
        package, notices = self.crate_notices(self.valid_archive())

        self.assertEqual(package["name"], "tiny")
        self.assertEqual(package["version"], "1.2.3")
        self.assertEqual(notices, {"LICENSE": b"MIT notice fixture\n"})

    def test_case_distinct_non_notice_entries_are_accepted(self):
        prefix = "tiny-1.2.3/"
        archive = self.archive([
            (prefix + "Cargo.toml", self.manifest()),
            (prefix + "LICENSE", b"MIT\n"),
            (prefix + "README.md", b"upper\n"),
            (prefix + "readme.md", b"lower\n"),
        ])

        _, notices = self.crate_notices(archive)

        self.assertEqual(notices, {"LICENSE": b"MIT\n"})

    def test_casefold_colliding_notice_paths_are_rejected(self):
        prefix = "tiny-1.2.3/"
        archive = self.archive([
            (prefix + "Cargo.toml", self.manifest()),
            (prefix + "LICENSE", b"MIT\n"),
            (prefix + "license", b"different\n"),
        ])

        with self.assertRaisesRegex(MODULE.InventoryError, "Colliding notice paths"):
            self.crate_notices(archive)

    def test_tampered_archive_checksum_is_rejected(self):
        archive = self.valid_archive()

        with self.assertRaisesRegex(MODULE.InventoryError, "checksum mismatch"):
            self.crate_notices(archive, expected="0" * 64)

    def test_manifest_identity_must_match_requested_crate(self):
        prefix = "tiny-1.2.3/"
        archive = self.archive([
            (prefix + "Cargo.toml", self.manifest("other")),
            (prefix + "LICENSE", b"MIT\n"),
        ])

        with self.assertRaisesRegex(MODULE.InventoryError, "identity"):
            self.crate_notices(archive)

    def test_parent_traversal_entry_is_rejected(self):
        prefix = "tiny-1.2.3/"
        archive = self.archive([
            (prefix + "Cargo.toml", self.manifest()),
            (prefix + "../escape.txt", b"outside\n"),
        ])

        with self.assertRaises(MODULE.InventoryError):
            self.crate_notices(archive)

    def test_symlink_notice_is_rejected(self):
        prefix = "tiny-1.2.3/"
        archive = self.archive([
            (prefix + "Cargo.toml", self.manifest()),
            (prefix + "LICENSE", ("symlink", "Cargo.toml")),
        ])

        with self.assertRaises(MODULE.InventoryError):
            self.crate_notices(archive)

    def test_notice_size_limit_is_applied_after_manifest(self):
        manifest = self.manifest()
        limit = len(manifest) + 1
        archive = self.archive([
            ("tiny-1.2.3/Cargo.toml", manifest),
            ("tiny-1.2.3/LICENSE", b"x" * (limit + 1)),
        ])

        with mock.patch.object(MODULE, "MAX_NOTICE", limit):
            with self.assertRaisesRegex(MODULE.InventoryError, "Oversized notice"):
                self.crate_notices(archive)

    def test_crate_notices_returns_verified_vcs_metadata(self):
        vcs = {"git": {"sha1": "a" * 40}, "path_in_vcs": "fixture"}
        archive = self.archive([
            ("tiny-1.2.3/Cargo.toml", self.manifest()),
            ("tiny-1.2.3/LICENSE", b"MIT\n"),
            ("tiny-1.2.3/.cargo_vcs_info.json", json.dumps(vcs).encode()),
        ])

        _, _, returned_vcs = MODULE.crate_notices(
            archive, "tiny", "1.2.3", MODULE.digest(archive.read_bytes()))

        self.assertEqual(returned_vcs, vcs)


class HarperSupplementalTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)

    def tearDown(self):
        self.temp.cleanup()

    def supplemental_manifest(self, files):
        return json.dumps({
            "schema_version": 1,
            "applicability_review": "pending",
            "files": files,
        }, indent=2).encode()

    def write_sources(self, files):
        root = self.root / "supplemental"
        root.mkdir()
        for entry in files:
            (root / entry["file"]).write_bytes(entry["data"])
        manifest = []
        for entry in files:
            row = {key: value for key, value in entry.items() if key != "data"}
            manifest.append(row)
        manifest_bytes = self.supplemental_manifest(manifest)
        (root / "sources.json").write_bytes(manifest_bytes)
        return root, MODULE.digest(manifest_bytes)

    def source_entry(self, *, name="LICENSE", file="fixture_LICENSE", commit="a" * 40,
                     data=b"MIT fixture\n", package_name="fixture", package_version="1.0.0",
                     repository="https://github.com/example/fixture", license_name="MIT"):
        upstream = f"example/fixture/{commit}"
        return {
            "url": f"https://raw.githubusercontent.com/{upstream}/{name}",
            "upstream": upstream,
            "name": name,
            "file": file,
            "bytes": len(data),
            "sha256": MODULE.digest(data).upper(),
            "packages": [{
                "name": package_name,
                "version": package_version,
                "license": license_name,
                "repository": repository,
                "vcs": {"git": {"sha1": commit}},
                "crate_sha256": "b" * 64,
            }],
            "data": data,
        }

    def load_sources(self, files):
        root, manifest_hash = self.write_sources(files)
        with mock.patch.object(MODULE, "SUPPLEMENTAL_ROOT", root), \
             mock.patch.object(MODULE, "SUPPLEMENTAL_SHA256", manifest_hash):
            return MODULE.supplemental_sources()

    def test_valid_supplemental_bytes_and_provenance_are_mapped(self):
        entry = self.source_entry()
        sources = self.load_sources([entry])
        package = {
            "repository": "https://github.com/example/fixture",
            "license": "MIT",
        }
        vcs = {"git": {"sha1": "a" * 40}}

        notices = MODULE.supplemental_notices(
            sources, "fixture", "1.0.0", "b" * 64, package, vcs)

        self.assertEqual(notices["upstream/LICENSE"][0], b"MIT fixture\n")
        self.assertEqual(notices["upstream/LICENSE"][1], {
            "origin": "upstream_at_crate_revision",
            "url": entry["url"],
            "commit": "a" * 40,
            "path_in_vcs": "",
            "applicability_review": "pending",
        })

    def test_tampered_supplemental_manifest_is_rejected_by_pin(self):
        entry = self.source_entry()
        root, manifest_hash = self.write_sources([entry])
        (root / "sources.json").write_bytes(b"tampered")

        with mock.patch.object(MODULE, "SUPPLEMENTAL_ROOT", root), \
             mock.patch.object(MODULE, "SUPPLEMENTAL_SHA256", manifest_hash):
            with self.assertRaisesRegex(MODULE.InventoryError, "manifest pin"):
                MODULE.supplemental_sources()

    def test_tampered_supplemental_notice_bytes_are_rejected(self):
        entry = self.source_entry()
        root, manifest_hash = self.write_sources([entry])
        (root / entry["file"]).write_bytes(b"tampered\n")

        with mock.patch.object(MODULE, "SUPPLEMENTAL_ROOT", root), \
             mock.patch.object(MODULE, "SUPPLEMENTAL_SHA256", manifest_hash):
            with self.assertRaisesRegex(MODULE.InventoryError, "notice bytes"):
                MODULE.supplemental_sources()

    def valid_supplemental(self):
        entry = self.source_entry()
        return self.load_sources([entry]), entry

    def test_wrong_checksum_vcs_and_repository_are_rejected(self):
        sources, entry = self.valid_supplemental()
        package = {"repository": "https://github.com/example/fixture", "license": "MIT"}
        vcs = {"git": {"sha1": "a" * 40}}

        with self.assertRaisesRegex(MODULE.InventoryError, "crate binding"):
            MODULE.supplemental_notices(sources, "fixture", "1.0.0", "c" * 64, package, vcs)
        with self.assertRaisesRegex(MODULE.InventoryError, "VCS binding"):
            MODULE.supplemental_notices(sources, "fixture", "1.0.0", "b" * 64, package,
                                        {"git": {"sha1": "c" * 40}})
        with self.assertRaisesRegex(MODULE.InventoryError, "package declaration"):
            MODULE.supplemental_notices(
                sources, "fixture", "1.0.0", "b" * 64,
                {"repository": "https://github.com/other/repo", "license": "MIT"}, vcs)

    def test_casefold_duplicate_supplemental_notice_destinations_are_rejected(self):
        first = self.source_entry(name="LICENSE", file="first", data=b"one\n")
        second = self.source_entry(name="license", file="second", data=b"two\n")
        sources = self.load_sources([first, second])

        with self.assertRaisesRegex(MODULE.InventoryError, "Duplicate supplemental notice"):
            MODULE.supplemental_notices(
                sources, "fixture", "1.0.0", "b" * 64,
                {"repository": "https://github.com/example/fixture", "license": "MIT"},
                {"git": {"sha1": "a" * 40}})


class HarperTreeAndPathTests(unittest.TestCase):
    def test_tree_pairs_accepts_multiple_versions(self):
        rows = b"harper-ls v2.6.0\nserde v1.0.1\nserde v1.0.2\n"

        self.assertEqual(
            MODULE.tree_pairs(rows),
            {("harper-ls", "2.6.0"), ("serde", "1.0.1"), ("serde", "1.0.2")},
        )

    def test_tree_pairs_rejects_unrecognized_rows(self):
        with self.assertRaises(MODULE.InventoryError):
            MODULE.tree_pairs(b"harper-ls v2.6.0\nnot cargo tree output\n")

    def test_tree_pairs_requires_harper_root(self):
        with self.assertRaisesRegex(MODULE.InventoryError, "root"):
            MODULE.tree_pairs(b"serde v1.0.1\n")

    def test_safe_relative_rejects_parent_device_and_windows_paths(self):
        for value in (
            "../secret",
            "nested/../../secret",
            "C:alternate",
            "C:\\absolute",
            "/absolute",
            "CON",
            "nested/NUL.txt",
            "COM1.txt",
            "nested/PRN.",
        ):
            with self.subTest(value=value):
                with self.assertRaises(MODULE.InventoryError):
                    MODULE.safe_relative(value)


if __name__ == "__main__":
    unittest.main()
