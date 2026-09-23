using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class VadApprovedCatalogTests
{
    private const string ApprovalPin = "43fb68160edd323f812d5e1bac9862d10b73b6c50c4029c7708205883664582b";
    private static byte[] Approval() => Resource("WhisperDesk.VadClient.Tests.VadCatalog.approval.json");
    private static byte[] Manifest() => Resource("WhisperDesk.VadClient.Tests.VadCatalog.manifest.json");

    [Fact]
    public void ExactFrozenPairYieldsApprovedCompleteClosure()
    {
        var catalog = VadApprovedCatalog.ParseForTests(Approval(), Convert.FromHexString(ApprovalPin), Manifest());

        Assert.Equal("engineering-preview", catalog.DeliveryChannel);
        Assert.Equal("vad-dev-preview-v1", catalog.Profile);
        Assert.Equal("x64", catalog.Architecture);
        Assert.Equal("WhisperDesk.VadPreview", catalog.SourceLayout);
        Assert.Equal("d78e019172247a50378ea27193e2250d031f6572", catalog.SourceAcceptanceRevision);
        Assert.Equal("d78e019172247a50378ea27193e2250d031f6572", catalog.BuildBaseRevision);
        Assert.Equal("8defe293bf80ab5b374ea13396224e212e5c6546922a251194525dae06aee783", catalog.IndependentReviewSha256);
        Assert.Equal("task-16e3p2c1-publish-stage-v1", catalog.Provenance.RecipeId);
        Assert.Equal("task-16e3p2c1-provenance.md", catalog.Provenance.EvidenceDocument);
        Assert.Equal("52fcb6e9a99687c79a7a6f2eb89f3726c8ede9cae5b06b9bcd2044cd319eb9da", catalog.Provenance.EvidenceSha256);
        Assert.Equal("10.0.401", catalog.Provenance.SdkVersion);
        Assert.Equal("89c788f615634094cc441593d167d9fba9a9f049a5d1ddea87d4fde222d6f42c", catalog.Provenance.CompilerFingerprint);
        Assert.Equal("10.0.12", catalog.Provenance.DotnetRuntimeVersion);
        Assert.Equal("1.30.0", catalog.Provenance.OnnxRuntimeVersion);
        Assert.Equal("9.0.0", catalog.Provenance.TensorsVersion);
        Assert.Equal(207, catalog.Entries.Count);
        Assert.Equal(101244952, catalog.Entries.Sum(entry => entry.Bytes));
        Assert.Contains(catalog.Entries, entry => entry.RelativePath == "Runtime/Vad/host/WhisperDesk.VadHost.exe");
        Assert.Contains(catalog.Entries, entry => entry.RelativePath == "Runtime/Vad/model/silero-v6.2.1.onnx");
    }

    [Fact]
    public void CompiledLoaderMatchesExplicitBuildProfile()
    {
        var resourceNames = typeof(VadApprovedCatalog).Assembly.GetManifestResourceNames();
        var catalog = VadApprovedCatalog.LoadCompiled();
#if WHISPERDESK_VAD_CATALOG_EXPECTED
        Assert.NotNull(catalog);
        Assert.Equal(207, catalog.Entries.Count);
        Assert.Contains("WhisperDesk.Core.VadCatalog.vad-dev-preview-v1.approval.json", resourceNames);
        Assert.Contains("WhisperDesk.Core.VadCatalog.vad-dev-preview-v1.manifest.json", resourceNames);
#else
        Assert.Null(catalog);
        Assert.DoesNotContain(resourceNames, name => name.StartsWith("WhisperDesk.Core.VadCatalog.", StringComparison.Ordinal));
#endif
    }

    [Theory]
    [InlineData("approval")]
    [InlineData("manifest")]
    public void EitherResourceDigestMismatchIsRejected(string resource)
    {
        var approval = Approval();
        var manifest = Manifest();
        var expectedApproval = Convert.FromHexString(ApprovalPin);
        if (resource == "approval") expectedApproval[0] ^= 1;
        else manifest[100] ^= 1;

        AssertRejected(() => VadApprovedCatalog.ParseForTests(approval, expectedApproval, manifest));
    }

    [Theory]
    [InlineData("root-duplicate")]
    [InlineData("root-missing")]
    [InlineData("root-unknown")]
    [InlineData("root-type")]
    [InlineData("provenance-duplicate")]
    [InlineData("provenance-missing")]
    [InlineData("provenance-unknown")]
    [InlineData("provenance-type")]
    [InlineData("manifest-duplicate")]
    [InlineData("manifest-missing")]
    [InlineData("manifest-unknown")]
    [InlineData("manifest-type")]
    [InlineData("malformed")]
    public void EnvelopeRejectsMalformedDuplicateMissingUnknownAndWrongTypes(string mutation)
    {
        var text = Encoding.UTF8.GetString(Approval());
        if (mutation == "malformed") text = text[..^2];
        else if (mutation.EndsWith("-duplicate", StringComparison.Ordinal))
        {
            var marker = mutation.StartsWith("root", StringComparison.Ordinal) ? "{" :
                mutation.StartsWith("provenance", StringComparison.Ordinal) ? "\"provenance\": {" : "\"manifest\": {";
            var property = mutation.StartsWith("root", StringComparison.Ordinal) ? "\"schemaVersion\":1," :
                mutation.StartsWith("provenance", StringComparison.Ordinal) ? "\"recipeId\":\"duplicate\"," : "\"bytes\":1,";
            text = text.Insert(text.IndexOf(marker, StringComparison.Ordinal) + marker.Length, property);
        }
        else
        {
            var root = JsonNode.Parse(text)!.AsObject();
            var target = mutation.StartsWith("root", StringComparison.Ordinal) ? root :
                root[mutation.StartsWith("provenance", StringComparison.Ordinal) ? "provenance" : "manifest"]!.AsObject();
            if (mutation.EndsWith("-missing", StringComparison.Ordinal))
                target.Remove(mutation.StartsWith("root", StringComparison.Ordinal) ? "profile" : mutation.StartsWith("provenance", StringComparison.Ordinal) ? "recipeId" : "bytes");
            else if (mutation.EndsWith("-unknown", StringComparison.Ordinal)) target["unexpected"] = true;
            else target[mutation.StartsWith("root", StringComparison.Ordinal) ? "profile" : mutation.StartsWith("provenance", StringComparison.Ordinal) ? "recipeId" : "bytes"] = true;
            text = root.ToJsonString();
        }

        AssertSyntheticEnvelopeRejected(text, Manifest());
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("deliveryChannel")]
    [InlineData("profile")]
    [InlineData("architecture")]
    [InlineData("sourceLayout")]
    [InlineData("sourceAcceptanceRevision")]
    [InlineData("buildBaseRevision")]
    [InlineData("independentReviewSha256")]
    [InlineData("recipeId")]
    [InlineData("evidenceDocument")]
    [InlineData("evidenceSha256")]
    [InlineData("sdkVersion")]
    [InlineData("compilerFingerprint")]
    [InlineData("dotnetRuntimeVersion")]
    [InlineData("onnxRuntimeVersion")]
    [InlineData("tensorsVersion")]
    [InlineData("resourceName")]
    [InlineData("bytes")]
    [InlineData("sha256")]
    [InlineData("entryCount")]
    [InlineData("payloadBytes")]
    public void EnvelopeRequiresEveryFrozenValue(string field)
    {
        var root = JsonNode.Parse(Approval())!.AsObject();
        var target = root.ContainsKey(field) ? root : root["provenance"]!.AsObject().ContainsKey(field) ? root["provenance"]!.AsObject() : root["manifest"]!.AsObject();
        target[field] = field is "schemaVersion" or "bytes" or "entryCount" or "payloadBytes" ? 2 : field is "sdkVersion" or "compilerFingerprint" ? "invented" : "wrong";

        AssertSyntheticEnvelopeRejected(root.ToJsonString(), Manifest());
    }

    [Theory]
    [InlineData("sdk-null")]
    [InlineData("sdk-wrong")]
    [InlineData("compiler-null")]
    [InlineData("compiler-wrong")]
    public void SdkAndCompilerMustMatchCurrentReviewedProvenance(string mutation)
    {
        var root = JsonNode.Parse(Approval())!.AsObject();
        var provenance = root["provenance"]!.AsObject();
        switch (mutation)
        {
            case "sdk-null": provenance["sdkVersion"] = null; break;
            case "sdk-wrong": provenance["sdkVersion"] = "10.0.402"; break;
            case "compiler-null": provenance["compilerFingerprint"] = null; break;
            case "compiler-wrong": provenance["compilerFingerprint"] = new string('a', 64); break;
        }

        AssertSyntheticEnvelopeRejected(root.ToJsonString(), Manifest());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("case-collision")]
    [InlineData("traversal")]
    [InlineData("generated-host-pin")]
    public void ManifestGrammarAndFrozenInventoryAreReused(string mutation)
    {
        var manifest = JsonNode.Parse(Manifest())!.AsObject();
        var files = manifest["files"]!.AsArray();
        var host = files.Select(node => node!.AsObject()).First(entry => entry["path"]!.GetValue<string>() == "Runtime/Vad/host/WhisperDesk.VadHost.exe");
        switch (mutation)
        {
            case "missing":
                files.Select(node => node!.AsObject()).First(entry => entry["path"]!.GetValue<string>() == "Runtime/Vad/host/hostpolicy.dll")["path"] = "Runtime/Vad/host/lostpolicy.dll";
                break;
            case "extra": files.Add(new JsonObject { ["path"] = "Runtime/Vad/host/extra.dll", ["bytes"] = 1L, ["sha256"] = new string('a', 64) }); break;
            case "case-collision": var duplicate = host.DeepClone(); duplicate["path"] = "Runtime/Vad/host/WHISPERDESK.VADHOST.EXE"; files.Add(duplicate); break;
            case "traversal": host["path"] = "Runtime/Vad/host/../WhisperDesk.VadHost.exe"; break;
            case "generated-host-pin":
                host["sha256"] = new string('a', 64);
                var frozenApproval = Approval();
                var changedManifest = PadManifest(manifest);
                AssertRejected(() => VadApprovedCatalog.ParseForTests(frozenApproval, Convert.FromHexString(ApprovalPin), changedManifest));
                return;
        }
        var manifestBytes = PadManifest(manifest);
        var approval = ApprovalWithManifestDigest(manifestBytes);

        AssertSyntheticManifestRejected(approval, manifestBytes);
    }

    [Fact]
    public void TestOnlyManifestDigestSubstitutionReachesSharedGrammar()
    {
        var manifest = JsonNode.Parse(Manifest())!.AsObject();
        var entry = manifest["files"]!.AsArray()[0]!.AsObject();
        entry["sha256"] = new string('a', 64);
        var manifestBytes = PadManifest(manifest);
        var approvalText = ApprovalWithManifestDigest(manifestBytes);
        var approvalBytes = Encoding.UTF8.GetBytes(approvalText);

        var catalog = VadApprovedCatalog.ParseForTests(approvalBytes, SHA256.HashData(approvalBytes), manifestBytes, SHA256.HashData(manifestBytes));

        Assert.Equal(207, catalog.Entries.Count);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("total")]
    public void ManifestCountAndTotalAreRecomputed(string mutation)
    {
        if (mutation == "count")
        {
            var manifest = JsonNode.Parse(Manifest())!.AsObject();
            manifest["files"]!.AsArray().Add(new JsonObject { ["path"] = "Runtime/Vad/host/extra.dll", ["bytes"] = 1L, ["sha256"] = new string('a', 64) });
            var manifestBytes = PadManifest(manifest);
            AssertSyntheticManifestRejected(ApprovalWithManifestDigest(manifestBytes), manifestBytes);
        }
        else
        {
            var manifest = JsonNode.Parse(Manifest())!.AsObject();
            var first = manifest["files"]!.AsArray()[0]!.AsObject();
            first["bytes"] = first["bytes"]!.GetValue<long>() + 1;
            var manifestBytes = PadManifest(manifest);
            AssertSyntheticManifestRejected(ApprovalWithManifestDigest(manifestBytes), manifestBytes);
        }
    }

    [Fact]
    public void ApprovalMetadataAndJsonDepthAreBounded()
    {
        var oversized = Encoding.UTF8.GetBytes(new string(' ', 65537));
        AssertRejected(() => VadApprovedCatalog.ParseForTests(oversized, SHA256.HashData(oversized), Manifest()));

        var root = JsonNode.Parse(Approval())!.AsObject();
        root["unexpected"] = JsonNode.Parse("[[[[[[[[[1]]]]]]]]]");
        AssertSyntheticEnvelopeRejected(root.ToJsonString(), Manifest());
    }

    [Fact]
    public void ManifestMetadataSizeIsBounded()
    {
        var manifest = new byte[1048577];
        AssertRejected(() => VadManifestParser.Parse(manifest));
    }

    [Fact]
    public void CallerMutationCannotAlterRetainedApproval()
    {
        var approval = Approval();
        var manifest = Manifest();
        var catalog = VadApprovedCatalog.ParseForTests(approval, Convert.FromHexString(ApprovalPin), manifest);
        Array.Clear(approval);
        Array.Clear(manifest);

        Assert.Equal("vad-dev-preview-v1", catalog.Profile);
        Assert.Equal(207, catalog.Entries.Count);
        Assert.Throws<NotSupportedException>(() => ((IList<VadRuntimeEntry>)catalog.Entries).Add(new("Runtime/Vad/host/evil.dll", 1, new string('a', 64))));
    }

    private static string ApprovalWithManifestDigest(byte[] manifest)
    {
        var root = JsonNode.Parse(Approval())!.AsObject();
        var metadata = root["manifest"]!.AsObject();
        metadata["sha256"] = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
        return root.ToJsonString();
    }

    private static byte[] PadManifest(JsonObject manifest)
    {
        var bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        Assert.True(bytes.Length <= 38626, "Synthetic manifest must fit the frozen byte count.");
        return bytes.Concat(Enumerable.Repeat((byte)' ', 38626 - bytes.Length)).ToArray();
    }

    private static void AssertSyntheticManifestRejected(string approvalText, byte[] manifest)
    {
        var approval = Encoding.UTF8.GetBytes(approvalText);
        AssertRejected(() => VadApprovedCatalog.ParseForTests(approval, SHA256.HashData(approval), manifest, SHA256.HashData(manifest)));
    }

    private static void AssertSyntheticEnvelopeRejected(string approvalText, byte[] manifest)
    {
        var approval = Encoding.UTF8.GetBytes(approvalText);
        AssertRejected(() => VadApprovedCatalog.ParseForTests(approval, SHA256.HashData(approval), manifest));
    }

    private static void AssertRejected(Action action)
    {
        var exception = Assert.Throws<IOException>(action);
        Assert.Equal("VAD runtime approval rejected.", exception.Message);
    }

    private static byte[] Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
