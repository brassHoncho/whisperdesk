namespace WhisperDesk.Core;

public readonly record struct GrammarTextPosition
{
    public GrammarTextPosition(int line, int character)
    {
        if (line < 0 || character < 0) throw new GrammarValidationException("Text coordinates must be nonnegative.");
        Line = line;
        Character = character;
    }
    public int Line { get; }
    public int Character { get; }
}

public sealed class GrammarTextEdit
{
    public GrammarTextEdit(GrammarTextPosition start, GrammarTextPosition end, string newText,
        int diagnosticOrder, int actionEditOrder)
    {
        ArgumentNullException.ThrowIfNull(newText);
        if (diagnosticOrder < 0 || actionEditOrder < 0) throw new GrammarValidationException("Edit order must be nonnegative.");
        GrammarSettingsCodec.ValidateUtf16(newText);
        Start = start; End = end; NewText = newText;
        DiagnosticOrder = diagnosticOrder; ActionEditOrder = actionEditOrder;
    }
    public GrammarTextPosition Start { get; }
    public GrammarTextPosition End { get; }
    public string NewText { get; }
    public int DiagnosticOrder { get; }
    public int ActionEditOrder { get; }
    public override string ToString() => $"GrammarTextEdit(range-redacted, text-length={NewText.Length}, diagnostic-order={DiagnosticOrder}, action-order={ActionEditOrder})";
}

public sealed class GrammarEditResult
{
    internal GrammarEditResult(string original, string text, bool valid, bool applied)
    { OriginalText = original; Text = text; IsValid = valid; Applied = applied; }
    public string OriginalText { get; }
    public string Text { get; }
    public bool IsValid { get; }
    public bool Applied { get; }
    public override string ToString() => $"GrammarEditResult(valid={IsValid}, applied={Applied}, original-length={OriginalText.Length}, result-length={Text.Length})";
}

public static class GrammarEditApplier
{
    public const int MaximumTextUnits = 4096;
    public const int MaximumAggregateReplacementUnits = 4096;
    public const int MaximumSelectedEdits = 64;

    public static GrammarEditResult Apply(string original, IEnumerable<GrammarTextEdit> proposed,
        bool allowMultiline = false)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(proposed);
        try
        {
            GrammarSettingsCodec.ValidateUtf16(original);
            if (original.Length > MaximumTextUnits) return Invalid(original);
            var lines = BuildLines(original);
            var mapped = new List<MappedEdit>();
            long replacementUnits = 0;
            var proposalOrder = 0;
            foreach (var edit in proposed)
            {
                if (edit is null) return Invalid(original);
                if (edit.NewText.Length > 0 && UnicodeInsertionBatch.TryCreate(edit.NewText) is not UnicodeBatchCreated)
                    return Invalid(original);
                replacementUnits = checked(replacementUnits + edit.NewText.Length);
                if (replacementUnits > MaximumAggregateReplacementUnits) return Invalid(original);
                var start = Map(lines, original, edit.Start);
                var end = Map(lines, original, edit.End);
                if (start > end) return Invalid(original);
                mapped.Add(new MappedEdit(start, end, edit.NewText, edit.DiagnosticOrder,
                    edit.ActionEditOrder, proposalOrder++));
            }
            mapped.Sort(static (a, b) =>
            {
                var result = a.Start.CompareTo(b.Start);
                if (result == 0) result = a.End.CompareTo(b.End);
                if (result == 0) result = a.DiagnosticOrder.CompareTo(b.DiagnosticOrder);
                if (result == 0) result = a.ActionEditOrder.CompareTo(b.ActionEditOrder);
                return result == 0 ? a.ProposalOrder.CompareTo(b.ProposalOrder) : result;
            });
            var retained = new List<MappedEdit>();
            foreach (var edit in mapped)
                if (!retained.Any(existing => Conflicts(existing, edit))) retained.Add(edit);
            if (retained.Count > MaximumSelectedEdits) return Invalid(original);
            long candidateLength = original.Length;
            foreach (var edit in retained)
            {
                candidateLength = checked(candidateLength - (edit.End - edit.Start) + edit.NewText.Length);
                if (candidateLength > MaximumTextUnits) return Invalid(original);
            }
            if (candidateLength == 0) return Invalid(original);
            var candidate = original;
            foreach (var edit in retained.OrderByDescending(static edit => edit.Start)
                         .ThenByDescending(static edit => edit.End))
                candidate = candidate[..edit.Start] + edit.NewText + candidate[edit.End..];
            if (candidate.Length != candidateLength) return Invalid(original);
            GrammarSettingsCodec.ValidateUtf16(candidate);
            if (!allowMultiline && UnicodeInsertionBatch.TryCreate(candidate) is not UnicodeBatchCreated)
                return Invalid(original);
            return new GrammarEditResult(original, candidate, true,
                !string.Equals(candidate, original, StringComparison.Ordinal));
        }
        catch (Exception error) when (error is GrammarValidationException or OverflowException)
        { return Invalid(original); }
    }

    private static List<LineInfo> BuildLines(string text)
    {
        var lines = new List<LineInfo>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] is not ('\r' or '\n')) continue;
            lines.Add(new LineInfo(start, index - start));
            if (text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            start = index + 1;
        }
        lines.Add(new LineInfo(start, text.Length - start));
        return lines;
    }

    private static int Map(IReadOnlyList<LineInfo> lines, string text, GrammarTextPosition position)
    {
        if (position.Line >= lines.Count) throw new GrammarValidationException("Text coordinate is outside the document.");
        var line = lines[position.Line];
        if (position.Character > line.Length) throw new GrammarValidationException("Text coordinate is outside the line.");
        var offset = checked(line.Start + position.Character);
        if (offset > 0 && offset < text.Length && char.IsHighSurrogate(text[offset - 1]) && char.IsLowSurrogate(text[offset]))
            throw new GrammarValidationException("Text coordinate splits a surrogate pair.");
        return offset;
    }

    private static bool Conflicts(MappedEdit first, MappedEdit second)
    {
        var firstZero = first.Start == first.End;
        var secondZero = second.Start == second.End;
        if (firstZero && secondZero) return first.Start == second.Start;
        if (firstZero) return first.Start >= second.Start && first.Start < second.End;
        if (secondZero) return second.Start >= first.Start && second.Start < first.End;
        return first.Start < second.End && second.Start < first.End;
    }

    private static GrammarEditResult Invalid(string original) => new(original, original, false, false);
    private readonly record struct LineInfo(int Start, int Length);
    private readonly record struct MappedEdit(int Start, int End, string NewText,
        int DiagnosticOrder, int ActionEditOrder, int ProposalOrder);
}
