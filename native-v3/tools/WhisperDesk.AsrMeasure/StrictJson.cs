using System.Text;
using System.Text.Json;

namespace WhisperDesk.AsrMeasure;

internal static class StrictJson
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static JsonDocument Parse(ReadOnlySpan<byte> bytes, int maxDepth, string reason)
    {
        try
        {
            if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = maxDepth });
            var objects = new Stack<HashSet<string>>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject) objects.Push(new(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) objects.Pop();
                else if (reader.TokenType == JsonTokenType.PropertyName && (objects.Count == 0 || !objects.Peek().Add(reader.GetString()!))) throw new PlanValidationException(reason);
            }
            return JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = maxDepth });
        }
        catch (PlanValidationException) { throw; }
        catch (JsonException) { throw new PlanValidationException(reason); }
    }
    internal static string DecodeUtf8(ReadOnlySpan<byte> bytes, string reason)
    {
        try
        {
            if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException) { throw new PlanValidationException(reason); }
    }
    internal static void RequireObject(JsonElement e, string reason) { if (e.ValueKind != JsonValueKind.Object) Fail(reason); }
    internal static void ExactKeys(JsonElement e, string reason, params string[] keys) { var expected = new HashSet<string>(keys, StringComparer.Ordinal); var actual = e.EnumerateObject().Select(x => x.Name).ToArray(); if (actual.Length != expected.Count || actual.Any(x => !expected.Contains(x))) Fail(reason); }
    internal static string String(JsonElement e, string name, string reason) { if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) Fail(reason); return v.GetString()!; }
    internal static int Int32(JsonElement e, string name, int min, int max, string reason) { if (!e.TryGetProperty(name, out var v)) Fail(reason); return checked((int)Int64(v, min, max, reason)); }
    internal static long Int64(JsonElement e, string name, long min, long max, string reason) { if (!e.TryGetProperty(name, out var v)) Fail(reason); return Int64(v, min, max, reason); }
    internal static long Int64(JsonElement v, long min, long max, string reason) { long result = 0; if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out result) || result < min || result > max) Fail(reason); return result; }
    private static void Fail(string reason) => throw new PlanValidationException(reason);
}
