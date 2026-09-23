namespace WhisperDesk.Core;

/// <summary>
/// The small text window surrounding the active insertion or selection.
/// </summary>
public record CursorContext(string Before, string After, string Source = "uia");

/// <summary>
/// Deterministic spacing and capitalization for cursor-aware dictation.
/// </summary>
public static class SmartSpacing
{
    private const string AttachToPrevious = ".,!?;:%)]}»”’";
    private const string AttachToFollowing = "([{«“‘";
    private const string SentenceTerminators = ".!?";
    private const string TrailingClosers = ")]}'\"»”’";

    /// <summary>Applies revision-1 spacing only when all finite facts are known.</summary>
    public static string AdjustFromFacts(string text, InsertionContextFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (string.IsNullOrEmpty(text) || facts.HasUnknown)
            return text;
        return ApplyKnownFacts(text, facts);
    }

    /// <summary>
    /// Adjusts normal dictation to fit the text immediately around the cursor.
    /// Missing cursor context deliberately leaves the transcript unchanged.
    /// </summary>
    public static string Adjust(string text, CursorContext? context)
    {
        if (string.IsNullOrEmpty(text) || context is null)
            return text;
        return ApplyKnownFacts(text, DeriveCompleteContextFacts(context));
    }

    private static InsertionContextFacts DeriveCompleteContextFacts(CursorContext context)
    {
        var before = context.Before ?? string.Empty;
        var after = context.After ?? string.Empty;
        return new InsertionContextFacts(
            IsSentenceStart(before) ? ContextSentenceBoundary.Start : ContextSentenceBoundary.Continuation,
            string.IsNullOrEmpty(before) || IsPythonWhitespace(before[^1]) || AttachToFollowing.IndexOf(before[^1]) >= 0
                ? ContextSeparatorBoundary.Suppress : ContextSeparatorBoundary.Permit,
            string.IsNullOrEmpty(after) || IsPythonWhitespace(after[0]) || AttachToPrevious.IndexOf(after[0]) >= 0
                ? ContextSeparatorBoundary.Suppress : ContextSeparatorBoundary.Permit);
    }

    private static string ApplyKnownFacts(string text, InsertionContextFacts facts)
    {
        var adjusted = facts.Sentence == ContextSentenceBoundary.Continuation
            ? LowercaseInitialWord(text)
            : text;
        if (facts.Leading == ContextSeparatorBoundary.Permit && NeedsLeadingSpace(adjusted))
            adjusted = " " + adjusted;
        if (facts.Trailing == ContextSeparatorBoundary.Permit && NeedsTrailingSpace(adjusted))
            adjusted += " ";
        return adjusted;
    }

    private static bool IsSentenceStart(string before)
    {
        if (string.IsNullOrEmpty(before) || before[^1] is '\n' or '\r')
            return true;

        var preceding = TrimEndPythonWhitespace(before);
        if (preceding.Length == 0)
            return true;

        while (preceding.Length > 0 && TrailingClosers.IndexOf(preceding[^1]) >= 0)
            preceding = TrimEndPythonWhitespace(preceding[..^1]);

        return preceding.Length == 0 || SentenceTerminators.IndexOf(preceding[^1]) >= 0;
    }

    private static string LowercaseInitialWord(string text)
    {
        var start = 0;
        while (start < text.Length && !IsAsciiLetter(text[start]))
            start++;

        if (start == text.Length)
            return text;

        var end = start + 1;
        while (end < text.Length && IsAsciiLetter(text[end]))
            end++;

        var wordLength = end - start;
        if ((wordLength == 1 && text[start] == 'I') ||
            (wordLength > 1 && IsAllAsciiUppercase(text, start, end)))
            return text;

        return text[..start] + char.ToLowerInvariant(text[start]) + text[(start + 1)..];
    }

    private static bool NeedsLeadingSpace(string text)
    {
        if (string.IsNullOrEmpty(text) || IsPythonWhitespace(text[0]))
            return false;
        if (AttachToPrevious.IndexOf(text[0]) >= 0)
            return false;
        return true;
    }

    private static bool NeedsTrailingSpace(string text)
    {
        if (string.IsNullOrEmpty(text) || IsPythonWhitespace(text[^1]))
            return false;
        if (AttachToFollowing.IndexOf(text[^1]) >= 0)
            return false;
        return true;
    }

    private static string TrimEndPythonWhitespace(string value)
    {
        var end = value.Length;
        while (end > 0 && IsPythonWhitespace(value[end - 1]))
            end--;
        return end == value.Length ? value : value[..end];
    }

    // Python str.isspace() includes the Unicode White_Space characters and
    // the four C0 separators U+001C..U+001F. Keep the legacy behavior exact.
    private static bool IsPythonWhitespace(char value) => value switch
    {
        '\u0009' or '\u000A' or '\u000B' or '\u000C' or '\u000D' or
        '\u001C' or '\u001D' or '\u001E' or '\u001F' or '\u0020' or
        '\u0085' or '\u00A0' or '\u1680' or '\u2000' or '\u2001' or
        '\u2002' or '\u2003' or '\u2004' or '\u2005' or '\u2006' or
        '\u2007' or '\u2008' or '\u2009' or '\u200A' or '\u2028' or
        '\u2029' or '\u202F' or '\u205F' or '\u3000' => true,
        _ => false
    };

    private static bool IsAsciiLetter(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool IsAllAsciiUppercase(string value, int start, int end)
    {
        for (var index = start; index < end; index++)
        {
            if (value[index] is < 'A' or > 'Z')
                return false;
        }

        return true;
    }
}
