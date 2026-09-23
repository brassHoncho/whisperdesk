namespace WhisperDesk_App;

public sealed record InsertionPreviewLaunchResult(bool Accepted, bool Enabled, string? DataRoot, string? Error);

public static class InsertionPreviewLaunch
{
    public static InsertionPreviewLaunchResult Parse(string[] args, bool capable, string defaultRoot)
    {
        var count = args.Count(value => value == "--insertion-engineering-preview");
        if (count == 0) return new(true, false, null, null);
        if (count != 1 || !capable) return Reject("This launch requires one insertion preview flag and an engineering preview build.");
        if (args.Any(value => value is "--vad-engineering-preview" or "--smoke-wav" or "--smoke-result"))
            return Reject("Controlled insertion cannot be combined with other engineering or smoke modes.");
        var roots = args.Select((value, index) => (value, index)).Where(item => item.value == "--data-root").ToArray();
        if (roots.Length != 1 || roots[0].index + 1 >= args.Length) return Reject("Choose one absolute, isolated preview data root.");
        var raw = args[roots[0].index + 1];
        try
        {
            if (!Path.IsPathFullyQualified(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal)) return Reject("Choose a local absolute preview data root.");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            var normal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultRoot));
            if (root != Path.TrimEndingDirectorySeparator(raw) ||
                string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(root, normal, StringComparison.OrdinalIgnoreCase) ||
                root.StartsWith(normal + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                normal.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Reject("Choose an isolated data root outside the normal WhisperDesk data folder.");
            for (var cursor = new DirectoryInfo(root); cursor is not null; cursor = cursor.Parent)
                if (cursor.Exists && (cursor.Attributes & FileAttributes.ReparsePoint) != 0) return Reject("The preview data root cannot use directory links.");
            return new(true, true, root, null);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        { return Reject("The isolated preview data root is unavailable."); }
    }
    private static InsertionPreviewLaunchResult Reject(string error) => new(false, false, null, error);
}
