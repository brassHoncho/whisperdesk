"""Development-only isolated VAD staging; release admission is a separate gate."""
from pathlib import Path
import argparse
import hashlib
import io
import json
import os
import stat
import zipfile

REPO = Path(__file__).resolve().parents[2]
CACHE = REPO / ".tools/task-16a-cli/.nuget/packages"
VC = Path("C:/Program Files/Microsoft Visual Studio/18/Community/VC/Redist/MSVC/14.50.35710/x64/Microsoft.VC145.CRT")
PINS = {
    "vcruntime140.dll": (123472, "184146852727a9db4eea06178716bec3cdbb1015c911f6b0f915b184ad7775b2"),
    "vcruntime140_1.dll": (47264, "e6bfb3662ab4b1969a73441dbe35c96d51441b6bff8cf1fe7430bd5b246ca605"),
    "msvcp140.dll": (553552, "def46aa6a8f72f27bafac0c43334419486a4d1dcdb6c479a8ef7034b3e1fa4cb"),
    "msvcp140_1.dll": (35488, "2dd670f874562fbdca5b022df1943d70a57ba91fde559280e3a1daebe4db2380"),
    "onnxruntime_providers_shared.dll": (21816, "b9b7ab9e2a8b08ee7ae4a7ac1c8bfd44a741f17ad8d0f764953140a57de0b796"),
    "onnxruntime.dll": (16462648, "7e39e2bdbba836d98071ef28620735ba36a47c554cf794585269aecc50fab0da"),
}


def fail():
    raise ValueError("VAD staging validation failed")


def no_reparse(path):
    path = Path(os.path.abspath(path))
    for part in [path, *path.parents]:
        if part.exists() and (part.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT): fail()
    return path


def read(path):
    path = no_reparse(path)
    if not path.is_file(): fail()
    return path.read_bytes()


def checked(data, sha, size=None):
    if (size is not None and len(data) != size) or hashlib.sha256(data).hexdigest() != sha: fail()
    return data


