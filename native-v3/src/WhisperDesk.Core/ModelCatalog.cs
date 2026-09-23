namespace WhisperDesk.Core;

public sealed record ModelDescriptor(
    string Id,
    string DisplayName,
    Uri DownloadUri,
    string FileName,
    long ExpectedSize,
    string Sha256,
    Uri ModelCardUri,
    Uri LicenseUri);

public enum ModelDownloadStage
{
    Downloading,
    Verifying,
    Ready,
}

public sealed record ModelDownloadProgress(ModelDownloadStage Stage, long Bytes, long TotalBytes);

public enum ModelLocalState
{
    Missing,
    Ready,
    Conflict,
}

public sealed record ModelLocalStatus(ModelLocalState State, string Path);

public enum ModelDownloadError
{
    InvalidDescriptor,
    UnsafePath,
    ExistingArtifactConflict,
    DownloadInProgress,
    PartialStateConflict,
    Transport,
    HttpStatus,
    InvalidRange,
    LengthMismatch,
    ChecksumMismatch,
    PublishConflict,
    RedirectPolicy,
    Storage,
}

public sealed class ModelDownloadException : Exception
{
    public ModelDownloadException(ModelDownloadError code, string message, Exception? innerException = null)
        : base(message, innerException) => Code = code;

    public ModelDownloadError Code { get; }
}

public static class ModelCatalog
{
    public const long MaximumSupportedModelBytes = 8L * 1024 * 1024 * 1024;

    public static ModelDescriptor NemotronEnglish06BQ8Preview { get; } = new(
        "nemotron-en-0.6b-q8",
        "Nemotron English 0.6B Q8 (preview)",
        new Uri("https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b/resolve/ebe59e5a817142986528bbbee5dba8db7b38ed50/nemotron-speech-streaming-en-0.6b.q8_0.gguf"),
        "nemotron-speech-streaming-en-0.6b.q8_0.gguf",
        699_872_960,
        "d9a01898d2a611c8764e23a1c2f45e70bbd5a425dc4de93692ac951dd603812d",
        new Uri("https://huggingface.co/nvidia/nemotron-speech-streaming-en-0.6b"),
        new Uri("https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/"));

    public static IReadOnlyList<ModelDescriptor> All { get; } = Array.AsReadOnly(new[] { NemotronEnglish06BQ8Preview });
}
