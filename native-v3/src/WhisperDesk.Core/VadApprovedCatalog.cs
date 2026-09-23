using System.Security.Cryptography;
using System.Text.Json;

namespace WhisperDesk.Core;

internal sealed record VadCatalogProvenance(
    string RecipeId,
    string EvidenceDocument,
    string EvidenceSha256,
    string? SdkVersion,
    string? CompilerFingerprint,
    string DotnetRuntimeVersion,
    string OnnxRuntimeVersion,
    string TensorsVersion);

internal sealed class VadApprovedCatalog
{
    internal const string ApprovalResourceName = "WhisperDesk.Core.VadCatalog.vad-dev-preview-v1.approval.json";
    internal const string ManifestResourceName = "WhisperDesk.Core.VadCatalog.vad-dev-preview-v1.manifest.json";
    internal const string ApprovalSha256 = "43fb68160edd323f812d5e1bac9862d10b73b6c50c4029c7708205883664582b";
    internal const string ManifestSha256 = "248a8292fa335d1d349187dd6a379b72ae42bbc4facc7d0239a72934113356a0";
    private const int MaximumApprovalBytes = 65536;
    private const int MaximumManifestBytes = 1048576;
    private readonly byte[] _manifestBytes;

    private VadApprovedCatalog(
        string deliveryChannel,
        string profile,
        string architecture,
        string sourceLayout,
        string sourceAcceptanceRevision,
        string buildBaseRevision,
        string independentReviewSha256,
        VadCatalogProvenance provenance,
        IReadOnlyList<VadRuntimeEntry> entries,
        ReadOnlySpan<byte> manifestBytes)
    {
        DeliveryChannel = deliveryChannel;
        Profile = profile;
        Architecture = architecture;
        SourceLayout = sourceLayout;
        SourceAcceptanceRevision = sourceAcceptanceRevision;
        BuildBaseRevision = buildBaseRevision;
        IndependentReviewSha256 = independentReviewSha256;
        Provenance = provenance;
        Entries = Array.AsReadOnly(entries.ToArray());
        _manifestBytes = manifestBytes.ToArray();
    }

    internal string DeliveryChannel { get; }
    internal string Profile { get; }
    internal string Architecture { get; }
    internal string SourceLayout { get; }
    internal string SourceAcceptanceRevision { get; }
    internal string BuildBaseRevision { get; }
    internal string IndependentReviewSha256 { get; }
    internal VadCatalogProvenance Provenance { get; }
    internal IReadOnlyList<VadRuntimeEntry> Entries { get; }

    internal byte[] GetManifestBytes() => _manifestBytes.ToArray();

    internal static VadApprovedCatalog? LoadCompiled()
    {
        var assembly = typeof(VadApprovedCatalog).Assembly;
        using var approvalStream = assembly.GetManifestResourceStream(ApprovalResourceName);
        using var manifestStream = assembly.GetManifestResourceStream(ManifestResourceName);
        if (approvalStream is null && manifestStream is null) return null;
        if (approvalStream is null || manifestStream is null) throw Invalid();
        var approval = ReadBounded(approvalStream, MaximumApprovalBytes);
        var manifest = ReadBounded(manifestStream, MaximumManifestBytes);
        return Parse(approval, Convert.FromHexString(ApprovalSha256), manifest, Convert.FromHexString(ManifestSha256));
    }

    internal static VadApprovedCatalog ParseForTests(
        ReadOnlyMemory<byte> approvalBytes,
        ReadOnlySpan<byte> expectedApprovalSha256,
        ReadOnlyMemory<byte> manifestBytes) =>
        Parse(approvalBytes, expectedApprovalSha256, manifestBytes, Convert.FromHexString(ManifestSha256));

    internal static VadApprovedCatalog ParseForTests(
        ReadOnlyMemory<byte> approvalBytes,
        ReadOnlySpan<byte> expectedApprovalSha256,
        ReadOnlyMemory<byte> manifestBytes,
        ReadOnlySpan<byte> testOnlyExpectedManifestSha256) =>
        Parse(approvalBytes, expectedApprovalSha256, manifestBytes, testOnlyExpectedManifestSha256);

