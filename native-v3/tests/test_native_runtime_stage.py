import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "stage_native_runtime.py"


RUNTIME_DESTINATIONS = (
    "Runtime/speech-cpu/speech-host.exe",
    "Runtime/speech-cpu/runtime/nemo_speech_asr_c.dll",
    "Runtime/speech-cpu/runtime/nemo_speech_asr.dll",
    "Runtime/speech-cpu/runtime/ggml.dll",
    "Runtime/speech-cpu/runtime/ggml-base.dll",
    "Runtime/speech-cpu/runtime/ggml-cpu.dll",
    "Runtime/speech-cpu/runtime/msvcp140.dll",
    "Runtime/speech-cpu/runtime/vcruntime140.dll",
    "Runtime/speech-cpu/runtime/vcruntime140_1.dll",
    "Runtime/speech-cpu/runtime/vcomp140.dll",
)
NOTICE_DESTINATIONS = (
    "Runtime/speech-cpu/notices/nlohmann-json-LICENSE.MIT",
    "Runtime/speech-cpu/notices/nlohmann-json.md",
    "Runtime/speech-cpu/notices/nemo-speech/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/NOTICE",
    "Runtime/speech-cpu/notices/nemo-speech/THIRD_PARTY_NOTICES.md",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/cpp-httplib/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/ggml/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/llama.cpp/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/miniaudio/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/abseil/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/protobuf/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/sentencepiece/LICENSE",
    "Runtime/speech-cpu/notices/nemo-speech/third_party/vcpkg/utf8-range/LICENSE",
    "Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md",
)


def load_stage_module():
    if not SCRIPT.is_file():
        return None
    spec = importlib.util.spec_from_file_location("stage_native_runtime", SCRIPT)
    loaded = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(loaded)
    return loaded


def source_for(destination):
    name = Path(destination).name
    if destination == "Runtime/speech-cpu/speech-host.exe":
        return "native-v3/artifacts/speech/bridge-fixture/speech-host.exe"
    if destination.startswith("Runtime/speech-cpu/runtime/"):
        return "native-v3/artifacts/speech/build-143ffe977a2a4bf0abef53add286d8f1/runtime/" + name
    if destination == "Runtime/speech-cpu/notices/nlohmann-json-LICENSE.MIT":
        return "native-v3/artifacts/speech/bridge-fixture/nlohmann-json-LICENSE.MIT"
    if destination == "Runtime/speech-cpu/notices/nlohmann-json.md":
        return "native-v3/artifacts/speech/bridge-fixture/nlohmann-json.md"
    if destination == "Notices/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md":
        return "native-v3/docs/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md"
    suffix = destination.removeprefix("Runtime/speech-cpu/notices/nemo-speech/")
    return "native-v3/artifacts/speech/build-143ffe977a2a4bf0abef53add286d8f1/upstream-share/licenses/nemo-speech/" + suffix


def make_inputs(workspace):
    files = []
    for destination in RUNTIME_DESTINATIONS + NOTICE_DESTINATIONS:
        source = source_for(destination)
        payload = ("fixture:" + destination).encode()
        path = workspace / Path(source)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(payload)
        role = "host" if destination.endswith("speech-host.exe") else (
            "runtime" if "/runtime/" in destination else "notice")
        files.append({
            "role": role,
            "source": source,
            "destination": destination,
            "bytes": len(payload),
            "sha256": hashlib.sha256(payload).hexdigest(),
        })
    return {
        "schema_version": 1,
        "profile": "speech-cpu-v1",
        "architecture": "x64",
        "components": {
            "speech_host": {
                "name": "WhisperDesk speech-host",
                "source_commit": "a" * 40,
                "source_tree_sha256": "b" * 64,
                "compiler": {"name": "MSVC", "version": "19.50.35717", "target_architecture": "x64"},
                "build_flags": ["/std:c++20", "/EHsc", "/utf-8", "/W4", "/WX", "/O2", "/MT"],
                "headers": [
                    {"name": "nlohmann-json", "version": "3.12.0", "workspace_source": ".tools/nlohmann-json-3.12.0/json.hpp", "bytes": 1, "sha256": "c" * 64},
                    {"name": "nemo-speech-asr", "version": "v0.1.0", "workspace_source": ".tools/nemo-cpu/include/nemo-speech/asr.h", "bytes": 1, "sha256": "d" * 64},
                ],
                "notice_destinations": list(NOTICE_DESTINATIONS[:2]),
            },
            "vendor_runtime": {
                "name": "NVIDIA NeMo-Speech.cpp",
                "version": "v0.1.0",
                "release_asset": "nemo-speech-0.1.0-windows-x86_64-cpu.zip",
                "release_asset_bytes": 4730421,
                "release_asset_sha256": "5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6",
                "release_url": "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip",
                "upstream_revision": None,
                "compiler": None,
                "notice_destinations": list(NOTICE_DESTINATIONS[2:13]),
            },
        },
        "files": files,
        "offline_licensing": {
            "notice_destination": NOTICE_DESTINATIONS[-1],
            "dependencies": [
                {"name": "NSec.Cryptography", "version": "26.4.0", "package_path": "NSec.Cryptography.dll", "bytes": 111104, "sha256": "e13a3f375f153c48a8220c29dd83827462a80099537c9e43b10d9aaad2176d6b"},
                {"name": "libsodium", "version": "1.0.22", "package_path": "libsodium.dll", "bytes": 462848, "sha256": "64a1f143868309069f0a0a3c8141c0853c4f17243ddf734e92b11c5411739771"},
            ],
        },
    }


class NativeRuntimeStageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.workspace = Path(self.temp.name) / "workspace"
        self.workspace.mkdir()
        self.inputs = make_inputs(self.workspace)
        self.inputs_path = self.workspace / "native-v3/packaging/native-runtime-inputs.json"
        self.inputs_path.parent.mkdir(parents=True)
        self.write_inputs()
        self.output = Path(self.temp.name) / "stage"
        self.module = load_stage_module()

    def write_inputs(self):
        self.inputs_path.write_text(json.dumps(self.inputs), encoding="utf-8")

    def require_module(self):
        self.assertIsNotNone(self.module, "stage_native_runtime.py must implement the production staging API")

    def test_valid_fixed_closure_creates_sanitized_deterministic_manifest(self):
        self.require_module()
        result = self.module.stage_runtime(self.workspace, self.inputs_path, self.output)
        self.assertEqual(result["file_count"], 24)
        manifest_path = self.output / "Runtime/speech-cpu/runtime-package.json"
        manifest_bytes = manifest_path.read_bytes()
        manifest = json.loads(manifest_bytes)
        self.assertEqual([item["destination"] for item in manifest["files"]],
                         list(RUNTIME_DESTINATIONS + NOTICE_DESTINATIONS))
        self.assertNotIn(b'"source"', manifest_bytes)
        self.assertNotIn(b"workspace_source", manifest_bytes)
        self.assertTrue(manifest_bytes.endswith(b"\n"))
        self.assertEqual(manifest_bytes, self.module.render_runtime_manifest(self.inputs))

    def test_missing_wrong_length_hash_and_notice_each_fail_closed(self):
        self.require_module()
        mutations = (
            (0, "missing", lambda p: p.unlink()),
            (1, "length", lambda p: p.write_bytes(p.read_bytes() + b"x")),
            (2, "hash", lambda p: p.write_bytes(b"x" * p.stat().st_size)),
            (10, "notice", lambda p: p.unlink()),
        )
        for index, label, mutate in mutations:
            with self.subTest(label=label):
                case_workspace = Path(self.temp.name) / label
                case_workspace.mkdir()
                case = make_inputs(case_workspace)
                case_path = case_workspace / "native-v3/packaging/native-runtime-inputs.json"
                case_path.parent.mkdir(parents=True)
                case_path.write_text(json.dumps(case), encoding="utf-8")
                mutate(case_workspace / Path(case["files"][index]["source"]))
                with self.assertRaises(self.module.StageError):
                    self.module.stage_runtime(case_workspace, case_path, Path(self.temp.name) / (label + "-stage"))

    def test_schema_rejects_unknown_keys_sizes_roles_profiles_and_architectures(self):
        self.require_module()
        mutations = (
            ("unknown-top", lambda d: d.update({"extra": 1})),
            ("unknown-file", lambda d: d["files"][0].update({"extra": 1})),
            ("null-size", lambda d: d["files"][0].update({"bytes": None})),
            ("bool-size", lambda d: d["files"][0].update({"bytes": True})),
            ("fraction-size", lambda d: d["files"][0].update({"bytes": 1.5})),
            ("unknown-role", lambda d: d["files"][0].update({"role": "test"})),
            ("wrong-profile", lambda d: d.update({"profile": "base"})),
            ("wrong-architecture", lambda d: d.update({"architecture": "arm64"})),
            ("wrong-vendor-digest", lambda d: d["components"]["vendor_runtime"].update({"release_asset_sha256": "0" * 64})),
            ("fabricated-vendor-revision", lambda d: d["components"]["vendor_runtime"].update({"upstream_revision": "unknown-guess"})),
            ("fabricated-vendor-compiler", lambda d: d["components"]["vendor_runtime"].update({"compiler": "unknown-guess"})),
            ("moved-crypto-path", lambda d: d["offline_licensing"]["dependencies"][0].update({"package_path": "runtimes/win-x64/NSec.Cryptography.dll"})),
        )
        for label, mutate in mutations:
            with self.subTest(label=label):
                changed = copy.deepcopy(self.inputs)
                mutate(changed)
                self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
                with self.assertRaises(self.module.InputError):
                    self.module.load_inputs(self.inputs_path)

    def test_arbitrary_bridge_artifact_directory_is_not_an_approved_source_root(self):
        self.require_module()
        changed = copy.deepcopy(self.inputs)
        for item in changed["files"]:
            item["source"] = item["source"].replace("bridge-fixture", "bridge-unreviewed")
        self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
        with self.assertRaises(self.module.InputError):
            self.module.load_inputs(self.inputs_path)

    def test_new_runtime_build_can_stage_with_one_consistent_source_directory(self):
        self.require_module()
        changed = copy.deepcopy(self.inputs)
        old = "build-143ffe977a2a4bf0abef53add286d8f1"
        new = "build-" + "a" * 32
        for item in changed["files"]:
            source = self.workspace / item["source"]
            item["source"] = item["source"].replace(old, new)
            target = self.workspace / item["source"]
            if target != source:
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(source.read_bytes())
        self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
        self.module.stage_runtime(self.workspace, self.inputs_path, self.output)

    def test_mixed_or_arbitrary_runtime_build_directories_are_rejected(self):
        self.require_module()
        old = "build-143ffe977a2a4bf0abef53add286d8f1"
        for replacement, index in (("build-" + "b" * 32, 2), ("build-unreviewed", 1)):
            with self.subTest(replacement=replacement):
                changed = copy.deepcopy(self.inputs)
                changed["files"][index]["source"] = changed["files"][index]["source"].replace(old, replacement)
                with self.assertRaises(self.module.InputError):
                    self.module.validate_inputs(changed)

    def test_duplicate_json_keys_and_casefolded_destinations_are_rejected(self):
        self.require_module()
        raw = json.dumps(self.inputs).replace('"profile": "speech-cpu-v1",', '"profile": "speech-cpu-v1", "profile": "speech-cpu-v1",', 1)
        self.inputs_path.write_text(raw, encoding="utf-8")
        with self.assertRaises(self.module.InputError):
            self.module.load_inputs(self.inputs_path)
        changed = copy.deepcopy(self.inputs)
        changed["files"][1]["destination"] = changed["files"][0]["destination"].upper()
        self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
        with self.assertRaises(self.module.InputError):
            self.module.load_inputs(self.inputs_path)

    def test_traversal_absolute_unc_and_overlong_paths_fail_before_filesystem_access(self):
        self.require_module()
        invalid = ("../escape", "C:/escape", "/escape", "//server/share/file", "a" * 241)
        for value in invalid:
            with self.subTest(value=value[:20]):
                changed = copy.deepcopy(self.inputs)
                changed["files"][0]["source"] = value
                changed["files"][0]["destination"] = value
                self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
                with self.assertRaises(self.module.InputError):
                    self.module.stage_runtime(Path(self.temp.name) / "does-not-exist", self.inputs_path,
                                              Path(self.temp.name) / "never-created")

    def test_existing_output_is_never_overwritten(self):
        self.require_module()
        self.output.mkdir()
        marker = self.output / "keep.txt"
        marker.write_text("keep", encoding="utf-8")
        with self.assertRaises(self.module.StageError):
            self.module.stage_runtime(self.workspace, self.inputs_path, self.output)
        self.assertEqual(marker.read_text(encoding="utf-8"), "keep")

    def test_linked_input_source_parent_and_output_are_rejected(self):
        self.require_module()
        external = Path(self.temp.name) / "external"
        external.mkdir()
        link = Path(self.temp.name) / "linked-workspace"
        try:
            link.symlink_to(self.workspace, target_is_directory=True)
        except OSError:
            self.skipTest("Host does not allow unprivileged directory links")
        with self.assertRaises(self.module.StageError):
            self.module.stage_runtime(link, link / "native-v3/packaging/native-runtime-inputs.json",
                                      Path(self.temp.name) / "linked-stage")
        source = self.workspace / Path(self.inputs["files"][0]["source"])
        source.unlink()
        source.symlink_to(external / "outside.exe")
        with self.assertRaises(self.module.StageError):
            self.module.stage_runtime(self.workspace, self.inputs_path, Path(self.temp.name) / "source-stage")
        output_link = Path(self.temp.name) / "output-link"
        output_link.symlink_to(external, target_is_directory=True)
        with self.assertRaises(self.module.StageError):
            self.module.stage_runtime(self.workspace, self.inputs_path, output_link)

    def test_manifest_size_record_and_file_count_limits_are_enforced(self):
        self.require_module()
        oversized = b"{" + b" " * (128 * 1024) + b"}"
        self.inputs_path.write_bytes(oversized)
        with self.assertRaises(self.module.InputError):
            self.module.load_inputs(self.inputs_path)
        changed = copy.deepcopy(self.inputs)
        changed["files"] += copy.deepcopy(changed["files"][:9])
        self.inputs_path.write_text(json.dumps(changed), encoding="utf-8")
        with self.assertRaises(self.module.InputError):
            self.module.load_inputs(self.inputs_path)


if __name__ == "__main__":
    unittest.main()
