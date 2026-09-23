namespace WhisperDesk.Core;

public sealed class LocalEditPreviewDescriptor
{
    private const long QwenModelBytes = 1_270_808_448;
    private const string QwenModelSha256 = "516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b";

    public LocalEditPreviewDescriptor(string runtimeExecutablePath, string workingDirectory,
        long executableBytes, string executableSha256, string buildIdentitySha256,
        string approvedRootPath, uint approvedRootVolumeSerialNumber, ulong approvedRootFileIndex,
        string modelPath)
    {
        ArgumentNullException.ThrowIfNull(runtimeExecutablePath);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        ArgumentNullException.ThrowIfNull(executableSha256);
        ArgumentNullException.ThrowIfNull(buildIdentitySha256);
        ArgumentNullException.ThrowIfNull(approvedRootPath);
        ArgumentNullException.ThrowIfNull(modelPath);
        if (!IsCanonicalModelPath(modelPath))
            throw new ArgumentException("The local edit model path must be an absolute canonical local GGUF path.", nameof(modelPath));

        var anchor = new LocalEditApprovedRootAnchor(approvedRootPath,
            approvedRootVolumeSerialNumber, approvedRootFileIndex);
        InternalBuild = new LocalEditDeveloperBuild(runtimeExecutablePath, workingDirectory,
            executableBytes, executableSha256, buildIdentitySha256, anchor);
        Model = new LocalEditModelSpec(modelPath, QwenModelBytes, QwenModelSha256,
            LocalEditTemplateProfileId.Qwen35_2B_NoThinking);
    }

    internal LocalEditDeveloperBuild InternalBuild { get; }
    internal LocalEditModelSpec Model { get; }

    public string RuntimeExecutablePath => InternalBuild.ExecutablePath;
    public string WorkingDirectory => InternalBuild.WorkingDirectory;
    public long ExecutableBytes => InternalBuild.ExecutableBytes;
    public string ExecutableSha256 => InternalBuild.ExecutableSha256;
    public string BuildIdentitySha256 => InternalBuild.BuildIdentitySha256;
    public string ApprovedRootPath => InternalBuild.ApprovedRootAnchor!.CanonicalDirectoryPath;
    public uint ApprovedRootVolumeSerialNumber => InternalBuild.ApprovedRootAnchor!.VolumeSerialNumber;
    public ulong ApprovedRootFileIndex => InternalBuild.ApprovedRootAnchor!.FileIndex;
    public string ModelPath => Model.LocalAbsolutePath;

    public override string ToString() => "LocalEditPreviewDescriptor([redacted])";

    private static bool IsCanonicalModelPath(string value)
    {
        if (!LocalEditDeveloperBuild.IsAbsoluteLocal(value) ||
            !string.Equals(Path.GetExtension(value), ".gguf", StringComparison.OrdinalIgnoreCase)) return false;
        var components = value[3..].Split('\\');
        if (components.Length == 0 || components.Any(component => component.Length is < 1 or > 255 ||
            component is "." or ".." || component.EndsWith(' ') || component.EndsWith('.') ||
            component.Any(character => character < 32 || character is ':' or '<' or '>' or '"' or '|' or '?' or '*'))) return false;
        try { return string.Equals(Path.GetFullPath(value), value, StringComparison.OrdinalIgnoreCase); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        { return false; }
    }
}
