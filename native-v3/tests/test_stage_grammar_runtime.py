import hashlib
import importlib.util
import json
from dataclasses import replace
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "stage_grammar_runtime.py"


def load_stage_module():
    spec = importlib.util.spec_from_file_location("stage_grammar_runtime", SCRIPT)
    loaded = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = loaded
    spec.loader.exec_module(loaded)
    return loaded


class GrammarRuntimeStageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        root = Path(self.temp.name)
        self.exe = root / "source" / "harper-ls.exe"
        self.license = root / "source" / "harper-ls-LICENSE.txt"
        self.exe.parent.mkdir()
        self.exe.write_bytes(b"fake Harper executable")
        self.license_bytes = b"Apache License\nVersion 2.0\n" + b"Synthetic license fixture.\n" * 8
        self.license.write_bytes(self.license_bytes)
        self.output = root / "stage"
        self.receipt_path = root / "source" / "runtime-receipt.json"
        module = load_stage_module()
        self.module = module
        self.pins = module._Pins(
            version="test-version",
            executable_size=self.exe.stat().st_size,
            executable_sha256=hashlib.sha256(self.exe.read_bytes()).hexdigest().upper(),
            license_size=len(self.license_bytes),
            license_sha256=hashlib.sha256(self.license_bytes).hexdigest().upper(),
            receipt_path=self.receipt_path,
            receipt_size=0,
            receipt_sha256="",
            release_url="https://example.test/harper.zip",
        )
        receipt = {
            "schema_version": 1,
            "artifact": "harper-ls",
            "version": self.pins.version,
            "executable": {
                "name": "harper-ls.exe",
                "bytes": self.pins.executable_size,
                "sha256": self.pins.executable_sha256,
            },
            "license": {
                "name": "harper-ls-LICENSE.txt",
                "bytes": self.pins.license_size,
                "sha256": self.pins.license_sha256,
            },
            "upstream_release_url": self.pins.release_url,
            "source_artifact_archive": "official fixture release identity",
            "notice_closure": "pending",
            "distribution_ready": False,
        }
        self.receipt_bytes = (json.dumps(receipt, indent=2, sort_keys=True) + "\n").encode("utf-8")
        self.receipt_path.write_bytes(self.receipt_bytes)
        self.pins = replace(
            self.pins,
            receipt_size=len(self.receipt_bytes),
            receipt_sha256=hashlib.sha256(self.receipt_bytes).hexdigest().upper(),
        )

    def test_valid_stage_copies_files_and_writes_pending_receipt(self):
        result = self.module._stage(self.exe, self.license, self.output, "caller recovery label", self.pins)
        self.assertTrue(result["stage_pass"])
        self.assertEqual(self.exe.read_bytes(), (self.output / "harper-ls.exe").read_bytes())
        self.assertEqual(self.license.read_bytes(), (self.output / "harper-ls-LICENSE.txt").read_bytes())
        staged_receipt_bytes = (self.output / "harper-ls-receipt.json").read_bytes()
        self.assertEqual(self.receipt_bytes, staged_receipt_bytes)
        receipt = json.loads(staged_receipt_bytes)
        self.assertEqual("test-version", receipt["version"])
        self.assertEqual(self.pins.executable_size, receipt["executable"]["bytes"])
        self.assertEqual(self.pins.executable_sha256, receipt["executable"]["sha256"])
        self.assertEqual(self.pins.license_size, receipt["license"]["bytes"])
        self.assertEqual(self.pins.license_sha256, receipt["license"]["sha256"])
        self.assertEqual("official fixture release identity", receipt["source_artifact_archive"])
        self.assertEqual("caller recovery label", result["recovery_label"])
        self.assertEqual("pending", receipt["notice_closure"])

    def test_recovery_label_does_not_change_canonical_staged_receipt(self):
        first = self.module._stage(self.exe, self.license, self.output, "first caller label", self.pins)
        second_output = Path(self.temp.name) / "stage-second"
        second = self.module._stage(self.exe, self.license, second_output, "different caller label", self.pins)
        self.assertEqual("first caller label", first["recovery_label"])
        self.assertEqual("different caller label", second["recovery_label"])
        first_bytes = (self.output / "harper-ls-receipt.json").read_bytes()
        second_bytes = (second_output / "harper-ls-receipt.json").read_bytes()
        self.assertEqual(first_bytes, second_bytes)

    def test_public_pins_are_immutable_v260_receipt_identity(self):
        self.assertEqual("2.6.0", self.module.PINNED_VERSION)
        self.assertEqual(58918400, self.module.PINNED_EXECUTABLE_SIZE)
        self.assertEqual("2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038",
                         self.module.PINNED_EXECUTABLE_SHA256)
        self.assertEqual(11343, self.module.PINNED_LICENSE_SIZE)
        self.assertEqual("516659B5EBCA507444FA0FC6ED97A01863CE081C2A04771C6F0CD7BEFCEF1008",
                         self.module.PINNED_LICENSE_SHA256)
        self.assertEqual(1058, self.module.PINNED_RECEIPT_SIZE)
        self.assertEqual("AE42385E1AA597DB975FBE5473B3A77FE813C4417110558BF52AF188F69CF385",
                         self.module.PINNED_RECEIPT_SHA256)
        self.assertEqual(self.module.CANONICAL_RECEIPT_PATH,
                         self.module._Pins().receipt_path)
        canonical_receipt = self.module.CANONICAL_RECEIPT_PATH.read_bytes()
        self.assertEqual(1058, len(canonical_receipt))
        self.assertEqual(self.module.PINNED_RECEIPT_SHA256,
                         hashlib.sha256(canonical_receipt).hexdigest().upper())
        self.assertIn("/v2.6.0/", self.module.UPSTREAM_RELEASE_URL)

    def test_public_stage_rejects_fake_or_altered_executable(self):
        with self.assertRaises(self.module.StageError):
            self.module.stage_grammar_runtime(self.exe, self.license, self.output, "archive-recovery:test")
        self.assertFalse(self.output.exists())

    def test_altered_license_is_rejected_without_creating_output(self):
        changed = bytearray(self.license_bytes)
        changed[-1] ^= 1
        self.license.write_bytes(changed)
        with self.assertRaises(self.module.StageError):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertFalse(self.output.exists())

    def test_truncated_apache_header_is_rejected_by_exact_size_pin(self):
        self.license.write_bytes(b"Apache License\nVersion 2.0\n")
        with self.assertRaisesRegex(self.module.StageError, "license size mismatch"):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertFalse(self.output.exists())

    def test_oversized_license_is_rejected_before_hashing(self):
        self.license.write_bytes(self.license_bytes + b"x")
        original_hash_file = self.module._hash_file

        def reject_oversized_license_hash(path):
            if path == self.license:
                raise AssertionError("must not hash oversized license")
            return original_hash_file(path)

        with patch.object(self.module, "_hash_file", side_effect=reject_oversized_license_hash):
            with self.assertRaisesRegex(self.module.StageError, "license size mismatch"):
                self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertFalse(self.output.exists())

    def test_tampered_receipt_is_rejected_before_output_creation(self):
        changed = bytearray(self.receipt_bytes)
        changed[-2] ^= 1
        self.receipt_path.write_bytes(changed)
        with self.assertRaisesRegex(self.module.StageError, "receipt SHA-256 mismatch"):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertFalse(self.output.exists())

    def test_malformed_hash_pinned_receipt_is_rejected_before_output_creation(self):
        malformed = b"{not valid json"
        self.receipt_path.write_bytes(malformed)
        malformed_pins = replace(
            self.pins,
            receipt_size=len(malformed),
            receipt_sha256=hashlib.sha256(malformed).hexdigest().upper(),
        )
        with self.assertRaisesRegex(self.module.StageError, "not valid UTF-8 JSON"):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", malformed_pins)
        self.assertFalse(self.output.exists())

    def test_relative_output_is_rejected(self):
        with self.assertRaises(self.module.StageError):
            self.module._stage(self.exe, self.license, Path("relative-stage"), "archive-recovery:test", self.pins)
        self.assertFalse((Path.cwd() / "relative-stage").exists())

    def test_copy_failure_leaves_new_partial_stage_without_receipt(self):
        original = self.module._copy_verified

        def fail_after_executable(source, destination, expected):
            original(source, destination, expected)
            if destination.name == "harper-ls-LICENSE.txt":
                raise self.module.StageError("synthetic copy failure")

        self.module._copy_verified = fail_after_executable
        with self.assertRaises(self.module.StageError):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertTrue(self.output.is_dir())
        self.assertTrue((self.output / "harper-ls.exe").is_file())
        self.assertFalse((self.output / "harper-ls-receipt.json").exists())

    def test_existing_output_is_never_overwritten(self):
        self.output.mkdir()
        marker = self.output / "keep.txt"
        marker.write_text("keep", encoding="utf-8")
        with self.assertRaises(self.module.StageError):
            self.module._stage(self.exe, self.license, self.output, "archive-recovery:test", self.pins)
        self.assertEqual("keep", marker.read_text(encoding="utf-8"))

    def test_source_and_output_links_are_rejected(self):
        external = Path(self.temp.name) / "external"
        external.mkdir()
        source_link = Path(self.temp.name) / "source-link.exe"
        output_link = Path(self.temp.name) / "output-link"
        try:
            source_link.symlink_to(self.exe)
            output_link.symlink_to(external, target_is_directory=True)
        except OSError:
            self.skipTest("Host does not allow unprivileged links")
        with self.assertRaises(self.module.StageError):
            self.module._stage(source_link, self.license, self.output, "archive-recovery:test", self.pins)
        with self.assertRaises(self.module.StageError):
            self.module._stage(self.exe, self.license, output_link, "archive-recovery:test", self.pins)


if __name__ == "__main__":
    unittest.main()
