using System.Security.Cryptography;

namespace WhisperDesk.Core;

public sealed class HarperArtifactVerification
{
    internal HarperArtifactVerification(bool valid, GrammarReason reason) { IsValid = valid; Reason = reason; }
    public bool IsValid { get; }
    public GrammarReason Reason { get; }
    public override string ToString() => $"HarperArtifactVerification(valid={IsValid}, reason={Reason}, path-redacted)";
}

public sealed class HarperArtifactManifest
{
    public const string PinnedVersion = "2.6.0";
    public const long PinnedExecutableSize = 58_918_400;
    public const string PinnedExecutableSha256 = "2757AFD872A1572962659AAB2762CC55FB075DDE97D5FC59960111D01F1D2038";

    public HarperArtifactManifest(string executablePath, string version, long executableSize, string sha256)
    {
        if (!Path.IsPathFullyQualified(executablePath)) throw new GrammarValidationException("Executable path must be absolute.");
        if (version != PinnedVersion || executableSize != PinnedExecutableSize ||
            !string.Equals(sha256, PinnedExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new GrammarValidationException("Only the pinned Harper artifact is admitted.");
        ExecutablePath = Path.GetFullPath(executablePath);
        Version = version;
        ExecutableSize = executableSize;
        Sha256 = sha256.ToUpperInvariant();
    }

    public string ExecutablePath { get; }
    public string Version { get; }
    public long ExecutableSize { get; }
    public string Sha256 { get; }

    public HarperArtifactVerification Verify()
    {
        try
        {
            var file = new FileInfo(ExecutablePath);
            if (!file.Exists || file.Length != ExecutableSize) return new(false, GrammarReason.RuntimeUnavailable);
            using var stream = new FileStream(ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = Convert.ToHexString(SHA256.HashData(stream));
            return string.Equals(actual, Sha256, StringComparison.Ordinal)
                ? new HarperArtifactVerification(true, GrammarReason.None)
                : new HarperArtifactVerification(false, GrammarReason.RuntimeUnavailable);
        }
        catch { return new HarperArtifactVerification(false, GrammarReason.RuntimeUnavailable); }
    }

    public HarperArtifactManifest WithExecutablePath(string executablePath) =>
        new(executablePath, Version, ExecutableSize, Sha256);

    public HarperProcessDescriptor ToProcessDescriptor()
    {
        if (!Verify().IsValid) throw new GrammarValidationException("Pinned Harper artifact verification failed.");
        return HarperProcessDescriptor.CreateProduction(ExecutablePath);
    }

    public override string ToString() => $"HarperArtifactManifest(version={Version}, size={ExecutableSize}, sha256-redacted, path-redacted)";
}

public sealed class HarperProcessDescriptor
{
    private HarperProcessDescriptor(string executable, IEnumerable<string> arguments, bool synthetic)
    { Executable = executable; Arguments = arguments.ToArray(); IsSyntheticFixture = synthetic; }
    public string Executable { get; }
    public IReadOnlyList<string> Arguments { get; }
    internal bool IsSyntheticFixture { get; }

    internal static HarperProcessDescriptor CreateProduction(string executable) => new(executable, ["--stdio"], false);

    internal static HarperProcessDescriptor CreateSyntheticFixture(string dotnetExecutable, string fixtureDll, string scenario)
    {
        if (!Path.IsPathFullyQualified(dotnetExecutable) || !Path.IsPathFullyQualified(fixtureDll) ||
            !string.Equals(Path.GetFileName(fixtureDll), "WhisperDesk.Grammar.ProcessFixture.dll", StringComparison.Ordinal) ||
            !File.Exists(dotnetExecutable) || !File.Exists(fixtureDll) || string.IsNullOrWhiteSpace(scenario))
            throw new GrammarValidationException("Synthetic fixture descriptor is invalid.");
        return new HarperProcessDescriptor(Path.GetFullPath(dotnetExecutable),
            [Path.GetFullPath(fixtureDll), "--stdio", "--scenario=" + scenario], true);
    }

    public override string ToString() => $"HarperProcessDescriptor(synthetic={IsSyntheticFixture}, argument-count={Arguments.Count}, path-redacted)";
}
