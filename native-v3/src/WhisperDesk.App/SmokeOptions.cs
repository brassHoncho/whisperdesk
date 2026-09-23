namespace WhisperDesk_App;

internal sealed record SmokeOptions(string Wav, string Result, string DataRoot)
{
    public static SmokeParseResult Parse(string[] args)
    {
        try { return ParseCore(args); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var index = Array.IndexOf(args, "--smoke-result"); var raw = index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
            string? safe = null;
            try { if (raw is not null && Path.IsPathFullyQualified(raw)) safe = Path.GetFullPath(raw); } catch { }
            return new(Array.IndexOf(args, "--smoke-wav") >= 0, null, $"Invalid smoke path: {ex.Message}", safe);
        }
    }

    private static SmokeParseResult ParseCore(string[] args)
    {
        string? Value(string key) { var i = Array.IndexOf(args, key); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var wav = Value("--smoke-wav"); if (wav is null) return new(false, null, null, null);
        var result = Value("--smoke-result"); var root = Value("--data-root");
        string? safeResult = result is not null && Path.IsPathFullyQualified(result) ? Path.GetFullPath(result) : null;
        string? error = result is null ? "--smoke-result is required with --smoke-wav." : root is null ? "--data-root is required for smoke mode." : null;
        if (error is null && (!Path.IsPathFullyQualified(wav) || !Path.IsPathFullyQualified(result!) || !Path.IsPathFullyQualified(root!))) error = "Smoke paths must be absolute.";
        if (error is null)
        {
            var fullWav = Path.GetFullPath(wav); var fullResult = Path.GetFullPath(result!); var fullRoot = Path.GetFullPath(root!);
            if (string.Equals(fullWav, fullResult, StringComparison.OrdinalIgnoreCase)) { error = "Smoke result must not overwrite the input WAV."; safeResult = null; }
            else if (File.Exists(fullResult)) error = "Smoke result path already exists; refusing to overwrite it.";
            else return new(true, new(fullWav, fullResult, fullRoot), null, fullResult);
        }
        return new(true, null, error, safeResult);
    }
}

internal sealed record SmokeParseResult(bool IsSmoke, SmokeOptions? Options, string? Error, string? SafeResultPath);
