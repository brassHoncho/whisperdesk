namespace WhisperDesk.Core;

internal static class VadNativePath
{
    private const string ExtendedPrefix = @"\\?\";
    private const int MaximumComponentCharacters = 255;
    private const int MaximumExtendedBufferCharacters = 32767;

    internal static string ForIo(string canonicalPath)
    {
        if (string.IsNullOrWhiteSpace(canonicalPath) ||
            canonicalPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            canonicalPath.Contains('/') ||
            !Path.IsPathFullyQualified(canonicalPath) ||
            canonicalPath.Length < 3 ||
            !char.IsAsciiLetter(canonicalPath[0]) ||
            canonicalPath[1] != ':' ||
            canonicalPath[2] != '\\' ||
            canonicalPath.AsSpan(2).Contains(':'))
            throw Rejected();

        string full;
        try { full = Path.GetFullPath(canonicalPath); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Rejected(exception);
        }
        if (!string.Equals(full, canonicalPath, StringComparison.Ordinal)) throw Rejected();

        if (canonicalPath.Length > 3)
        {
            foreach (var component in canonicalPath[3..].Split('\\'))
            {
                if (component.Length is 0 or > MaximumComponentCharacters ||
                    component is "." or ".." ||
                    component.EndsWith('.') ||
                    component.EndsWith(' ') ||
                    IsReservedDeviceAlias(component))
                    throw Rejected();
            }
        }

        var native = ExtendedPrefix + canonicalPath;
        if (native.Length + 1 > MaximumExtendedBufferCharacters) throw Rejected();
        return native;
    }

    private static bool IsReservedDeviceAlias(string component)
    {
        var dot = component.IndexOf('.');
        var stem = dot < 0 ? component : component[..dot];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)) return true;
        if (stem.Length != 4 ||
            !(stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))) return false;
        return stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    private static IOException Rejected(Exception? inner = null) => new("VAD native path rejected.", inner);
}
