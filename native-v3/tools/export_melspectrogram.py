"""Rebuild the deterministic wake-word frontend; no pretrained weights loaded.

Parameters follow openWakeWord's Apache-2.0 conversion notebook. Modified
implementation: isolated subclass (no global monkeypatch), dynamic ONNX axes,
fixed synthetic parity suite, explicit manifest and refusal to overwrite.
See docs/WAKEWORD_REBUILD.md for sources and limits of this verification.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib.metadata
import json
import math
import os
from pathlib import Path
import platform
import tempfile

import numpy as np
import onnx
import onnxruntime as ort
import torch
from torchlibrosa.stft import LogmelFilterBank, Spectrogram


class ExportableLogmel(LogmelFilterBank):
    def power_to_db(self, power):
        # Keep the peak in the graph: upstream .item() freezes dummy-input peak.
        result = 10.0 * torch.log(torch.clamp(power, min=self.amin)) / math.log(10.0)
        result = result - 10.0 * math.log10(max(self.amin, self.ref))
        if self.top_db is not None:
            result = torch.maximum(result, result.max() - self.top_db)
        return result


def make_frontend():
    return torch.nn.Sequential(
        Spectrogram(n_fft=512, hop_length=160, win_length=400, center=False),
        ExportableLogmel(sr=16000, n_fft=512, n_mels=32, fmin=60,
                         fmax=3800, is_log=True, ref=1.0, amin=1e-10, top_db=80.0),
    ).eval()


def fixtures():
    rng = np.random.default_rng(20260908)
    for length in (512, 1280, 1760, 12400, 32000):
        t = np.arange(length, dtype=np.float32) / 16000
        yield f"silence-{length}", np.zeros((1, length), dtype=np.float32)
        impulse = np.zeros((1, length), dtype=np.float32)
        impulse[0, length // 2] = 32767
        yield f"impulse-{length}", impulse
        yield f"tones-{length}", (12000 * np.sin(2*np.pi*440*t) +
                                    4000*np.sin(2*np.pi*1300*t))[None].astype(np.float32)
        yield f"noise-{length}", rng.integers(-32768, 32768, (1, length)).astype(np.float32)
    # Batch peak floor behavior is intentionally the original global peak.
    yield "mixed-batch", np.vstack((np.zeros((1, 32000)),
                                  rng.integers(-32768, 32768, (1, 32000)))).astype(np.float32)


def digest(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def compare(model_path, reference_path=None):
    options = ort.SessionOptions()
    options.intra_op_num_threads = 1
    options.inter_op_num_threads = 1
    rebuilt = ort.InferenceSession(str(model_path), options, providers=["CPUExecutionProvider"])
    reference = (ort.InferenceSession(str(reference_path), options,
                 providers=["CPUExecutionProvider"]) if reference_path else None)
    eager = make_frontend()
    cases = []
    for name, audio in fixtures():
        actual = rebuilt.run(None, {rebuilt.get_inputs()[0].name: audio})[0]
        with torch.no_grad():
            expected = eager(torch.from_numpy(audio)).numpy()
        shape = (audio.shape[0], 1, 1+(audio.shape[1]-512)//160, 32)
        if actual.shape != shape or not np.isfinite(actual).all():
            raise ValueError(f"Invalid output shape or nonfinite values: {name}")
        eager_error = float(np.max(np.abs(actual - expected)))
        # Cross-backend float32 convolution differs at low-energy tone bins.
        # 0.002 dB is 0.0002 after the embedding frontend's /10 scaling.
        # Reference ONNX parity stays stricter and is reported independently.
        eager_pass = bool(np.allclose(actual, expected, atol=2e-3, rtol=1e-5))
        item = {"id": name, "shape": list(actual.shape),
                "eager_max_abs_error": eager_error, "eager_pass": eager_pass}
        if reference:
            baseline = reference.run(None, {reference.get_inputs()[0].name: audio})[0]
            same_shape = baseline.shape == actual.shape
            item.update(reference_max_abs_error=float(np.max(np.abs(actual-baseline))) if same_shape else None,
                        reference_pass=bool(same_shape and np.allclose(actual, baseline, atol=1e-3, rtol=1e-5)))
        cases.append(item)
    return cases


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--reference", type=Path, help="Existing mel ONNX for local parity only; never copied")
    args = parser.parse_args()
    manifest_path = args.output.with_suffix(".manifest.json")
    if args.output.exists() or manifest_path.exists():
        parser.error("Output or manifest already exists; choose a new output path.")
    if args.reference and not args.reference.is_file():
        parser.error("Reference file does not exist.")
    args.output.parent.mkdir(parents=True, exist_ok=True)
    try:
        with tempfile.TemporaryDirectory(prefix=".mel-export-", dir=args.output.parent) as temporary:
            temporary_model = Path(temporary) / "model.onnx"
            frontend = make_frontend()
            torch.onnx.export(frontend, torch.zeros(1, 32000), str(temporary_model),
                              opset_version=12, dynamo=False,
                              input_names=["input"], output_names=["output"],
                              dynamic_axes={"input": {0: "batch", 1: "samples"},
                                            "output": {0: "batch", 2: "frames"}})
            onnx.checker.check_model(onnx.load(str(temporary_model)))
            report = make_report(temporary_model, args.reference)
            if not report["synthetic_parity_pass"]:
                print("Synthetic parity FAIL; no artifact published.")
                return 1
            temporary_manifest = Path(temporary) / "manifest.json"
            with temporary_manifest.open("x", encoding="utf-8") as stream:
                json.dump(report, stream, indent=2, allow_nan=False)
                stream.write("\n")
            # Same-volume hard links publish exclusively, with no overwrite race.
            os.link(temporary_model, args.output)
            try:
                os.link(temporary_manifest, manifest_path)
            except OSError:
                if args.output.exists() and args.output.samefile(temporary_model):
                    args.output.unlink()
                raise
    except (OSError, ValueError, RuntimeError) as error:
        print(f"Export failed ({type(error).__name__}); no completed artifact pair published.")
        return 1
    print(f"Exported frontend; {len(report['cases'])} synthetic cases; parity PASS.")
    return 0


def make_report(model_path, reference_path):
    cases = compare(model_path, reference_path)
    passed = all(case["eager_pass"] and case.get("reference_pass", True) for case in cases)
    return {
        "schema_version": 1, "artifact_sha256": digest(model_path),
        "reference_sha256": digest(reference_path) if reference_path else None,
        "opset": 12, "trained_weights_loaded": False,
        "input_contract": "float32 signed PCM16 amplitude units, not normalized, 16000 Hz; [batch,samples], samples >= 512",
        "output_contract": "[batch,1,frames,32]; apply /10 + 2 outside graph before embedding",
        "versions": {name: importlib.metadata.version(name) for name in
                     ("torch", "torchlibrosa", "librosa", "numpy", "onnx", "onnxruntime")},
        "python_version": platform.python_version(), "platform": platform.platform(),
        "execution_provider": "CPUExecutionProvider", "inference_threads": 1,
        "exporter_sha256": digest(__file__),
        "requirements_sha256": digest(Path(__file__).with_name("wakeword-export-requirements.txt")),
        "dependency_hash_lock": "not_available; versions are pinned, clean-environment reproduction remains required",
        "synthetic_parity_pass": passed, "reference_comparison_run": bool(reference_path),
        "tolerances": {"eager_atol_db": 0.002, "reference_atol_db": 0.001, "rtol": 0.00001},
        "wakeword_acceptance": "not_evaluated", "cases": cases,
    }


if __name__ == "__main__":
    raise SystemExit(main())
