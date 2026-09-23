import importlib.util
import json
import os
from pathlib import Path
import shutil
import unittest
import uuid

REPO = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("stage_vad", REPO / "native-v3/tools/stage_vad_runtime.py")
stage_vad = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stage_vad)


class StageTests(unittest.TestCase):
    def setUp(self):
        self.root = REPO / ".tools" / ("task-16c-stage-test-" + uuid.uuid4().hex)
        self.root.mkdir()
        self.output = self.root / "stage"

    def test_exact_publish_stages_private_closure_and_complete_manifest(self):
        manifest = stage_vad.stage(REPO / ".tools/task-16c-publish", self.output, self.root)
        root = self.output / "Runtime/Vad"
        names = {item["path"] for item in manifest["files"]}
        self.assertIn("Runtime/Vad/host/WhisperDesk.VadHost.exe", names)
        self.assertIn("Runtime/Vad/native/msvcp140_1.dll", names)
        self.assertIn("Runtime/Vad/model/silero-v6.2.1.onnx", names)
        self.assertEqual(6, len(list((root / "native").iterdir())))
        self.assertFalse(any(name.endswith((".lib", ".pdb")) for name in names))
        self.assertFalse((root / "host/onnxruntime.dll").exists())
        self.assertEqual(names, {p.relative_to(self.output).as_posix() for p in self.output.rglob("*") if p.is_file()} - {"manifest.json"})
        self.assertEqual(manifest, json.loads((self.output / "manifest.json").read_text()))

    def test_nonempty_output_is_untouched(self):
        self.output.mkdir()
        marker = self.output / "keep.txt"
        marker.write_text("keep")
        with self.assertRaises(ValueError): stage_vad.stage(REPO / ".tools/task-16c-publish", self.output, self.root)
        self.assertEqual("keep", marker.read_text())

    def test_outside_task_root_is_rejected(self):
        with self.assertRaises(ValueError): stage_vad.stage(REPO / ".tools/task-16c-publish", self.root.parent / "forbidden", self.root)

    def test_unexpected_payload_is_rejected_before_output_creation(self):
        publish = self.root / "publish"
        shutil.copytree(REPO / ".tools/task-16c-publish", publish)
        (publish / "foreign-provider.dll").write_bytes(b"synthetic")
        with self.assertRaises(ValueError): stage_vad.stage(publish, self.output, self.root)
        self.assertFalse(self.output.exists())

    def test_corrupt_runtime_source_is_rejected_before_output_creation(self):
        publish = self.root / "publish"
        shutil.copytree(REPO / ".tools/task-16c-publish", publish)
        (publish / "coreclr.dll").write_bytes(b"synthetic")
        with self.assertRaises(ValueError): stage_vad.stage(publish, self.output, self.root)
        self.assertFalse(self.output.exists())

    def test_missing_required_startup_file_is_rejected(self):
        publish = self.root / "publish"
        shutil.copytree(REPO / ".tools/task-16c-publish", publish)
        (publish / "hostpolicy.dll").unlink()
        with self.assertRaises(ValueError): stage_vad.stage(publish, self.output, self.root)
        self.assertFalse(self.output.exists())

    def test_reparse_publish_root_is_rejected(self):
        publish = self.root / "publish-link"
        os.symlink(REPO / ".tools/task-16c-publish", publish, target_is_directory=True)
        with self.assertRaises(ValueError): stage_vad.stage(publish, self.output, self.root)
        self.assertFalse(self.output.exists())

    def test_reparse_output_root_is_rejected(self):
        target = self.root / "untouched"
        target.mkdir()
        os.symlink(target, self.output, target_is_directory=True)
        with self.assertRaises(ValueError): stage_vad.stage(REPO / ".tools/task-16c-publish", self.output, self.root)
        self.assertEqual([], list(target.iterdir()))


if __name__ == "__main__": unittest.main()
