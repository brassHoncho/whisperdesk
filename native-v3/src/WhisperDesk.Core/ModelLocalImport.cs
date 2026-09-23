using System.Security.Cryptography;

namespace WhisperDesk.Core;

public enum ModelImportStage { CheckingSource, Copying, CheckingCopy, Ready }
public sealed record ModelImportProgress(ModelImportStage Stage, long Bytes, long TotalBytes);

public sealed partial class ModelDownloadService
{
    /// <summary>Checks one explicit file. A positive discovery result must be checked again during import.</summary>
    public static async Task<bool> VerifyExistingFileAsync(ModelDescriptor descriptor, string sourcePath,
        CancellationToken cancellationToken = default)
    {
        ValidateDescriptor(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        var source = Path.GetFullPath(sourcePath);
        RejectReparsePoint(source);
        try
        {
            await using var file = OpenSource(source);
            return await VerifySourceAsync(file, descriptor, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Publishes a verified local copy without changing the source or resumable download state.</summary>
    public async Task<string> ImportAsync(ModelDescriptor descriptor, string sourcePath,
        IProgress<ModelImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string? ownedTemporary = null;
        try
        {
            ValidateDescriptor(descriptor);
            cancellationToken.ThrowIfCancellationRequested();
            var locations = PrepareLocations(descriptor, createModelsDirectory: true);
            await using var ownership = AcquireOwnershipLock(locations.LockPath);
            var existing = await GetLocalStatusCoreAsync(descriptor, locations, cancellationToken).ConfigureAwait(false);
            if (existing.State == ModelLocalState.Ready) return locations.FinalPath;
            if (existing.State == ModelLocalState.Conflict)
                throw new ModelDownloadException(ModelDownloadError.ExistingArtifactConflict,
                    "A different file already exists in this app's model folder. It was kept unchanged.");

            var source = Path.GetFullPath(sourcePath);
            RejectReparsePoint(source);
            await using var input = OpenSource(source);
            progress?.Report(new(ModelImportStage.CheckingSource, 0, descriptor.ExpectedSize));
            if (input.Length != descriptor.ExpectedSize)
                throw new ModelDownloadException(ModelDownloadError.LengthMismatch,
                    "This file is not the supported speech model: its size does not match.");
            if (!await VerifySourceAsync(input, descriptor, cancellationToken).ConfigureAwait(false))
                throw new ModelDownloadException(ModelDownloadError.ChecksumMismatch,
                    "This file did not pass speech model verification. The original file was kept unchanged.");
            input.Position = 0;
            cancellationToken.ThrowIfCancellationRequested();
            var temporary = locations.FinalPath + ".import-" + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                // Claim cleanup ownership only after exclusive creation succeeds.
                ownedTemporary = temporary;
                var buffer = new byte[BufferSize];
                long copied = 0;
                progress?.Report(new(ModelImportStage.Copying, copied, descriptor.ExpectedSize));
                while (copied < descriptor.ExpectedSize)
                {
                    var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length,
                        descriptor.ExpectedSize - copied)), cancellationToken).ConfigureAwait(false);
                    if (count == 0) throw new ModelDownloadException(ModelDownloadError.LengthMismatch, "The source file changed while it was being copied.");
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    copied += count;
                    progress?.Report(new(ModelImportStage.Copying, copied, descriptor.ExpectedSize));
                }
                if (input.Length != descriptor.ExpectedSize)
                    throw new ModelDownloadException(ModelDownloadError.LengthMismatch, "The source file changed while it was being copied.");
                progress?.Report(new(ModelImportStage.CheckingCopy, copied, descriptor.ExpectedSize));
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                output.Position = 0;
                if (!await VerifySourceAsync(output, descriptor, cancellationToken).ConfigureAwait(false))
                    throw new ModelDownloadException(ModelDownloadError.ChecksumMismatch, "The local copy failed verification. The original file was kept unchanged.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            RejectReparsePoint(locations.FinalPath);
            try { File.Move(ownedTemporary, locations.FinalPath, overwrite: false); }
            catch (IOException error)
            {
                throw new ModelDownloadException(ModelDownloadError.PublishConflict,
                    "Another file appeared in the model folder. It was kept unchanged.", error);
            }
            ownedTemporary = null;
            progress?.Report(new(ModelImportStage.Ready, descriptor.ExpectedSize, descriptor.ExpectedSize));
            return locations.FinalPath;
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelDownloadException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(ModelDownloadError.Storage,
                "The existing model could not be copied. Check access to the file and free disk space.", error);
        }
        finally { if (ownedTemporary is not null) TryDelete(ownedTemporary); }
    }

    private static FileStream OpenSource(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<bool> VerifySourceAsync(FileStream file, ModelDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Length != descriptor.ExpectedSize) return false;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        return hash.Equals(descriptor.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
