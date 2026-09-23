using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk.Core;

public sealed record ProcessRequest(string ExecutablePath, IReadOnlyList<string> Arguments)
{
    internal ResourceSessionCapture? ResourceCapture { get; init; }
}
public sealed record ProcessResult(int ExitCode, string StandardError);

public interface IProcessExecutor
{
    Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Executes local CLIs. Windows, WhisperDesk's supported platform, uses a suspended launch and a
/// private kill-on-close Job Object. The managed non-Windows fallback provides bounded cancellation
/// but cannot make the same pre-first-instruction process-tree ownership guarantee.
/// </summary>
public sealed class LocalProcessExecutor : IProcessExecutor
{
    private const int MaxDiagnosticCharacters = 16 * 1024;
    private static readonly TimeSpan DrainGrace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(2);
    private readonly IWindowsOwnedProcessNative? _ownedNative;
    private readonly IOwnedProcessResourceQuery? _resourceQuery;
    private readonly TimeProvider _time = TimeProvider.System;
    public LocalProcessExecutor() { }
    internal LocalProcessExecutor(IWindowsOwnedProcessNative native, IOwnedProcessResourceQuery query, TimeProvider time)
    { _ownedNative = native; _resourceQuery = query; _time = time; }

    public async Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows() || _ownedNative is not null)
            return await WindowsJobProcessRunner.ExecuteAsync(request, cancellationToken, _ownedNative, _resourceQuery, _time).ConfigureAwait(false);

        request.ResourceCapture?.MarkUnavailable("platform_unsupported");

        var start = new ProcessStartInfo(request.ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in request.Arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Runtime did not start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new TranscriptionException(TranscriptionErrorCode.RuntimeMissing, "The local transcription runtime could not be started.");
        }

        using var drainCancellation = new CancellationTokenSource();
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxDiagnosticCharacters, drainCancellation.Token);
        var stdoutDrain = ReadBoundedAsync(process.StandardOutput, MaxDiagnosticCharacters, drainCancellation.Token);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            drainCancellation.CancelAfter(DrainGrace);
            await Task.WhenAll(stdoutDrain, stderrTask).ConfigureAwait(false);
            return new ProcessResult(process.ExitCode, stderrTask.Result);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            using var shutdown = new CancellationTokenSource(ShutdownGrace);
            try { await process.WaitForExitAsync(shutdown.Token).ConfigureAwait(false); } catch { }
            drainCancellation.Cancel();
            try { await Task.WhenAll(stdoutDrain, stderrTask).WaitAsync(DrainGrace).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken cancellationToken)
    {
        var buffer = new char[1024];
        var output = new StringBuilder(Math.Min(limit, 4096));
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length < limit) output.Append(buffer, 0, Math.Min(read, limit - output.Length));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        return output.ToString();
    }
}

public enum LocalCliKind { WhisperCpp, Nemo }

public sealed class LocalCliProvider : ITranscriptionProvider
{
    private readonly ProviderSettings _settings;
    private readonly LocalCliKind _kind;
    private readonly IProcessExecutor _executor;
    private readonly string? _scratchDirectory;
    private int _resourceAdmission;
    private OwnedProcessResourceObservation? _resourceObservation;
    public OwnedProcessResourceObservation? ResourceObservation => Volatile.Read(ref _resourceObservation);

