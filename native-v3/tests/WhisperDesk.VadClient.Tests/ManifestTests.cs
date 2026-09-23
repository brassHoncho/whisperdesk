using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class ManifestTests
{
    internal const string Repo = "C:/tools/whisper_dictation/text_to_voice_v4/.claude/worktrees/native-overhaul";
    internal const string SourceStage = Repo + "/.tools/task-16c-stage-final/accepted";
    internal const string Pin = "6656067ba392e8804b2c544d6884d665170f6571f915b90b9d47a6e39ab4a8ed";
    internal const string Review = "d47a81eebc6fb1ca5f62ad481bcdf574c395f393";
    internal static byte[] Manifest() => File.ReadAllBytes(SourceStage + "/manifest.json");
    internal static VadRuntimeDescriptor Approved(string? root = null, VadRootIdentity? identity = null) =>
        new(Path.GetFullPath(root ?? SourceStage), 38626, Convert.FromHexString(Pin), identity ?? new(1, 1), Review);

    [Fact]
    public void IndependentlyPinnedCandidateYieldsCompleteRequiredClosure()
    {
        var entries = Approved().ParseManifest(Manifest());
        Assert.Equal(207, entries.Count);
        Assert.Contains(entries, e => e.RelativePath == "Runtime/Vad/host/hostpolicy.dll");
        Assert.Contains(entries, e => e.RelativePath == "Runtime/Vad/host/WhisperDesk.VadHost.runtimeconfig.json");
    }
    [Fact]
    public void SiblingBytesCannotReplaceIndependentApproval()
    {
        var changed = Manifest(); changed[100] ^= 1;
        Assert.Throws<IOException>(() => Approved().ParseManifest(changed));
    }
    [Fact]
    public void CallerMutationCannotReplaceManifestPin()
    {
        var pin = Convert.FromHexString(Pin);
        var descriptor = new VadRuntimeDescriptor(Path.GetFullPath(SourceStage), 38626, pin, new(1, 1), Review);
        Array.Clear(pin);
        Assert.Equal(207, descriptor.ParseManifest(Manifest()).Count);
    }
    [Theory]
    [InlineData("duplicate-root")][InlineData("extra-root")][InlineData("wrong-scope")][InlineData("extra-entry")]
    [InlineData("duplicate-entry")][InlineData("case-collision")][InlineData("zero-size")][InlineData("negative-size")]
    [InlineData("string-size")][InlineData("fraction-size")][InlineData("uppercase-hash")][InlineData("missing-required")]
    [InlineData("traversal")][InlineData("backslash")][InlineData("ads")][InlineData("reserved")][InlineData("trailing-dot")]
    [InlineData("extra-native")][InlineData("payload-bound")]
    public void ApprovedBytesStillRequireStrictSchemaAndCanonicalClosure(string mutation)
    {
        var root = JsonNode.Parse(Manifest())!.AsObject(); var files = root["files"]!.AsArray(); var first = files[0]!.AsObject();
        switch (mutation)
        {
            case "extra-root": root["extra"] = true; break;
            case "wrong-scope": root["scope"] = "release"; break;
            case "extra-entry": first["extra"] = true; break;
            case "duplicate-entry": files.Add(first.DeepClone()); break;
            case "case-collision": var copy = first.DeepClone(); copy["path"] = first["path"]!.GetValue<string>().ToUpperInvariant(); files.Add(copy); break;
            case "zero-size": first["bytes"] = 0; break;
            case "negative-size": first["bytes"] = -1; break;
            case "string-size": first["bytes"] = "1"; break;
            case "fraction-size": first["bytes"] = 1.5; break;
            case "uppercase-hash": first["sha256"] = first["sha256"]!.GetValue<string>().ToUpperInvariant(); break;
            case "missing-required": files.RemoveAt(files.Select((n, i) => (n, i)).Single(v => v.n!["path"]!.GetValue<string>().EndsWith("hostpolicy.dll")).i); break;
            case "traversal": first["path"] = "Runtime/Vad/host/../evil.dll"; break;
            case "backslash": first["path"] = "Runtime\\Vad\\host\\evil.dll"; break;
            case "ads": first["path"] = "Runtime/Vad/host/evil.dll:stream"; break;
            case "reserved": first["path"] = "Runtime/Vad/host/CON.dll"; break;
            case "trailing-dot": first["path"] = "Runtime/Vad/host/evil.dll."; break;
            case "extra-native": first["path"] = "Runtime/Vad/native/foreign.dll"; break;
            case "payload-bound": first["bytes"] = 536870913; break;
        }
        var text = root.ToJsonString();
        if (mutation == "duplicate-root") text = text.Insert(1, "\"schemaVersion\":1,");
        var bytes = Encoding.UTF8.GetBytes(text);
        // Pure grammar test: approval is explicit synthetic input, not actual runtime admission.
        var descriptor = new VadRuntimeDescriptor(Path.GetFullPath(SourceStage), bytes.Length, SHA256.HashData(bytes), new(1, 1), Review);
        Assert.Throws<IOException>(() => descriptor.ParseManifest(bytes));
    }
}