def stage(publish: Path, output: Path, task_root: Path):
    publish, output, task_root = map(no_reparse, (publish, output, task_root))
    tools = REPO / ".tools"
    if task_root.parent != tools or not task_root.name.startswith("task-16c-") or output == task_root or not output.is_relative_to(task_root): fail()
    if not publish.is_relative_to(tools) or not publish.relative_to(tools).parts[0].startswith("task-16c-"): fail()
    if not task_root.is_dir() or not publish.is_dir() or (output.exists() and (not output.is_dir() or any(output.iterdir()))): fail()
    # The source build closure is approved development output, not a release trust manifest.
    # Framework files are independently checked against the exact signed Microsoft nupkg.
    package = checked(read(CACHE / "microsoft.netcore.app.runtime.win-x64/10.0.12/microsoft.netcore.app.runtime.win-x64.10.0.12.nupkg"),
                      "0f63dee7ca4383cb16848966f81e439399e2058e1671ebe27e5eaf4b200e8691")
    with zipfile.ZipFile(io.BytesIO(package)) as archive:
        runtime = {Path(name).name: archive.read(name) for name in archive.namelist()
                   if name.startswith("runtimes/win-x64/") and name.endswith((".dll", ".exe"))}
        notices = {"DotNet-LICENSE.TXT": archive.read("LICENSE.TXT"), "DotNet-THIRD-PARTY-NOTICES.TXT": archive.read("THIRD-PARTY-NOTICES.TXT")}
    managed = checked(read(CACHE / "microsoft.ml.onnxruntime.managed/1.30.0/lib/net8.0/Microsoft.ML.OnnxRuntime.dll"),
                      "3fbf9ebc45474fa27e680bc97553c8bf247d8ec49933699a7e0aad0cf7aa141f")
    tensors = checked(read(CACHE / "system.numerics.tensors/9.0.0/lib/net9.0/System.Numerics.Tensors.dll"),
                      "9d96dc759fdb54cbc3c26ee65cfd78ff32e3745f418119cc0811e63d3f29ecb9")
    expected = runtime | {"Microsoft.ML.OnnxRuntime.dll": managed, "System.Numerics.Tensors.dll": tensors}
    generated = {"WhisperDesk.VadHost.exe", "WhisperDesk.VadHost.dll", "WhisperDesk.Vad.dll", "WhisperDesk.Vad.Protocol.dll",
                 "WhisperDesk.VadHost.deps.json", "WhisperDesk.VadHost.runtimeconfig.json"}
    omitted = {"WhisperDesk.VadHost.pdb", "WhisperDesk.Vad.pdb", "WhisperDesk.Vad.Protocol.pdb", "onnxruntime.lib", "onnxruntime_providers_shared.lib", "onnxruntime.dll", "onnxruntime_providers_shared.dll"}
    entries = list(publish.iterdir())
    names = {entry.name for entry in entries}
    if any(not entry.is_file() for entry in entries) or names != set(expected) | generated | omitted: fail()
    payload = {}
    for entry in entries:
        data = read(entry)
        if entry.name in expected and data != expected[entry.name]: fail()
        if entry.name not in omitted: payload["host/" + entry.name] = data
    dependencies = json.loads(payload["host/WhisperDesk.VadHost.deps.json"])["libraries"]
    if set(dependencies) != {"WhisperDesk.VadHost/1.0.0", "WhisperDesk.Vad/1.0.0", "WhisperDesk.Vad.Protocol/1.0.0",
                             "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.12", "Microsoft.ML.OnnxRuntime/1.30.0",
                             "Microsoft.ML.OnnxRuntime.Managed/1.30.0", "System.Numerics.Tensors/9.0.0"}: fail()
    for name, (size, sha) in PINS.items():
        source = CACHE / "microsoft.ml.onnxruntime/1.30.0/runtimes/win-x64/native" if name.startswith("onnx") else VC
        payload["native/" + name] = checked(read(source / name), sha, size)
    payload["model/silero-v6.2.1.onnx"] = checked(read(REPO / "native-v3/assets/vad/silero-v6.2.1.onnx"),
        "1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3", 2327524)
    notice_pins = {"ONNX-Runtime-LICENSE.txt": "2f07c72751aed99790b8a4869cf2311df85a860b22ded05fa22803587a48922c",
                  "ONNX-Runtime-ThirdPartyNotices.txt": "143764b952fdb1a7c69ce653bfba74a7744d6a8a573bfb73e235fba356c83de3",
                  "Silero-VAD-LICENSE.txt": "51c19c8be941a3fb00ccf58f0bf9053de9f7237a0b37327896eabad32dffe873"}
    for name, sha in notice_pins.items(): notices[name] = checked(read(REPO / "native-v3/third-party" / name), sha)
    payload.update({"notices/" + name: data for name, data in notices.items()})
    manifest = {"schemaVersion": 1, "scope": "development-stage; release admission and VC redistribution review pending", "files": []}
    # Validate every source before creating output. Copy the same verified bytes, not reopened paths.
    output.mkdir(exist_ok=True)
    for name, data in sorted(payload.items()):
        relative = "Runtime/Vad/" + name
        target = output / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        with target.open("xb") as stream: stream.write(data)
        manifest["files"].append({"path": relative, "bytes": len(data), "sha256": hashlib.sha256(data).hexdigest()})
    with (output / "manifest.json").open("x", encoding="utf-8") as stream: json.dump(manifest, stream, indent=2)
    return manifest


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--publish", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--task-root", type=Path, required=True)
    args = parser.parse_args()
    try:
        result = stage(args.publish, args.output, args.task_root)
        print("Staged", len(result["files"]), "verified files; development only.")
    except Exception:
        print("VAD staging validation failed")
        raise SystemExit(1)
