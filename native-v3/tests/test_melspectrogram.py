"""Optional export-environment tests; no trained weights or microphone needed."""
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

try:
    import numpy as np
    import onnxruntime as ort
    import torch
    import torchlibrosa
    import onnx
except ImportError as error:
    raise unittest.SkipTest("Optional wake-word export environment not installed") from error

SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "export_melspectrogram.py"
spec = importlib.util.spec_from_file_location("export_melspectrogram", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class MelExportTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.path = Path(cls.temp.name) / "mel.onnx"
        cls.export = subprocess.run([sys.executable, str(SCRIPT), "--output", str(cls.path)],
                                    capture_output=True, text=True, timeout=120)
        if cls.export.returncode != 0:
            raise AssertionError(cls.export.stdout + cls.export.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.temp.cleanup()

    def test_export_manifest_and_all_cases(self):
        import json
        report = json.loads(self.path.with_suffix(".manifest.json").read_text())
        self.assertEqual(len(report["cases"]), 21)
        self.assertTrue(report["synthetic_parity_pass"])
        self.assertFalse(report["reference_comparison_run"])
        self.assertFalse(report["trained_weights_loaded"])
        self.assertEqual(report["wakeword_acceptance"], "not_evaluated")
        self.assertEqual(report["artifact_sha256"], module.digest(self.path))

    def test_output_not_overwritten(self):
        before = module.digest(self.path)
        result = subprocess.run([sys.executable, str(SCRIPT), "--output", str(self.path)],
                                capture_output=True, text=True, timeout=30)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("already exists", result.stderr)
        self.assertEqual(before, module.digest(self.path))

    def test_fixtures_deterministic(self):
        first, second = list(module.fixtures()), list(module.fixtures())
        for (name, left), (other, right) in zip(first, second):
            self.assertEqual(name, other)
            np.testing.assert_array_equal(left, right)

    def test_peak_clipping_is_dynamic(self):
        session = ort.InferenceSession(str(self.path), providers=["CPUExecutionProvider"])
        silence = np.zeros((1, 1760), dtype=np.float32)
        loud = silence.copy()
        loud[0, 800] = 32767
        quiet_output = session.run(None, {"input": silence})[0]
        loud_output = session.run(None, {"input": loud})[0]
        self.assertGreater(float(loud_output.min()), float(quiet_output.min()))
        self.assertLessEqual(float(loud_output.max()-loud_output.min()), 80.0001)

    def test_reference_comparison_code_path_self_identity(self):
        cases = module.compare(self.path, self.path)
        self.assertTrue(all(case["reference_pass"] for case in cases))
        self.assertTrue(all(case["reference_max_abs_error"] == 0 for case in cases))

    def test_independent_reference_golden_values(self):
        import json
        golden = json.loads(Path(__file__).with_name("mel_reference_golden.json").read_text())
        session = ort.InferenceSession(str(self.path), providers=["CPUExecutionProvider"])
        for name, audio in module.fixtures():
            output = session.run(None, {"input": audio})[0]
            values = [float(output[0, 0, 0, 0]), float(output[0, 0, output.shape[2]//2, 15]),
                      float(output[-1, 0, -1, 31])]
            np.testing.assert_allclose(values, golden["values"][name], atol=0.001, rtol=0.00001,
                                       err_msg=name)

    def test_failed_validation_leaves_no_artifact(self):
        from unittest.mock import patch
        path = Path(self.temp.name) / "failed.onnx"
        with patch.object(sys, "argv", [str(SCRIPT), "--output", str(path)]), \
             patch.object(module, "make_report", side_effect=ValueError("synthetic failure")):
            self.assertEqual(module.main(), 1)
        self.assertFalse(path.exists())
        self.assertFalse(path.with_suffix(".manifest.json").exists())
        self.assertEqual(list(Path(self.temp.name).glob(".mel-export-*")), [])


if __name__ == "__main__":
    unittest.main()
