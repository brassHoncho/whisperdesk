# Native rebuild source notices

The deterministic mel export parameters follow openWakeWord's conversion
notebook by David Scripka, pinned revision
`17a0f72a28fdcece6beab8c4376f746d6580f92c`.
Copyright 2022 David Scripka. Apache License 2.0, see
`openWakeWord-CODE-LICENSE.txt`. WhisperDesk modifications are described in
`tools/export_melspectrogram.py` and `docs/WAKEWORD_REBUILD.md`.

TorchLibrosa: Copyright (c) 2018-2021 Qiuqiang Kong. MIT License, see
`TorchLibrosa-LICENSE.txt`. Deterministic STFT and mel filter generation is used
in the build-time exporter. No TorchLibrosa pretrained weights are used.

These notices cover the export recipe/code and do not grant rights to Google's
separate speech embedding weights or any wake-word classifier/training dataset.
Do not infer full product licensing clearance from these two files. A release
must also include notices for its .NET, Windows App SDK, SQLite, native speech
runtime, models, and any other bundled components.