    private static VadApprovedCatalog Parse(
        ReadOnlyMemory<byte> approvalBytes,
        ReadOnlySpan<byte> expectedApprovalSha256,
        ReadOnlyMemory<byte> manifestBytes,
        ReadOnlySpan<byte> expectedManifestSha256)
    {
        if (approvalBytes.Length is < 1 or > MaximumApprovalBytes || expectedApprovalSha256.Length != 32 || expectedManifestSha256.Length != 32 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(approvalBytes.Span), expectedApprovalSha256)) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(approvalBytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            VadManifestParser.ExactFields(root,
                "schemaVersion", "deliveryChannel", "profile", "architecture", "sourceLayout", "sourceAcceptanceRevision",
                "buildBaseRevision", "independentReviewSha256", "provenance", "manifest");
            RequireInteger(root, "schemaVersion", 1);
            var deliveryChannel = RequireString(root, "deliveryChannel", "engineering-preview");
            var profile = RequireString(root, "profile", "vad-dev-preview-v1");
            var architecture = RequireString(root, "architecture", "x64");
            var sourceLayout = RequireString(root, "sourceLayout", "WhisperDesk.VadPreview");
            var sourceAcceptanceRevision = RequireLowerHexString(root, "sourceAcceptanceRevision", 40, "d78e019172247a50378ea27193e2250d031f6572");
            var buildBaseRevision = RequireLowerHexString(root, "buildBaseRevision", 40, "d78e019172247a50378ea27193e2250d031f6572");
            var independentReviewSha256 = RequireLowerHexString(root, "independentReviewSha256", 64, "8defe293bf80ab5b374ea13396224e212e5c6546922a251194525dae06aee783");

            var provenanceElement = root.GetProperty("provenance");
            VadManifestParser.ExactFields(provenanceElement,
                "recipeId", "evidenceDocument", "evidenceSha256", "sdkVersion", "compilerFingerprint",
                "dotnetRuntimeVersion", "onnxRuntimeVersion", "tensorsVersion");
            var provenance = new VadCatalogProvenance(
                RequireString(provenanceElement, "recipeId", "task-16e3p2c1-publish-stage-v1"),
                RequireString(provenanceElement, "evidenceDocument", "task-16e3p2c1-provenance.md"),
                RequireLowerHexString(provenanceElement, "evidenceSha256", 64, "52fcb6e9a99687c79a7a6f2eb89f3726c8ede9cae5b06b9bcd2044cd319eb9da"),
                RequireString(provenanceElement, "sdkVersion", "10.0.401"),
                RequireLowerHexString(provenanceElement, "compilerFingerprint", 64, "89c788f615634094cc441593d167d9fba9a9f049a5d1ddea87d4fde222d6f42c"),
                RequireString(provenanceElement, "dotnetRuntimeVersion", "10.0.12"),
                RequireString(provenanceElement, "onnxRuntimeVersion", "1.30.0"),
                RequireString(provenanceElement, "tensorsVersion", "9.0.0"));

            var manifestElement = root.GetProperty("manifest");
            VadManifestParser.ExactFields(manifestElement, "resourceName", "bytes", "sha256", "entryCount", "payloadBytes");
            RequireString(manifestElement, "resourceName", ManifestResourceName);
            RequireInteger(manifestElement, "bytes", 38626);
            var expectedManifestSha256Text = Convert.ToHexString(expectedManifestSha256).ToLowerInvariant();
            var manifestSha256 = RequireLowerHexString(manifestElement, "sha256", 64, expectedManifestSha256Text);
            RequireInteger(manifestElement, "entryCount", 207);
            RequireInteger(manifestElement, "payloadBytes", 101244952);

            if (manifestBytes.Length is < 1 or > MaximumManifestBytes || manifestBytes.Length != 38626 ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(manifestBytes.Span), Convert.FromHexString(manifestSha256))) throw Invalid();
            var entries = VadManifestParser.Parse(manifestBytes);
            if (entries.Count != 207 || entries.Sum(entry => entry.Bytes) != 101244952) throw Invalid();
            return new(deliveryChannel, profile, architecture, sourceLayout, sourceAcceptanceRevision, buildBaseRevision, independentReviewSha256, provenance, entries, manifestBytes.Span);
        }
        catch (IOException) { throw; }
        catch (JsonException) { throw Invalid(); }
        catch (InvalidOperationException) { throw Invalid(); }
        catch (FormatException) { throw Invalid(); }
        catch (OverflowException) { throw Invalid(); }
    }

    private static string RequireString(JsonElement element, string propertyName, string expected)
    {
        var property = element.GetProperty(propertyName);
        if (property.ValueKind != JsonValueKind.String || property.GetString() != expected) throw Invalid();
        return expected;
    }

    private static string RequireLowerHexString(JsonElement element, string propertyName, int length, string expected)
    {
        var value = RequireString(element, propertyName, expected);
        if (value.Length != length || !VadManifestParser.LowerHex(value)) throw Invalid();
        return value;
    }

    private static void RequireInteger(JsonElement element, string propertyName, long expected)
    {
        var property = element.GetProperty(propertyName);
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt64(out var value) || value != expected) throw Invalid();
    }

    private static byte[] ReadBounded(Stream stream, int maximumBytes)
    {
        if (stream.CanSeek && (stream.Length is < 1 || stream.Length > maximumBytes)) throw Invalid();
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var room = maximumBytes + 1 - (int)memory.Length;
            var read = stream.Read(buffer, 0, Math.Min(buffer.Length, room));
            if (read == 0) break;
            memory.Write(buffer, 0, read);
            if (memory.Length > maximumBytes) throw Invalid();
        }
        if (memory.Length == 0) throw Invalid();
        return memory.ToArray();
    }

    private static IOException Invalid() => VadManifestParser.Invalid();
}
