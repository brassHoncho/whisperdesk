using System.Security.Cryptography;
using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure;

internal sealed class PayloadLease : IAsyncDisposable
{
    private readonly List<FileStream> _locks;
    private PayloadLease(List<FileStream> locks, string runnerHash, string coreHash) { _locks = locks; RunnerAssemblySha256 = runnerHash; CoreAssemblySha256 = coreHash; }
    internal string RunnerAssemblySha256 { get; }
    internal string CoreAssemblySha256 { get; }

    internal static async Task<PayloadLease> AcquireAsync(ValidatedPlan validated, CancellationToken cancellationToken)
    {
        var locks = new List<FileStream>();
        try
        {
            async Task LockAndVerify(string path, long expectedBytes, string expectedHash, string sizeCode, string hashCode)
            {
                PathSafety.RequireAbsoluteLocal(path, true, hashCode);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                locks.Add(stream); if (stream.Length != expectedBytes) throw new PlanValidationException(sizeCode);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
                if (hash != expectedHash) throw new PlanValidationException(hashCode); stream.Position = 0;
            }
            var p = validated.Plan;
            await LockAndVerify(p.Model.Path, p.Model.Bytes, p.Model.Sha256, "model_size_mismatch", "model_hash_mismatch");
            var manifestInfo = new FileInfo(p.Runtime.ManifestPath);
            await LockAndVerify(p.Runtime.ManifestPath, manifestInfo.Length, p.Runtime.ManifestSha256, "runtime_manifest_size_mismatch", "runtime_manifest_hash_mismatch");
            foreach (var file in validated.Manifest.Files)
            {
                var full = Path.GetFullPath(Path.Combine(p.Runtime.Root, file.Path.Replace('/', Path.DirectorySeparatorChar)));
                if (!PathSafety.IsWithin(full, p.Runtime.Root)) throw new PlanValidationException("runtime_path_invalid");
                await LockAndVerify(full, file.Bytes, file.Sha256, "runtime_file_size_mismatch", "runtime_file_hash_mismatch");
            }
            var runner = typeof(PayloadLease).Assembly.Location; var core = typeof(ITranscriptionProvider).Assembly.Location;
            return new(locks, await HashFileAsync(runner, cancellationToken), await HashFileAsync(core, cancellationToken));
        }
        catch { foreach (var stream in locks) await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }
    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    { await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan); return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant(); }
    public async ValueTask DisposeAsync() { foreach (var stream in _locks) await stream.DisposeAsync().ConfigureAwait(false); _locks.Clear(); }
}

internal sealed class CorpusInput : IAsyncDisposable
{
    private readonly FileStream _hashLock;
    private CorpusInput(string path, CanonicalWav wav, FileStream hashLock, long totalSamples) { Path = path; Wav = wav; _hashLock = hashLock; TotalSamples = totalSamples; }
    internal string Path { get; }
    internal CanonicalWav Wav { get; }
    internal long TotalSamples { get; }

    internal static async Task<CorpusInput> OpenAsync(ValidatedPlan plan, CorpusRecord record, CancellationToken cancellationToken)
    {
        var root = System.IO.Path.GetDirectoryName(plan.Plan.Corpus.Path)!; var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, record.AudioPath));
        if (!PathSafety.IsWithin(path, root)) throw new PlanValidationException("audio_path_invalid");
        PathSafety.RequireAbsoluteLocal(path, true, "audio_path_invalid");
        FileStream? locked = null; CanonicalWav? wav = null;
        try
        {
            locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(locked, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            if (hash != record.Sha256) throw new PlanValidationException("audio_hash_mismatch"); locked.Position = 0;
            wav = CanonicalWav.Open(path); return new(path, wav, locked, wav.TotalSamples);
        }
        catch { if (wav is not null) await wav.DisposeAsync(); if (locked is not null) await locked.DisposeAsync(); throw; }
    }
    internal static async Task<CorpusInput> OpenAbsoluteAsync(string path, string expectedHash, CancellationToken cancellationToken)
    {
        PathSafety.RequireAbsoluteLocal(path, true, "audio_path_invalid"); FileStream? locked = null; CanonicalWav? wav = null;
        try
        {
            locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(locked, cancellationToken).ConfigureAwait(false)).ToLowerInvariant(); if (hash != expectedHash) throw new PlanValidationException("audio_hash_mismatch"); locked.Position = 0;
            wav = CanonicalWav.Open(path); return new(path, wav, locked, wav.TotalSamples);
        }
        catch { if (wav is not null) await wav.DisposeAsync(); if (locked is not null) await locked.DisposeAsync(); throw; }
    }
    public async ValueTask DisposeAsync() { await Wav.DisposeAsync(); await _hashLock.DisposeAsync(); }
}
