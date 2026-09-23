import importlib.util
import hashlib
import json
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest import mock

SCRIPT = Path(__file__).resolve().parents[1] / "tools" / "audit_package.py"
MODEL_NOTICE_SOURCE = Path(__file__).resolve().parents[1] / "third-party" / "models" / "nemotron-en-0.6b-q8"
MODEL_NOTICE_DESTINATION = Path("Notices/nemotron-en-0.6b-q8")
MODEL_NOTICE_FILES = {
    "manifest.json",
    "MODEL-CARD.md",
    "Notice.txt",
    "NVIDIA-Open-Model-License.pdf",
    "NVIDIA-Trustworthy-AI-Terms.pdf",
}
MODEL_NOTICE_MANIFEST_SHA256 = "e8ed87ba219cbf5ddcdb58977f3c4b00497bf1d812150f6343d90609d4203e96"
spec = importlib.util.spec_from_file_location("audit_package", SCRIPT)
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

MANIFEST = '<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity Name="WhisperDesk.Development" Publisher="CN=Development" Version="3.0.0.0" ProcessorArchitecture="x64" /></Package>'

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


def write_model_notices(root):
    destination = root / MODEL_NOTICE_DESTINATION
    destination.mkdir(parents=True, exist_ok=True)
    for name in MODEL_NOTICE_FILES:
        shutil.copyfile(MODEL_NOTICE_SOURCE / name, destination / name)
    return destination


