using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

[assembly: InternalsVisibleTo("WhisperDesk.Core.Tests")]

namespace WhisperDesk.Core;

public sealed partial class ModelDownloadService : IDisposable
{
    private const int BufferSize = 64 * 1024;
    private const int MaximumRedirects = 5;
    private const int PartialStateVersion = 1;
    private static readonly HashSet<string> ReservedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    private readonly AppPaths _paths;
    private readonly HttpClient _http;

    public ModelDownloadService(AppPaths paths)
        : this(paths, new SocketsHttpHandler { AllowAutoRedirect = false })
    {
    }

    internal ModelDownloadService(AppPaths paths, HttpMessageHandler handler)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _http = new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), disposeHandler: true);
    }

    public async Task<string> DownloadAsync(
        ModelDescriptor descriptor,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await DownloadCoreAsync(descriptor, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelDownloadException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(ModelDownloadError.Storage, "The local model store could not complete the requested operation.");
        }
    }

    private async Task<string> DownloadCoreAsync(
        ModelDescriptor descriptor,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ValidateDescriptor(descriptor);
        var locations = PrepareLocations(descriptor, createModelsDirectory: true);
        await using var ownershipLock = AcquireOwnershipLock(locations.LockPath);

        var existing = await GetLocalStatusCoreAsync(descriptor, locations, cancellationToken).ConfigureAwait(false);
        if (existing.State == ModelLocalState.Ready) return locations.FinalPath;
        if (existing.State == ModelLocalState.Conflict)
            throw new ModelDownloadException(ModelDownloadError.ExistingArtifactConflict, "A different file already exists at the model destination and requires user resolution.");

        var resumeOffset = await PrepareOwnedPartialAsync(descriptor, locations, cancellationToken).ConfigureAwait(false);
        if (resumeOffset < descriptor.ExpectedSize)
            await DownloadToPartialAsync(descriptor, locations.PartialPath, resumeOffset, progress, cancellationToken).ConfigureAwait(false);

        progress?.Report(new(ModelDownloadStage.Verifying, descriptor.ExpectedSize, descriptor.ExpectedSize));
        cancellationToken.ThrowIfCancellationRequested();
        var verified = await VerifyFileAsync(locations.PartialPath, descriptor, cancellationToken).ConfigureAwait(false);
        if (!verified)
        {
            DeleteOwnedPartial(locations);
            throw new ModelDownloadException(ModelDownloadError.ChecksumMismatch, "Model verification failed. The owned partial was removed so a retry starts cleanly.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        RejectReparsePoint(locations.FinalPath);
        if (PathExists(locations.FinalPath))
            throw new ModelDownloadException(ModelDownloadError.PublishConflict, "The verified model could not be published because the destination now exists.");
        try
        {
            File.Move(locations.PartialPath, locations.FinalPath, overwrite: false);
        }
        catch (IOException error)
        {
            throw new ModelDownloadException(ModelDownloadError.PublishConflict, "The verified model could not be published because the destination changed.", error);
        }

        File.Delete(locations.StatePath);
        progress?.Report(new(ModelDownloadStage.Ready, descriptor.ExpectedSize, descriptor.ExpectedSize));
        return locations.FinalPath;
    }

    public async Task<ModelLocalStatus> GetLocalStatusAsync(ModelDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        try
        {
            ValidateDescriptor(descriptor);
            var locations = PrepareLocations(descriptor, createModelsDirectory: false);
            return await GetLocalStatusCoreAsync(descriptor, locations, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelDownloadException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(ModelDownloadError.Storage, "The local model store could not complete the requested operation.");
        }
    }

    private async Task<ModelLocalStatus> GetLocalStatusCoreAsync(
        ModelDescriptor descriptor,
        ModelLocations locations,
        CancellationToken cancellationToken)
    {
        RejectReparsePoint(locations.FinalPath);
        if (!PathExists(locations.FinalPath)) return new(ModelLocalState.Missing, locations.FinalPath);
        if (!File.Exists(locations.FinalPath)) return new(ModelLocalState.Conflict, locations.FinalPath);
        return new(await VerifyFileAsync(locations.FinalPath, descriptor, cancellationToken).ConfigureAwait(false)
            ? ModelLocalState.Ready
            : ModelLocalState.Conflict, locations.FinalPath);
    }

    private async Task<long> PrepareOwnedPartialAsync(
        ModelDescriptor descriptor,
        ModelLocations locations,
        CancellationToken cancellationToken)
    {
        RejectReparsePoint(locations.PartialPath);
        RejectReparsePoint(locations.StatePath);
        var partialExists = PathExists(locations.PartialPath);
        var stateExists = PathExists(locations.StatePath);
        if (partialExists != stateExists || (partialExists && (!File.Exists(locations.PartialPath) || !File.Exists(locations.StatePath))))
            throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "Existing partial download state cannot be safely claimed.");

        var expectedState = PartialState.From(descriptor);
        if (!partialExists)
        {
            try
            {
                await WriteNewStateAsync(locations.StatePath, expectedState, cancellationToken).ConfigureAwait(false);
                await using var created = new FileStream(locations.PartialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
                await created.FlushAsync(cancellationToken).ConfigureAwait(false);
                created.Flush(flushToDisk: true);
                return 0;
            }
            catch
            {
                if (!PathExists(locations.PartialPath)) TryDelete(locations.StatePath);
                throw;
            }
        }

        PartialState? actualState;
        try
        {
            await using var stateFile = new FileStream(locations.StatePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            actualState = await JsonSerializer.DeserializeAsync<PartialState>(stateFile, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "Existing partial download ownership state is invalid.", error);
        }

        if (actualState != expectedState)
            throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "Existing partial download belongs to a different artifact identity.");
        var length = new FileInfo(locations.PartialPath).Length;
        if (length > descriptor.ExpectedSize)
            throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "Existing owned partial is larger than the expected artifact.");
        return length;
    }

    private async Task DownloadToPartialAsync(
        ModelDescriptor descriptor,
        string partialPath,
        long resumeOffset,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await SendWithRedirectsAsync(descriptor.DownloadUri, resumeOffset, cancellationToken).ConfigureAwait(false);
        long writeOffset;
        if (resumeOffset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
        {
            ValidatePartialResponse(response, resumeOffset, descriptor.ExpectedSize);
            writeOffset = resumeOffset;
        }
        else if (response.StatusCode == HttpStatusCode.OK)
        {
            ValidateContentLength(response, descriptor.ExpectedSize);
            writeOffset = 0;
        }
        else if (response.IsSuccessStatusCode)
        {
            throw new ModelDownloadException(ModelDownloadError.InvalidRange, "The model host returned an unexpected successful range response.");
        }
        else
        {
            throw new ModelDownloadException(ModelDownloadError.HttpStatus, $"The model host returned HTTP {(int)response.StatusCode} during download.");
        }

        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(partialPath, FileMode.Open, FileAccess.Write, FileShare.None, BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (writeOffset == 0) output.SetLength(0);
            else if (output.Length != writeOffset)
                throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "The owned partial changed while download ownership was held.");
            output.Position = writeOffset;
            var buffer = new byte[BufferSize];
            var written = writeOffset;
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (written > descriptor.ExpectedSize - read)
                    throw new ModelDownloadException(ModelDownloadError.LengthMismatch, "The model host sent more bytes than the pinned artifact size.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                written += read;
                progress?.Report(new(ModelDownloadStage.Downloading, written, descriptor.ExpectedSize));
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
            if (written != descriptor.ExpectedSize)
                throw new ModelDownloadException(ModelDownloadError.LengthMismatch, "The model download ended before the pinned artifact size was reached.");
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelDownloadException) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new ModelDownloadException(ModelDownloadError.Transport, "The model download was interrupted during transfer.");
        }
    }

    private async Task<HttpResponseMessage> SendWithRedirectsAsync(Uri initialUri, long resumeOffset, CancellationToken cancellationToken)
    {
        var current = initialUri;
        var recipients = DownloadRecipientPolicy.FromOriginal(initialUri);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var redirects = 0; ; redirects++)
        {
            if (!visited.Add(current.AbsoluteUri) || redirects > MaximumRedirects)
                throw new ModelDownloadException(ModelDownloadError.RedirectPolicy, "The model host exceeded the safe redirect policy.");
            if (!recipients.Allows(current))
                throw new ModelDownloadException(ModelDownloadError.RedirectPolicy, "The model host redirected outside the disclosed recipient policy.");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (resumeOffset > 0) request.Headers.Range = new RangeHeaderValue(resumeOffset, null);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                throw new ModelDownloadException(ModelDownloadError.Transport, "The model host could not be reached during download.");
            }

            if (!IsRedirect(response.StatusCode)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null)
                throw new ModelDownloadException(ModelDownloadError.RedirectPolicy, "The model host returned a redirect without a destination.");
            Uri next;
            try { next = location.IsAbsoluteUri ? location : new Uri(current, location); }
            catch (UriFormatException error)
            {
                throw new ModelDownloadException(ModelDownloadError.RedirectPolicy, "The model host returned an invalid redirect destination.", error);
            }
            current = next;
        }
    }

    private static void ValidatePartialResponse(HttpResponseMessage response, long resumeOffset, long expectedSize)
    {
        var range = response.Content.Headers.ContentRange;
        if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || !range.HasRange || !range.HasLength ||
            range.From != resumeOffset || range.To != expectedSize - 1 || range.Length != expectedSize)
            throw new ModelDownloadException(ModelDownloadError.InvalidRange, "The model host returned a malformed resume range.");
        ValidateContentLength(response, expectedSize - resumeOffset);
    }

    private static void ValidateContentLength(HttpResponseMessage response, long expectedLength)
    {
        if (response.Content.Headers.ContentLength is long actual && actual != expectedLength)
            throw new ModelDownloadException(ModelDownloadError.LengthMismatch, "The model host returned a body length that does not match the pinned artifact.");
    }

    private static async Task<bool> VerifyFileAsync(string path, ModelDescriptor descriptor, CancellationToken cancellationToken)
    {
        RejectReparsePoint(path);
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != descriptor.ExpectedSize) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
        return hash.Equals(descriptor.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private ModelLocations PrepareLocations(ModelDescriptor descriptor, bool createModelsDirectory)
    {
        var root = Path.GetFullPath(_paths.Root);
        var models = Path.GetFullPath(_paths.Models);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!models.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            throw new ModelDownloadException(ModelDownloadError.UnsafePath, "The model store is outside the application data root.");

        RejectReparsePoint(root);
        RejectReparsePoint(models);
        if (createModelsDirectory)
        {
            Directory.CreateDirectory(root);
            RejectReparsePoint(root);
            Directory.CreateDirectory(models);
            RejectReparsePoint(models);
        }

        var finalPath = EnsureInside(models, Path.Combine(models, descriptor.FileName));
        var identity = $"{descriptor.Sha256.ToLowerInvariant()}.{descriptor.ExpectedSize}";
        var partialPath = EnsureInside(models, Path.Combine(models, $"{descriptor.FileName}.{identity}.part"));
        return new(finalPath, partialPath, partialPath + ".state.json", finalPath + ".download.lock");
    }

    private static FileStream AcquireOwnershipLock(string lockPath)
    {
        RejectReparsePoint(lockPath);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
        }
        catch (IOException error)
        {
            throw new ModelDownloadException(ModelDownloadError.DownloadInProgress, "Another process owns this model download.", error);
        }
    }

    private static async Task WriteNewStateAsync(string path, PartialState state, CancellationToken cancellationToken)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            await JsonSerializer.SerializeAsync(file, state, cancellationToken: cancellationToken).ConfigureAwait(false);
            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(ModelDownloadError.PartialStateConflict, "New partial download ownership state could not be created exclusively.", error);
        }
    }

    private static void DeleteOwnedPartial(ModelLocations locations)
    {
        RejectReparsePoint(locations.PartialPath);
        RejectReparsePoint(locations.StatePath);
        File.Delete(locations.PartialPath);
        File.Delete(locations.StatePath);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    private static string EnsureInside(string directory, string candidate)
    {
        var fullDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullCandidate = Path.GetFullPath(candidate);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullCandidate.StartsWith(fullDirectory + Path.DirectorySeparatorChar, comparison))
            throw new ModelDownloadException(ModelDownloadError.UnsafePath, "A model path escaped the model store.");
        return fullCandidate;
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new ModelDownloadException(ModelDownloadError.UnsafePath, "A model-store path is a reparse point and was refused.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
        HttpStatusCode.RedirectMethod or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static void ValidateDescriptor(ModelDescriptor? descriptor)
    {
        if (descriptor is null || !IsStableId(descriptor.Id) || string.IsNullOrWhiteSpace(descriptor.DisplayName) ||
            !IsSafeHttpsUri(descriptor.DownloadUri) || !IsSafeHttpsUri(descriptor.ModelCardUri) || !IsSafeHttpsUri(descriptor.LicenseUri) ||
            !IsSafeFileName(descriptor.FileName) || descriptor.ExpectedSize <= 0 || descriptor.ExpectedSize > ModelCatalog.MaximumSupportedModelBytes ||
            !IsSha256Hex(descriptor.Sha256))
        {
            throw new ModelDownloadException(ModelDownloadError.InvalidDescriptor, "The model descriptor is invalid.");
        }
    }

    private static bool IsSafeHttpsUri(Uri? uri) => uri is { IsAbsoluteUri: true } &&
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsStableId(string? id) => id is { Length: >= 1 and <= 128 } && IsLowerAsciiLetterOrDigit(id[0]) &&
        id.All(character => IsLowerAsciiLetterOrDigit(character) || character is '.' or '-');

    private static bool IsLowerAsciiLetterOrDigit(char character) => character is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsSha256Hex(string? hash) => hash is { Length: 64 } && hash.All(character =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." || fileName.EndsWith(' ') || fileName.EndsWith('.') ||
            fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':') || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        return !ReservedFileNames.Contains(fileName.Split('.')[0]);
    }

    public void Dispose() => _http.Dispose();

    private sealed record DownloadRecipientPolicy(string OriginalHost, bool AllowsHuggingFaceFamilies)
    {
        private static readonly string[] HuggingFaceFamilies = ["huggingface.co", "hf.co"];

        public static DownloadRecipientPolicy FromOriginal(Uri original)
        {
            var host = NormalizeDnsHost(original);
            return new(host, IsHuggingFaceFamily(host));
        }

        public bool Allows(Uri recipient)
        {
            if (!IsSafeHttpsUri(recipient) || recipient.Port != 443) return false;
            var host = NormalizeDnsHost(recipient);
            if (host.Length == 0 || IPAddress.TryParse(host, out _)) return false;
            return AllowsHuggingFaceFamilies ? IsHuggingFaceFamily(host) : host.Equals(OriginalHost, StringComparison.Ordinal);
        }

        private static bool IsHuggingFaceFamily(string host) => HuggingFaceFamilies.Any(family =>
            host.Equals(family, StringComparison.Ordinal) || host.EndsWith('.' + family, StringComparison.Ordinal));

        private static string NormalizeDnsHost(Uri uri)
        {
            try { return uri.IdnHost.TrimEnd('.').ToLowerInvariant(); }
            catch (UriFormatException) { return string.Empty; }
        }
    }

    private sealed record ModelLocations(string FinalPath, string PartialPath, string StatePath, string LockPath);

    private sealed record PartialState(int Version, string Id, string DownloadUri, string FileName, long ExpectedSize, string Sha256)
    {
        public static PartialState From(ModelDescriptor descriptor) => new(
            PartialStateVersion,
            descriptor.Id,
            descriptor.DownloadUri.AbsoluteUri,
            descriptor.FileName,
            descriptor.ExpectedSize,
            descriptor.Sha256.ToLowerInvariant());
    }
}