    public LocalCliProvider(LocalCliKind kind, ProviderSettings settings, IProcessExecutor? executor = null, string? scratchDirectory = null)
    {
        _kind = kind;
        _settings = settings;
        _executor = executor ?? new LocalProcessExecutor();
        _scratchDirectory = ValidateScratchDirectory(scratchDirectory);
        var id = kind == LocalCliKind.WhisperCpp ? "whisper.cpp" : "nemo-cli";
        Capabilities = new(id, kind == LocalCliKind.WhisperCpp ? "whisper.cpp" : "NVIDIA NeMo",
            ProviderDestination.Local, false, false, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "en" });
    }

    public ProviderCapabilities Capabilities { get; }

    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
    {
        if (!_settings.CollectOwnedProcessResources) return await TranscribeCoreAsync(request, null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _resourceAdmission, 1, 0) != 0)
            throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed, "The local provider is already active.");
        var capture = new ResourceSessionCapture(request.SessionId, "cli_child", TimeProvider.System);
        if (!OperatingSystem.IsWindows()) capture.MarkUnavailable("platform_unsupported");
        Volatile.Write(ref _resourceObservation, null);
        try { return await TranscribeCoreAsync(request, capture, cancellationToken).ConfigureAwait(false); }
        finally { Volatile.Write(ref _resourceObservation, capture.Freeze()); Volatile.Write(ref _resourceAdmission, 0); }
    }

    private async Task<TranscriptionResult> TranscribeCoreAsync(TranscriptionRequest request, ResourceSessionCapture? capture, CancellationToken cancellationToken)
    {
        ValidatePathsAndAudio(request);
        await ValidateHashAsync(cancellationToken).ConfigureAwait(false);
        var outputBase = Path.Combine(_scratchDirectory ?? Path.GetTempPath(), $"whisperdesk-{request.SessionId:N}-{Guid.NewGuid():N}");
        var outputPath = _kind == LocalCliKind.WhisperCpp ? outputBase + ".txt" : outputBase + ".txt";
        var arguments = BuildArguments(request, outputBase, outputPath);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var execution = await _executor.ExecuteAsync(new(_settings.ExecutablePath, arguments) { ResourceCapture = capture }, cancellationToken).ConfigureAwait(false);
            if (execution.ExitCode != 0)
                throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed,
                    $"Local provider exited with code {execution.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed, "Local provider produced no transcription output.");
            var text = await ReadTranscriptAsync(outputPath, cancellationToken).ConfigureAwait(false);
            return new(request.SessionId, text.Trim(), Capabilities.Id, stopwatch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            throw new TranscriptionException(TranscriptionErrorCode.Cancelled, "Local transcription was cancelled.");
        }
        finally
        {
            try { File.Delete(outputPath); } catch { }
        }
    }

    private static string? ValidateScratchDirectory(string? scratchDirectory)
    {
        if (scratchDirectory is null) return null;
        if (!Path.IsPathFullyQualified(scratchDirectory) || !Directory.Exists(scratchDirectory))
            throw new ArgumentException("The supplied scratch directory must be an existing absolute directory.", nameof(scratchDirectory));
        var full = Path.GetFullPath(scratchDirectory);
        if (!string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), scratchDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The supplied scratch directory must be canonical.", nameof(scratchDirectory));
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The supplied scratch directory cannot contain reparse points.", nameof(scratchDirectory));
        return full;
    }

    private static async Task<string> ReadTranscriptAsync(string path, CancellationToken cancellationToken)
    {
        const int maxCharacters = 8 * 1024 * 1024;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[4096];
        var text = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (text.Length + read > maxCharacters)
                throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed, "Local provider output exceeded the safe transcript limit.");
            text.Append(buffer, 0, read);
        }
        return text.ToString();
    }

    private IReadOnlyList<string> BuildArguments(TranscriptionRequest request, string outputBase, string outputPath)
    {
        if (_kind == LocalCliKind.WhisperCpp)
        {
            var args = new List<string> { "-m", _settings.ModelPath, "-f", request.AudioPath, "-l", request.Language, "-nt", "-np", "-otxt", "-of", outputBase };
            if (_settings.ThreadCount > 0) { args.Add("-t"); args.Add(_settings.ThreadCount.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            return args;
        }
        return new[] { "transcribe", request.AudioPath, "--model", _settings.ModelPath, "--language", request.Language,
            "--device", "cpu", "--format", "text", "--output", outputPath, "--no-warmup" };
    }

    private void ValidatePathsAndAudio(TranscriptionRequest request)
    {
        if (!Path.IsPathFullyQualified(request.AudioPath) || !Path.IsPathFullyQualified(_settings.ModelPath) || !Path.IsPathFullyQualified(_settings.ExecutablePath))
            throw new TranscriptionException(TranscriptionErrorCode.AudioInvalid, "Runtime, model, and audio paths must be absolute local paths.");
        if (!File.Exists(_settings.ExecutablePath))
            throw new TranscriptionException(TranscriptionErrorCode.RuntimeMissing, "The configured local runtime does not exist.");
        if (!File.Exists(_settings.ModelPath))
            throw new TranscriptionException(TranscriptionErrorCode.ModelMissing, "The configured local model does not exist.");
        WavValidator.ValidatePcm16Mono16Khz(request.AudioPath);
    }

    private async Task ValidateHashAsync(CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(_settings.ModelPath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!hash.Equals(_settings.ExpectedModelSha256, StringComparison.OrdinalIgnoreCase))
            throw new TranscriptionException(TranscriptionErrorCode.ModelHashMismatch, "The configured model failed SHA-256 validation.");
    }

}

internal static class WavValidator
{
    public static void ValidatePcm16Mono16Khz(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            if (new string(reader.ReadChars(4)) != "RIFF") Fail();
            var riffSize = reader.ReadUInt32();
            var riffEnd = 8L + riffSize;
            if (riffEnd != stream.Length || riffEnd < 12) Fail();
            if (new string(reader.ReadChars(4)) != "WAVE") Fail();
            bool validFormat = false, hasData = false;
            while (stream.Position + 8 <= riffEnd)
            {
                var id = new string(reader.ReadChars(4));
                var length = reader.ReadUInt32();
                if (length > riffEnd - stream.Position) Fail();
                var end = stream.Position + length;
                if (id == "fmt " && length >= 16)
                {
                    validFormat = reader.ReadUInt16() == 1 && reader.ReadUInt16() == 1 && reader.ReadUInt32() == 16000;
                    validFormat &= reader.ReadUInt32() == 32000;
                    validFormat &= reader.ReadUInt16() == 2;
                    validFormat &= reader.ReadUInt16() == 16;
                }
                else if (id == "data") hasData = length > 0 && length % 2 == 0;
                var paddedEnd = end + (length % 2);
                if (paddedEnd > riffEnd) Fail();
                stream.Position = paddedEnd;
            }
            if (!validFormat || !hasData || stream.Position != riffEnd) Fail();
        }
        catch (TranscriptionException) { throw; }
        catch (Exception) { throw new TranscriptionException(TranscriptionErrorCode.AudioInvalid, "Audio must be a readable PCM16 mono 16-kHz WAV file."); }
    }

    private static void Fail() => throw new TranscriptionException(TranscriptionErrorCode.AudioInvalid, "Audio must be PCM16 mono 16-kHz WAV.");
}
