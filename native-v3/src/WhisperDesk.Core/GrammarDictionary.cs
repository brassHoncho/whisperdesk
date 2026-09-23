using System.Collections.ObjectModel;
using System.Text;
using System.Text.RegularExpressions;

namespace WhisperDesk.Core;

public sealed class GrammarProfileProjection
{
    public GrammarProfileProjection(IEnumerable<KeyValuePair<string, string>> replacements)
    {
        ArgumentNullException.ThrowIfNull(replacements);
        Replacements = new ReadOnlyCollection<KeyValuePair<string, string>>(replacements.ToArray());
    }
    public IReadOnlyList<KeyValuePair<string, string>> Replacements { get; }
}

public sealed class GrammarDictionarySnapshot
{
    internal GrammarDictionarySnapshot(IEnumerable<string> words, byte[] utf8, string revision)
    { Words = new ReadOnlyCollection<string>(words.ToArray()); Utf8Bytes = utf8.ToArray(); Revision = revision; }
    public IReadOnlyList<string> Words { get; }
    public ReadOnlyMemory<byte> Utf8Bytes { get; }
    public string Revision { get; }
    public override string ToString() => $"GrammarDictionarySnapshot(word-count={Words.Count}, byte-count={Utf8Bytes.Length}, revision-redacted)";
}

public static partial class GrammarDictionary
{
    public const int MaximumInputUtf8Bytes = 1024 * 1024;
    public const int MaximumDistinctTokens = 8192;
    public const int MaximumTokenAsciiUnits = 128;
    public const int MaximumOutputBytes = 256 * 1024;

    [GeneratedRegex("[A-Za-z][A-Za-z'\\-]*", RegexOptions.CultureInvariant)]
    private static partial Regex WordRegex();

    public static GrammarDictionarySnapshot Build(IEnumerable<string> customWords,
        IEnumerable<GrammarProfileProjection> profiles, string revision)
    {
        ArgumentNullException.ThrowIfNull(customWords);
        ArgumentNullException.ThrowIfNull(profiles);
        if (string.IsNullOrWhiteSpace(revision)) throw new GrammarValidationException("Dictionary revision is required.");
        var custom = customWords.ToArray();
        var profileCopy = profiles.ToArray();
        long inputBytes = 0;
        foreach (var item in custom) inputBytes = CheckedInput(inputBytes, item);
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var profile in profileCopy)
        {
            if (profile is null) throw new GrammarValidationException("Profile projections cannot be null.");
            foreach (var pair in profile.Replacements)
            {
                inputBytes = CheckedInput(inputBytes, pair.Key);
                inputBytes = CheckedInput(inputBytes, pair.Value);
                merged[pair.Key] = pair.Value;
            }
        }

        var words = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in custom.Concat(merged.Values))
        {
            foreach (Match match in WordRegex().Matches(value))
            {
                var token = match.Value;
                if (token.Length > MaximumTokenAsciiUnits)
                    throw new GrammarValidationException("Dictionary token limit exceeded.");
                if (seen.Add(token))
                {
                    if (words.Count == MaximumDistinctTokens)
                        throw new GrammarValidationException("Dictionary token count exceeded.");
                    words.Add(token);
                }
            }
        }
        var text = words.Count == 0 ? string.Empty : string.Join('\n', words) + "\n";
        var bytes = new UTF8Encoding(false, true).GetBytes(text);
        if (bytes.Length > MaximumOutputBytes) throw new GrammarValidationException("Dictionary output limit exceeded.");
        return new GrammarDictionarySnapshot(words, bytes, revision);
    }

    private static long CheckedInput(long current, string value)
    {
        if (value is null) throw new GrammarValidationException("Dictionary input cannot be null.");
        GrammarSettingsCodec.ValidateUtf16(value);
        var next = checked(current + Encoding.UTF8.GetByteCount(value));
        if (next > MaximumInputUtf8Bytes) throw new GrammarValidationException("Dictionary input limit exceeded.");
        return next;
    }
}
