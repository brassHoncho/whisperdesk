import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest


REPO = Path(__file__).resolve().parents[2]
SCRIPT = REPO / "native-v3" / "tools" / "stage_model_notices.py"
PINNED_BUNDLE = REPO / "native-v3" / "third-party" / "models" / "nemotron-en-0.6b-q8"


def load_stage_module():
    spec = importlib.util.spec_from_file_location("stage_model_notices", SCRIPT)
    loaded = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = loaded
    spec.loader.exec_module(loaded)
    return loaded


class ModelNoticeStageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.source = self.root / "source"
        shutil.copytree(PINNED_BUNDLE, self.source)
        self.output = self.root / "output"
        self.module = load_stage_module()

    def stage(self, source=None, output=None, model_bytes=None, model_sha256=None):
        return self.module.stage(
            source or self.source,
            output or self.output,
            self.module.MODEL_BYTES if model_bytes is None else model_bytes,
            self.module.MODEL_SHA256 if model_sha256 is None else model_sha256,
        )

    def test_actual_verified_bundle_stages_exact_files(self):
        result = self.module.stage(
            PINNED_BUNDLE, self.output, self.module.MODEL_BYTES, self.module.MODEL_SHA256.upper()
        )

        expected = self.module.FILES | {"manifest.json"}
        self.assertEqual(expected, {path.name for path in self.output.iterdir()})
        for name in expected:
            self.assertEqual((PINNED_BUNDLE / name).read_bytes(), (self.output / name).read_bytes())
        manifest_bytes = (PINNED_BUNDLE / "manifest.json").read_bytes()
        self.assertEqual(self.module.MODEL_ID, result["modelId"])
        self.assertEqual(len(self.module.FILES), result["files"])
        self.assertEqual(hashlib.sha256(manifest_bytes).hexdigest(), result["manifestSha256"])
        self.assertEqual(str(self.output.resolve()), result["output"])
        self.assertIs(False, result["networkUsed"])

    def test_corrupt_input_is_rejected_before_output_creation(self):
        card = self.source / "MODEL-CARD.md"
        data = bytearray(card.read_bytes())
        data[len(data) // 2] ^= 1
        card.write_bytes(data)

        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.output.exists())

    def test_manifest_bytes_are_pinned_independently_of_asset_records(self):
        path = self.source / "manifest.json"
        path.write_bytes(path.read_bytes() + b"\n")
        with self.assertRaisesRegex(ValueError, "reviewed SHA-256 pin"):
            self.stage()
        self.assertFalse(self.output.exists())

    def test_verification_is_read_only_and_returns_exact_five_files(self):
        before = {p.name: p.read_bytes() for p in self.source.iterdir() if p.is_file()}
        verified = self.module.verified_bundle(self.source)
        self.assertEqual(self.module.FILES | {"manifest.json"}, set(verified))
        self.assertEqual({name: before[name] for name in verified}, verified)
        self.assertEqual(before, {p.name: p.read_bytes() for p in self.source.iterdir() if p.is_file()})
        self.assertFalse(self.output.exists())

    def test_missing_license_is_rejected_before_output_creation(self):
        (self.source / "NVIDIA-Open-Model-License.pdf").unlink()

        with self.assertRaises((ValueError, FileNotFoundError)):
            self.stage()
        self.assertFalse(self.output.exists())

    def test_model_identity_mismatch_is_rejected_before_reading_or_staging(self):
        with self.assertRaises(ValueError):
            self.stage(model_bytes=self.module.MODEL_BYTES + 1)
        self.assertFalse(self.output.exists())

        with self.assertRaises(ValueError):
            self.stage(model_sha256="0" * 64)
        self.assertFalse(self.output.exists())

    def test_changed_notice_is_rejected_even_when_manifest_hash_is_updated(self):
        notice = self.source / "Notice.txt"
        changed = b"Licensed under a changed synthetic notice\n"
        notice.write_bytes(changed)
        manifest = self.read_manifest()
        manifest["files"]["Notice.txt"]["bytes"] = len(changed)
        manifest["files"]["Notice.txt"]["sha256"] = hashlib.sha256(changed).hexdigest()
        self.write_manifest(manifest)

        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.output.exists())

    def test_existing_output_is_refused_and_preserved(self):
        self.output.mkdir()
        marker = self.output / "keep.txt"
        marker.write_text("keep", encoding="utf-8")

        with self.assertRaises(ValueError):
            self.stage()
        self.assertEqual("keep", marker.read_text(encoding="utf-8"))
        self.assertEqual({"keep.txt"}, {path.name for path in self.output.iterdir()})

    def test_manifest_missing_required_name_is_rejected(self):
        manifest = self.read_manifest()
        del manifest["files"]["NVIDIA-Trustworthy-AI-Terms.pdf"]
        self.write_manifest(manifest)

        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.output.exists())

    def test_manifest_extra_name_is_rejected(self):
        manifest = self.read_manifest()
        manifest["files"]["unexpected.txt"] = {"bytes": 1, "sha256": hashlib.sha256(b"x").hexdigest()}
        self.write_manifest(manifest)

        with self.assertRaises(ValueError):
            self.stage()
        self.assertFalse(self.output.exists())

    def read_manifest(self):
        return json.loads((self.source / "manifest.json").read_text(encoding="utf-8"))

    def write_manifest(self, manifest):
        (self.source / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")


if __name__ == "__main__":
    unittest.main()
