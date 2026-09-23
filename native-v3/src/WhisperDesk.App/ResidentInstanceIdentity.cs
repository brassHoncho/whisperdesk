using System.Security.Cryptography;
using System.Text;

namespace WhisperDesk_App;

/// <summary>
/// Resolves launch ownership before constructing a store or a window. The key
/// identifies data, not a runtime profile: two profiles must not own one store.
/// This performs bounded ancestor metadata reads, but never creates directories.
/// </summary>
public sealed record ResidentInstanceIdentity(
    bool Accepted,
    bool IsSmoke,
    string? DataRoot,
    string? InstanceKey,
    string? Error)
{
    public static ResidentInstanceIdentity Resolve(
        string[] fullCommandLine,
        bool vadCapable,
        bool insertionCapable,
        string defaultRoot)
    {
        ArgumentNullException.ThrowIfNull(fullCommandLine);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultRoot);
        var isSmoke = fullCommandLine.Any(value => value is "--smoke-wav" or "--smoke-result");
        ResidentInstanceIdentity Reject(string? error) =>
            new(false, isSmoke, null, null, error ?? "The requested launch is unavailable.");

        var insertion = InsertionPreviewLaunch.Parse(fullCommandLine, insertionCapable, defaultRoot);
        if (!insertion.Accepted) return Reject(insertion.Error);
        var vad = RecorderVadAppFlow.ValidateLaunch(fullCommandLine, vadCapable, defaultRoot);
        if (!vad.Accepted) return Reject(vad.Error);

        var roots = fullCommandLine.Select((value, index) => (value, index))
            .Where(item => item.value == "--data-root").ToArray();
        if (roots.Length > 1) return Reject("Specify --data-root at most once.");
        string? suppliedRoot = null;
        if (roots.Length == 1)
        {
            var valueIndex = roots[0].index + 1;
            if (valueIndex >= fullCommandLine.Length ||
                string.IsNullOrWhiteSpace(fullCommandLine[valueIndex]) ||
                fullCommandLine[valueIndex].StartsWith("--", StringComparison.Ordinal))
                return Reject("Provide a folder after --data-root.");
            suppliedRoot = fullCommandLine[valueIndex];
        }

        // Inspect the spelling before GetFullPath/SmokeOptions can erase Win32
        // trailing-dot/space aliases. Ordinary dot navigation remains supported.
        var rawRoot = suppliedRoot ?? defaultRoot;
        if (rawRoot.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            rawRoot.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            rawRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is not ("." or "..") && (part.EndsWith('.') || part.EndsWith(' '))))
            return Reject("Choose a data folder without device syntax or trailing dots or spaces.");

        if (isSmoke)
        {
            // Keep the established parser's path and result-overwrite checks.
            // The caller can still write its bounded failure receipt for an
            // invalid smoke launch, but must never execute the smoke runner.
            var smoke = SmokeOptions.Parse(fullCommandLine);
            if (!smoke.IsSmoke || smoke.Options is null)
                return Reject(smoke.Error ?? "Provide --smoke-wav and --smoke-result for smoke mode.");
            suppliedRoot = smoke.Options.DataRoot;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                vad.EngineeringPreview ? vad.DataRoot! : insertion.Enabled ? insertion.DataRoot! : suppliedRoot ?? defaultRoot));
            // Win32 strips trailing dots/spaces from ordinary path components.
            // Reject such aliases rather than assigning a different key to the
            // same directory. Device syntax has different normalization rules.
            if (root.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                root.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part.EndsWith('.') || part.EndsWith(' ')))
                return Reject("Choose a data folder without device syntax or trailing dots or spaces.");

            for (var cursor = new DirectoryInfo(root); cursor is not null; cursor = cursor.Parent)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(cursor.FullName); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return Reject("The data folder cannot use directory links for resident ownership.");
                if ((attributes & FileAttributes.Directory) == 0)
                    return Reject("Choose a directory for local data.");
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
            return new(true, isSmoke, root, hash, null);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return Reject("The data folder could not be resolved for resident ownership.");
        }
    }
}
