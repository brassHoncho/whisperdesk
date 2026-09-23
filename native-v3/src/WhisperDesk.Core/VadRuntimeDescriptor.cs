using System.Security.Cryptography;

namespace WhisperDesk.Core;

internal readonly record struct VadRootIdentity(uint Volume, ulong FileId);
internal sealed record VadRuntimeEntry(string RelativePath, long Bytes, string Sha256);

internal sealed class VadRuntimeDescriptor
{
    private readonly byte[] _manifestHash;
    internal VadRuntimeDescriptor(string stageRoot, int manifestBytes, ReadOnlySpan<byte> manifestHash, VadRootIdentity rootIdentity, string reviewIdentity)
    {
        if (string.IsNullOrEmpty(stageRoot) || !Path.IsPathFullyQualified(stageRoot) || stageRoot.StartsWith(@"\\") ||
            stageRoot.Length < 4 || stageRoot[1] != ':' || stageRoot[2] != '\\' || stageRoot.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetFullPath(stageRoot), stageRoot, StringComparison.Ordinal) || Path.EndsInDirectorySeparator(stageRoot) ||
            manifestBytes is < 1 or > 1048576 || manifestHash.Length != 32 || rootIdentity.Volume == 0 || rootIdentity.FileId == 0 ||
            reviewIdentity.Length != 40 || !VadManifestParser.LowerHex(reviewIdentity)) throw Invalid();
        StageRoot = stageRoot; ManifestBytes = manifestBytes; _manifestHash = manifestHash.ToArray(); RootIdentity = rootIdentity; ReviewIdentity = reviewIdentity;
    }
    internal string StageRoot { get; }
    internal int ManifestBytes { get; }
    internal VadRootIdentity RootIdentity { get; }
    internal string ReviewIdentity { get; }
    internal string ExecutablePath => Path.Combine(StageRoot, "Runtime/Vad/host/WhisperDesk.VadHost.exe");
    internal string WorkingDirectory => Path.GetDirectoryName(ExecutablePath)!;
    internal static VadRuntimeDescriptor FromValidatedPreviewMaterialization(
        string stageRoot, int manifestBytes, ReadOnlySpan<byte> manifestHash, VadRootIdentity rootIdentity, string reviewIdentity) =>
        new(stageRoot, manifestBytes, manifestHash, rootIdentity, reviewIdentity);
    internal IReadOnlyList<VadRuntimeEntry> ParseManifest(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length != ManifestBytes || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes.Span), _manifestHash)) throw Invalid();
        return VadManifestParser.Parse(bytes);
    }
    private static IOException Invalid() => new("VAD runtime approval rejected.");
}
