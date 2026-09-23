# Shared wake-word frontend rebuild

This work does not enable always-listening or replace any legacy model.

## What is rebuilt

`tools/export_melspectrogram.py` builds the deterministic mel frontend from
window/DFT/filter-bank formulas through TorchLibrosa. It does not load trained
weights. The recipe follows the [openWakeWord conversion notebook](https://github.com/dscripka/openWakeWord/blob/main/notebooks/converting_google_speech_embedding_model.ipynb)
and [TorchLibrosa](https://github.com/qiuqiangkong/torchlibrosa).
Pinned notebook revision: `17a0f72a28fdcece6beab8c4376f746d6580f92c`.
openWakeWord code uses Apache-2.0; TorchLibrosa uses MIT. Keep upstream license
copies (included under `native-v3/third-party`) and attribution with redistributed derivatives. These code licenses do
not establish the license of Google's separately trained embedding weights.

The modified exporter uses an isolated subclass, not a global patch; preserves
the live tensor peak in decibel clipping; fixes dynamic output frame/batch axes;
records package versions, hashes and numerical results; refuses overwrites.

## Reproduce

Use an isolated Python 3.11 environment and install
`native-v3/tools/wakeword-export-requirements.txt`. Run from the worktree:

```powershell
python native-v3/tools/export_melspectrogram.py --output native-v3/artifacts/wakeword/rebuilt.onnx --reference C:\absolute\path\to\existing\melspectrogram.onnx
```

The reference is read locally for comparison only, never copied into the
export. Omit it to check ONNX against eager PyTorch only; the manifest explicitly
states that reference compatibility was not tested. Existing output/manifest
paths are rejected. No microphone is opened, and no audio is uploaded.

Input is float32 with signed PCM16 amplitude units (not divided by 32768), 16 kHz,
`[batch,samples]`, at least 512 samples. Output is `[batch,1,frames,32]`.
Apply `/10 + 2` outside this graph before the embedding model. Framing is
FFT512, window400, hop160, no centering, 32 mel bins at 60–3800 Hz.

## Validation and limits

Twenty-one deterministic synthetic cases cover silence, impulses, two-tone
signals, noise, several clip lengths, and mixed batches. Shape and finite-value
checks are mandatory. ONNX-to-reference tolerance is 0.001 dB absolute plus
0.00001 relative. Eager PyTorch tolerance is 0.002 dB absolute plus 0.00001
relative: float32 convolution backend rounding in low-energy tone bins produced
a measured 0.001465 dB difference in the initial run. This is recorded rather
than hidden; the reference ONNX outputs in that run matched exactly on all
21 fixtures. These are numerical engineering checks, not detection acceptance.

The initial environment used a local virtual environment inheriting installed
Torch; unrelated inherited OpenCV/rembg packages reported NumPy conflicts.
They are not imported by the exporter. A clean standalone environment remains
a release reproducibility gate; the manifest records the actual imported versions.

## Embedding and custom classifier gates

The original Google TFHub page redirects to [Kaggle](https://www.kaggle.com/models/google/speech-embedding/tensorFlow1/speech-embedding/1).
The original archive and explicit weight-license evidence have not yet been
obtained. Re-export does not resolve that missing evidence. The embedding model
is not included in this native release input and cannot be labeled cleared.

The local `hey_gliph.onnx` classifier remains untouched. No training recipe or
representative positive/negative audio was found in the bounded repository
inventory. Required before shipping the optional wake-word module:

- Original embedding source/weights with recorded applicable terms and hashes.
- Reproducible embedding export, comparing features and classifier scores.
- Custom training-data provenance and held-out detection/false-activation results.
- Streaming cadence/reset and resource tests; verified package asset allowlist.

Do not replace the embedding backbone with an unrelated one while retaining the
existing classifier: the shared 96-dimensional feature meanings are part of its
training contract. Retrain if a different backbone becomes necessary.