def write_speech_fixture(root, inputs_directory=None):
    write_model_notices(root)
    files = []
    for destination in RUNTIME_DESTINATIONS + NOTICE_DESTINATIONS:
        payload = ("fixture:" + destination).encode()
        path = root / Path(destination)
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(payload)
        role = "host" if destination.endswith("speech-host.exe") else (
            "runtime" if "/runtime/" in destination else "notice")
        if destination == RUNTIME_DESTINATIONS[0]:
            source = "native-v3/artifacts/speech/bridge-fixture/speech-host.exe"
        elif destination.startswith("Runtime/speech-cpu/runtime/"):
            source = "native-v3/artifacts/speech/build-143ffe977a2a4bf0abef53add286d8f1/runtime/" + Path(destination).name
        elif destination == NOTICE_DESTINATIONS[0]:
            source = "native-v3/artifacts/speech/bridge-fixture/nlohmann-json-LICENSE.MIT"
        elif destination == NOTICE_DESTINATIONS[1]:
            source = "native-v3/artifacts/speech/bridge-fixture/nlohmann-json.md"
        elif destination == NOTICE_DESTINATIONS[-1]:
            source = "native-v3/docs/THIRD_PARTY_NOTICES_OFFLINE_LICENSING.md"
        else:
            suffix = destination.removeprefix("Runtime/speech-cpu/notices/nemo-speech/")
            source = "native-v3/artifacts/speech/build-143ffe977a2a4bf0abef53add286d8f1/upstream-share/licenses/nemo-speech/" + suffix
        files.append({"role": role, "source": source,
                      "destination": destination, "bytes": len(payload),
                      "sha256": hashlib.sha256(payload).hexdigest()})
    crypto = (
        ("NSec.Cryptography", "26.4.0", "NSec.Cryptography.dll", b"synthetic-nsec-code-without-key-material"),
        ("libsodium", "1.0.22", "libsodium.dll", b"synthetic-sodium"),
    )
    dependencies = []
    for name, version, destination, payload in crypto:
        (root / destination).write_bytes(payload)
        dependencies.append({"name": name, "version": version, "package_path": destination,
                             "bytes": len(payload), "sha256": hashlib.sha256(payload).hexdigest()})
    data = {
        "schema_version": 1, "profile": "speech-cpu-v1", "architecture": "x64",
        "components": {
            "speech_host": {"name": "WhisperDesk speech-host", "source_commit": "a" * 40,
                            "source_tree_sha256": "b" * 64,
                            "compiler": {"name": "MSVC", "version": "19.50.35717", "target_architecture": "x64"},
                            "build_flags": ["/std:c++20", "/EHsc", "/utf-8", "/W4", "/WX", "/O2", "/MT"],
                            "headers": [
                                {"name": "nlohmann-json", "version": "3.12.0", "workspace_source": ".tools/nlohmann-json-3.12.0/json.hpp", "bytes": 1, "sha256": "c" * 64},
                                {"name": "nemo-speech-asr", "version": "v0.1.0", "workspace_source": ".tools/nemo-cpu/include/nemo-speech/asr.h", "bytes": 1, "sha256": "d" * 64}],
                            "notice_destinations": list(NOTICE_DESTINATIONS[:2])},
            "vendor_runtime": {"name": "NVIDIA NeMo-Speech.cpp", "version": "v0.1.0",
                               "release_asset": "nemo-speech-0.1.0-windows-x86_64-cpu.zip",
                               "release_asset_bytes": 4730421, "release_asset_sha256": "5e4ea81046012edcd77fd8848de8eefb5a4ba38cc26f52eb544ab184695a75d6",
                               "release_url": "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.1.0/nemo-speech-0.1.0-windows-x86_64-cpu.zip",
                               "upstream_revision": None, "compiler": None,
                               "notice_destinations": list(NOTICE_DESTINATIONS[2:13])}},
        "files": files,
        "offline_licensing": {"notice_destination": NOTICE_DESTINATIONS[-1], "dependencies": dependencies},
    }
    sanitized_components = json.loads(json.dumps(data["components"]))
    for header in sanitized_components["speech_host"]["headers"]:
        del header["workspace_source"]
    runtime_manifest = {
        "schema_version": 1, "profile": data["profile"], "architecture": data["architecture"],
        "components": sanitized_components,
        "files": [{key: item[key] for key in ("role", "destination", "bytes", "sha256")} for item in files],
        "offline_licensing": data["offline_licensing"],
    }
    manifest_path = root / "Runtime/speech-cpu/runtime-package.json"
    manifest_path.write_text(json.dumps(runtime_manifest, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    inputs_parent = Path(inputs_directory) if inputs_directory is not None else root.parent
    inputs_parent.mkdir(parents=True, exist_ok=True)
    inputs = inputs_parent / (root.name + "-inputs.json")
    inputs.write_text(json.dumps(data), encoding="utf-8")
    return inputs, manifest_path


def repin_nsec(root, inputs_path, manifest_path, payload):
    digest = hashlib.sha256(payload).hexdigest()
    (root / "NSec.Cryptography.dll").write_bytes(payload)
    inputs = json.loads(inputs_path.read_text(encoding="utf-8"))
    inputs["offline_licensing"]["dependencies"][0]["bytes"] = len(payload)
    inputs["offline_licensing"]["dependencies"][0]["sha256"] = digest
    inputs_path.write_text(json.dumps(inputs), encoding="utf-8")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["offline_licensing"]["dependencies"][0]["bytes"] = len(payload)
    manifest["offline_licensing"]["dependencies"][0]["sha256"] = digest
    manifest_path.write_text(json.dumps(manifest, sort_keys=True, indent=2) + "\n", encoding="utf-8")


class PackageAuditTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.fixture_inputs = tempfile.TemporaryDirectory()
        self.addCleanup(self.fixture_inputs.cleanup)
        self.root = Path(self.temp.name)
        (self.root / "AppxManifest.xml").write_text(MANIFEST)
        write_model_notices(self.root)

    def write_speech_fixture(self, root):
        inputs, manifest_path = write_speech_fixture(root, self.fixture_inputs.name)
        self.addCleanup(inputs.unlink, missing_ok=True)
        return inputs, manifest_path

    def test_clean_package_is_not_certification(self):
        result = module.audit(self.root)
        self.assertTrue(result["audit_pass"])
        self.assertEqual(result["store_certification"], "not_evaluated")
        self.assertEqual({
            "model_id": "nemotron-en-0.6b-q8",
            "file_count": 5,
            "manifest_sha256": MODEL_NOTICE_MANIFEST_SHA256,
            "verified": True,
        }, result["model_notices"])

    def test_both_profiles_require_the_exact_pinned_model_notice_bundle(self):
        base = module.audit(self.root, profile="base")
        self.assertTrue(base["audit_pass"], base["errors"])
        self.assertEqual(5, base["model_notices"]["file_count"])
        self.assertEqual(MODEL_NOTICE_MANIFEST_SHA256,
                         base["model_notices"]["manifest_sha256"])
        self.assertTrue(base["model_notices"]["verified"])

        speech_root = self.root / "speech"
        speech_root.mkdir()
        (speech_root / "AppxManifest.xml").write_text(MANIFEST)
        inputs, _ = self.write_speech_fixture(speech_root)
        speech = module.audit(speech_root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertTrue(speech["audit_pass"], speech["errors"])
        self.assertEqual(5, speech["model_notices"]["file_count"])
        self.assertEqual(MODEL_NOTICE_MANIFEST_SHA256,
                         speech["model_notices"]["manifest_sha256"])
        self.assertTrue(speech["model_notices"]["verified"])

    def test_missing_or_modified_model_notice_fails_closed(self):
        for label, mutate in (
            ("missing", lambda root: (root / MODEL_NOTICE_DESTINATION / "Notice.txt").unlink()),
            ("modified", lambda root: (root / MODEL_NOTICE_DESTINATION / "MODEL-CARD.md").write_bytes(b"modified")),
        ):
            with self.subTest(label=label):
                case = self.root / label
                case.mkdir()
                (case / "AppxManifest.xml").write_text(MANIFEST)
                write_model_notices(case)
                mutate(case)
                result = module.audit(case)
                self.assertFalse(result["audit_pass"])
                self.assertFalse(result["model_notices"]["verified"])

    def test_extra_model_notice_subtree_member_fails_closed(self):
        extra = self.root / MODEL_NOTICE_DESTINATION / "nested" / "unreviewed.txt"
        extra.parent.mkdir()
        extra.write_text("unreviewed", encoding="utf-8")

        result = module.audit(self.root)

        self.assertFalse(result["audit_pass"])
        self.assertFalse(result["model_notices"]["verified"])
        self.assertTrue(any(error["path"] == extra.relative_to(self.root).as_posix()
                            for error in result["errors"]))

    def test_linked_model_notice_is_rejected_without_reading_external_bytes(self):
        with tempfile.TemporaryDirectory() as external:
            external_notice = Path(external) / "Notice.txt"
            external_notice.write_text("private-external-notice", encoding="utf-8")
            notice = self.root / MODEL_NOTICE_DESTINATION / "Notice.txt"
            notice.unlink()
            try:
                notice.symlink_to(external_notice)
            except OSError:
                self.skipTest("Host does not allow unprivileged symlinks")

            result = module.audit(self.root)

        self.assertFalse(result["audit_pass"])
        self.assertFalse(result["model_notices"]["verified"])
        self.assertNotIn("private-external-notice", str(result))

    def test_linked_extra_notice_member_cannot_report_bundle_verified(self):
        extra = self.root / MODEL_NOTICE_DESTINATION / "linked-extra.txt"
        extra.write_text("must-not-be-read", encoding="utf-8")
        original_linked = module.linked

        def classify_extra_as_linked(path):
            return path == extra or original_linked(path)

        original_open = Path.open

        def reject_extra_read(path, *args, **kwargs):
            if path == extra:
                self.fail("audit read a package member rejected as linked")
            return original_open(path, *args, **kwargs)

        with mock.patch.object(module, "linked", classify_extra_as_linked), \
             mock.patch.object(Path, "open", reject_extra_read):
            result = module.audit(self.root)

        self.assertFalse(result["audit_pass"])
        self.assertFalse(result["model_notices"]["verified"])
        self.assertTrue(any(error["path"] == extra.relative_to(self.root).as_posix()
                            and "linked" in error["reason"] for error in result["errors"]))

    def test_existing_denylist_still_rejects_model_and_installer_payloads_with_valid_notices(self):
        for name in ("weights.onnx", "setup.msi"):
            (self.root / name).write_bytes(b"synthetic")

        result = module.audit(self.root)

        self.assertFalse(result["audit_pass"])
        rejected = {error["path"] for error in result["errors"]}
        self.assertEqual({"weights.onnx", "setup.msi"}, rejected)
        self.assertTrue(result["model_notices"]["verified"])

    def test_secret_spanning_buffer_boundary(self):
        (self.root / "innocent.dat").write_bytes(b"x" * 65530 + b"-----BEGIN ED25519 PRIVATE KEY-----\nsynthetic-key-only")
        result = module.audit(self.root)
        self.assertFalse(result["audit_pass"])
        self.assertNotIn("synthetic-key-only", str(result))

    def test_models_user_data_browser_and_installer_excluded(self):
        for name in ("weights.onnx", "history.db", "QtWebEngineCore.dll", "setup.msi", "sign.pfx"):
            (self.root / name).write_bytes(b"synthetic")
        result = module.audit(self.root)
        self.assertEqual(len(result["errors"]), 5)
        self.assertFalse(result["audit_pass"])

    def test_missing_manifest(self):
        (self.root / "AppxManifest.xml").unlink()
        self.assertFalse(module.audit(self.root)["audit_pass"])

    def test_controlled_insertion_helpers_are_excluded_from_both_package_profiles(self):
        inputs, _ = self.write_speech_fixture(self.root)
        for name in ("insertion-preview-host.exe", "insertion-preview-target.exe"):
            path = self.root / "Runtime" / "insertion-preview" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"engineering-only-fixture")
        for profile in ("base", "speech-cpu-v1"):
            with self.subTest(profile=profile):
                result = module.audit(self.root, profile=profile,
                                      inputs_path=inputs if profile == "speech-cpu-v1" else None)
                self.assertFalse(result["audit_pass"])
                rejected = {item["path"] for item in result["errors"]}
                self.assertIn("Runtime/insertion-preview/insertion-preview-host.exe", rejected)
                self.assertIn("Runtime/insertion-preview/insertion-preview-target.exe", rejected)

    def test_other_architecture_rejected(self):
        (self.root / "AppxManifest.xml").write_text(MANIFEST.replace('"x64"', '"arm64"'))
        self.assertFalse(module.audit(self.root)["audit_pass"])

    def test_nested_and_neutral_extension_patterns(self):
        for name in ("models/weights.dat", "history.json", "QtWebEngine/core.dll", "weights.bin"):
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"synthetic")
        self.assertEqual(len(module.audit(self.root)["errors"]), 4)

    def test_missing_identity_field(self):
        (self.root / "AppxManifest.xml").write_text(MANIFEST.replace(' Name="WhisperDesk.Development"', ''))
        self.assertFalse(module.audit(self.root)["audit_pass"])

    def test_file_symlink_rejected_without_read(self):
        with tempfile.TemporaryDirectory() as external:
            source = Path(external) / "secret.dat"
            source.write_text("private-external-content")
            try:
                (self.root / "linked.dat").symlink_to(source)
            except OSError:
                self.skipTest("Host does not allow unprivileged symlinks")
            result = module.audit(self.root)
            self.assertFalse(result["audit_pass"])
            self.assertNotIn("private-external-content", str(result))

    def test_speech_profile_accepts_only_independently_pinned_runtime_and_crypto(self):
        inputs, _ = self.write_speech_fixture(self.root)
        result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertTrue(result["audit_pass"], result["errors"])
        self.assertEqual(result["runtime_closure"]["file_count"], 24)
        self.assertEqual(result["offline_licensing"]["dependency_count"], 2)

    def test_speech_profile_rejects_missing_wrong_and_unknown_runtime_members(self):
        for label, mutate in (
            ("missing", lambda: (self.root / RUNTIME_DESTINATIONS[0]).unlink()),
            ("wrong", lambda: (self.root / RUNTIME_DESTINATIONS[1]).write_bytes(b"wrong")),
            ("unknown", lambda: (self.root / "Runtime/speech-cpu/runtime/extra.dll").write_bytes(b"extra")),
        ):
            with self.subTest(label=label):
                case = self.root / label
                case.mkdir()
                (case / "AppxManifest.xml").write_text(MANIFEST)
                inputs, _ = self.write_speech_fixture(case)
                old_root = self.root
                self.root = case
                try:
                    mutate()
                    self.assertFalse(module.audit(case, profile="speech-cpu-v1", inputs_path=inputs)["audit_pass"])
                finally:
                    self.root = old_root

    def test_package_manifest_cannot_override_independent_inputs(self):
        inputs, manifest_path = self.write_speech_fixture(self.root)
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest["files"][0]["sha256"] = "0" * 64
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertFalse(result["audit_pass"])
        self.assertTrue(any("manifest" in error["reason"] for error in result["errors"]))

    def test_null_runtime_manifest_is_not_an_object_contract(self):
        inputs, manifest_path = self.write_speech_fixture(self.root)
        manifest_path.write_text("null\n", encoding="utf-8")
        result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertFalse(result["audit_pass"])
        self.assertTrue(any("object" in error["reason"] for error in result["errors"]))

    def test_other_runtime_manifest_root_types_are_not_object_contracts(self):
        for label, raw in (("array", "[]\n"), ("string", '"manifest"\n'),
                           ("number", "1\n"), ("true", "true\n"), ("false", "false\n")):
            with self.subTest(label=label):
                case = self.root / label
                case.mkdir()
                (case / "AppxManifest.xml").write_text(MANIFEST)
                inputs, manifest_path = self.write_speech_fixture(case)
                manifest_path.write_text(raw, encoding="utf-8")
                result = module.audit(case, profile="speech-cpu-v1", inputs_path=inputs)
                self.assertFalse(result["audit_pass"])
                self.assertTrue(any("root must be a JSON object" in error["reason"]
                                    for error in result["errors"]))

    def test_private_marker_exception_is_exact_controller_reviewed_tuple(self):
        approved = ("speech-cpu-v1", "NSec.Cryptography.dll", 278528,
                    "eb62dd1c769f9970654ad968fb8b373b33b3a77f883db5f8f88f508cb74a053f")
        self.assertTrue(module.approved_private_marker_literal(*approved))
        rejected = (
            ("base", approved[1], approved[2], approved[3]),
            (approved[0], "other/NSec.Cryptography.dll", approved[2], approved[3]),
            (approved[0], approved[1], approved[2] + 1, approved[3]),
            (approved[0], approved[1], approved[2], "0" * 64),
        )
        for candidate in rejected:
            with self.subTest(candidate=candidate[:3]):
                self.assertFalse(module.approved_private_marker_literal(*candidate))

    def test_matching_input_and_manifest_cannot_exempt_unapproved_nsec_marker_bytes(self):
        payloads = {
            "private-key-shaped": (b"-----BEGIN PRIVATE KEY-----\n"
                                   b"U1lOVEhFVElDLUlORVJULU5PVC1BLUtFWQ==\n"
                                   b"-----END PRIVATE KEY-----\n"),
            "unknown-marker-binary": b"unknown-code\x00-----BEGIN PRIVATE KEY-----\x00unreviewed",
        }
        for label, payload in payloads.items():
            with self.subTest(label=label):
                case = self.root / label
                case.mkdir()
                (case / "AppxManifest.xml").write_text(MANIFEST)
                inputs, manifest_path = self.write_speech_fixture(case)
                repin_nsec(case, inputs, manifest_path, payload)
                result = module.audit(case, profile="speech-cpu-v1", inputs_path=inputs)
                self.assertFalse(result["audit_pass"])
                self.assertTrue(any(error["path"] == "NSec.Cryptography.dll" and
                                    "private key marker" in error["reason"]
                                    for error in result["errors"]))

    def test_linked_runtime_parent_never_opens_external_package_files(self):
        external_temp = tempfile.TemporaryDirectory()
        self.addCleanup(external_temp.cleanup)
        external = Path(external_temp.name)
        inputs, _ = self.write_speech_fixture(external)
        (self.root / "Runtime").mkdir()
        try:
            (self.root / "Runtime/speech-cpu").symlink_to(
                external / "Runtime/speech-cpu", target_is_directory=True)
        except OSError:
            self.skipTest("Host does not allow unprivileged directory links")
        for relative in (NOTICE_DESTINATIONS[-1], "NSec.Cryptography.dll", "libsodium.dll"):
            source = external / relative
            destination = self.root / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            destination.write_bytes(source.read_bytes())

        opened_external = []
        original_open = Path.open

        def observed_open(path, *args, **kwargs):
            resolved = path.resolve(strict=False)
            if resolved == external or external in resolved.parents:
                opened_external.append(resolved)
            return original_open(path, *args, **kwargs)

        with mock.patch.object(Path, "open", observed_open):
            result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertFalse(result["audit_pass"])
        self.assertEqual(opened_external, [],
                         "profile verification opened files through a rejected linked parent")

    def test_crypto_notice_and_dependency_bytes_are_required(self):
        inputs, _ = self.write_speech_fixture(self.root)
        (self.root / "NSec.Cryptography.dll").write_bytes(b"wrong")
        (self.root / NOTICE_DESTINATIONS[-1]).unlink()
        result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertFalse(result["audit_pass"])
        self.assertGreaterEqual(len([e for e in result["errors"] if "offline licensing" in e["reason"]]), 2)

    def test_fake_insertion_model_object_pdb_and_extra_speech_copies_are_rejected(self):
        inputs, _ = self.write_speech_fixture(self.root)
        for relative in ("fake-speech-host.exe", "insertion-host.exe", "payload.obj", "symbols.pdb",
                         "Runtime/speech-cpu/model.onnx", "other/speech-host.exe"):
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"synthetic")
        result = module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)
        self.assertFalse(result["audit_pass"])
        rejected = {error["path"] for error in result["errors"]}
        self.assertTrue({"fake-speech-host.exe", "insertion-host.exe", "payload.obj", "symbols.pdb",
                         "Runtime/speech-cpu/model.onnx", "other/speech-host.exe"}.issubset(rejected))

    def test_base_profile_rejects_runtime_tree_and_speech_requires_inputs(self):
        (self.root / "Runtime/speech-cpu").mkdir(parents=True)
        (self.root / "Runtime/speech-cpu/speech-host.exe").write_bytes(b"synthetic")
        self.assertFalse(module.audit(self.root, profile="base")["audit_pass"])
        with self.assertRaises(ValueError):
            module.audit(self.root, profile="speech-cpu-v1")

    def test_wrong_profile_architecture_and_oversized_package_manifest_fail(self):
        inputs, manifest_path = self.write_speech_fixture(self.root)
        data = json.loads(inputs.read_text(encoding="utf-8"))
        data["architecture"] = "arm64"
        inputs.write_text(json.dumps(data), encoding="utf-8")
        self.assertFalse(module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)["audit_pass"])
        data["architecture"] = "x64"
        inputs.write_text(json.dumps(data), encoding="utf-8")
        manifest_path.write_bytes(b"{" + b" " * (128 * 1024) + b"}")
        self.assertFalse(module.audit(self.root, profile="speech-cpu-v1", inputs_path=inputs)["audit_pass"])


if __name__ == "__main__":
    unittest.main()
