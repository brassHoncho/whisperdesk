namespace WhisperDesk.Core;

public static class ModelDiscovery
{
    /// <summary>Fixed known locations only; no directory enumeration or recursive search.</summary>
    public static IReadOnlyList<string> CandidatePaths(string managedModels, string defaultModels,
        string appDirectory, string fileName, string? selectedFile = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var managed = Path.GetFullPath(Path.Combine(managedModels, fileName));
        var candidates = new[]
        {
            selectedFile,
            Path.Combine(defaultModels, fileName),
            Path.Combine(appDirectory, "..", "preview-data", "Models", fileName)
        };
        return candidates.Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(static path => Path.GetFullPath(path!))
            .Where(path => !comparison.Equals(path, managed))
            .Distinct(comparison).ToArray();
    }

    public static async Task<string?> FindVerifiedAsync(ModelDescriptor descriptor,
        IReadOnlyList<string> candidates, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count > 16) throw new ArgumentException("Model discovery accepts only a bounded list of explicit files.", nameof(candidates));
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await ModelDownloadService.VerifyExistingFileAsync(descriptor, candidate, token).ConfigureAwait(false))
                    return candidate;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ModelDownloadException)
            {
                // An inaccessible or unsupported known location does not prevent using the picker.
            }
        }
        return null;
    }
}
