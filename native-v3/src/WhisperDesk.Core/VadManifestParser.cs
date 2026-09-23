using System.Text.Json;

namespace WhisperDesk.Core;

internal static class VadManifestParser
{
    private static readonly string[] Required =
    [
        "host/WhisperDesk.VadHost.exe", "host/WhisperDesk.VadHost.dll", "host/WhisperDesk.VadHost.deps.json", "host/WhisperDesk.VadHost.runtimeconfig.json",
        "host/WhisperDesk.Vad.dll", "host/WhisperDesk.Vad.Protocol.dll", "host/Microsoft.ML.OnnxRuntime.dll", "host/System.Numerics.Tensors.dll",
        "host/hostfxr.dll", "host/hostpolicy.dll", "host/coreclr.dll", "host/clrjit.dll", "host/clrgc.dll", "host/clrgcexp.dll", "host/System.Private.CoreLib.dll",
        "native/onnxruntime.dll", "native/onnxruntime_providers_shared.dll", "native/msvcp140.dll", "native/msvcp140_1.dll", "native/vcruntime140.dll", "native/vcruntime140_1.dll",
        "model/silero-v6.2.1.onnx", "notices/DotNet-LICENSE.TXT", "notices/DotNet-THIRD-PARTY-NOTICES.TXT",
        "notices/ONNX-Runtime-LICENSE.txt", "notices/ONNX-Runtime-ThirdPartyNotices.txt", "notices/Silero-VAD-LICENSE.txt"
    ];

    internal static IReadOnlyList<VadRuntimeEntry> Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 1048576) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            ExactFields(root, "schemaVersion", "scope", "files");
            if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number || !root.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                root.GetProperty("scope").ValueKind != JsonValueKind.String || root.GetProperty("scope").GetString() != "development-stage; release admission and VC redistribution review pending") throw Invalid();
            var files = root.GetProperty("files");
            if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() is < 1 or > 512) throw Invalid();
            var entries = new List<VadRuntimeEntry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in files.EnumerateArray())
            {
                ExactFields(entry, "path", "bytes", "sha256");
                if (entry.GetProperty("path").ValueKind != JsonValueKind.String || entry.GetProperty("sha256").ValueKind != JsonValueKind.String ||
                    entry.GetProperty("bytes").ValueKind != JsonValueKind.Number || !entry.GetProperty("bytes").TryGetInt64(out var size) || size <= 0 || size > 536870912) throw Invalid();
                var path = entry.GetProperty("path").GetString()!;
                var hash = entry.GetProperty("sha256").GetString()!;
                if (!CanonicalEntry(path) || !names.Add(path) || hash.Length != 64 || !LowerHex(hash) || (total += size) > 536870912) throw Invalid();
                entries.Add(new(path, size, hash));
            }
            foreach (var name in Required) if (!names.Contains("Runtime/Vad/" + name)) throw Invalid();
            foreach (var entry in entries)
                if (!entry.RelativePath.StartsWith("Runtime/Vad/host/", StringComparison.Ordinal) && !Required.Contains(entry.RelativePath[12..], StringComparer.Ordinal)) throw Invalid();
            return entries.AsReadOnly();
        }
        catch (JsonException) { throw Invalid(); }
    }

    internal static bool LowerHex(string value) => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void ExactFields(JsonElement element, params string[] fields)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid();
        var remaining = new HashSet<string>(fields, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject()) if (!remaining.Remove(property.Name)) throw Invalid();
        if (remaining.Count != 0) throw Invalid();
    }

    internal static IOException Invalid() => new("VAD runtime approval rejected.");

    private static bool CanonicalEntry(string path)
    {
        if (path.Length > 4096 || !(path.StartsWith("Runtime/Vad/host/", StringComparison.Ordinal) || path.StartsWith("Runtime/Vad/native/", StringComparison.Ordinal) ||
            path.StartsWith("Runtime/Vad/model/", StringComparison.Ordinal) || path.StartsWith("Runtime/Vad/notices/", StringComparison.Ordinal))) return false;
        foreach (var part in path.Split('/'))
        {
            if (part.Length is < 1 or > 255 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < 32 || c > 126 || "<>:\"\\|?*".Contains(c))) return false;
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9')) return false;
        }
        return true;
    }
}
