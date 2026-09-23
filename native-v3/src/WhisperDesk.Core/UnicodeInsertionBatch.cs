using System.Collections.ObjectModel;
using System.Globalization;

namespace WhisperDesk.Core;

public readonly record struct UnicodeKeyEvent(ushort CodeUnit, bool KeyUp);

public enum UnicodeBatchRejectionReason
{
    NullText = 0,
    Empty = 1,
    TooLong = 2,
    InvalidSurrogate = 3,
    ControlCharacter = 4,
    UnsupportedLineSeparator = 5
}

public abstract class UnicodeBatchBuildResult
{
    private protected UnicodeBatchBuildResult() { }
}

public sealed class UnicodeBatchCreated : UnicodeBatchBuildResult
{
    public UnicodeBatchCreated(UnicodeInsertionBatch batch) =>
        Batch = batch ?? throw new ArgumentNullException(nameof(batch));

    public UnicodeInsertionBatch Batch { get; }
}

public sealed class UnicodeBatchRejected : UnicodeBatchBuildResult
{
    public UnicodeBatchRejected(UnicodeBatchRejectionReason reason)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        Reason = reason;
    }

    public UnicodeBatchRejectionReason Reason { get; }
}

public sealed class UnicodeInsertionBatch
{
    public const int MaxUtf16Length = 4096;
    private readonly ReadOnlyCollection<UnicodeKeyEvent> _events;

    private UnicodeInsertionBatch(string text, UnicodeKeyEvent[] events)
    {
        Text = text;
        Utf16Length = text.Length;
        _events = Array.AsReadOnly(events);
    }

    public string Text { get; }
    public int Utf16Length { get; }
    public IReadOnlyList<UnicodeKeyEvent> Events => _events;

    public static UnicodeBatchBuildResult TryCreate(string text)
    {
        if (text is null) return new UnicodeBatchRejected(UnicodeBatchRejectionReason.NullText);
        if (text.Length == 0) return new UnicodeBatchRejected(UnicodeBatchRejectionReason.Empty);
        if (text.Length > MaxUtf16Length) return new UnicodeBatchRejected(UnicodeBatchRejectionReason.TooLong);

        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            if (char.IsHighSurrogate(current))
            {
                if (index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]))
                    return new UnicodeBatchRejected(UnicodeBatchRejectionReason.InvalidSurrogate);
                index++;
                continue;
            }
            if (char.IsLowSurrogate(current))
                return new UnicodeBatchRejected(UnicodeBatchRejectionReason.InvalidSurrogate);
            if (current is '\u2028' or '\u2029')
                return new UnicodeBatchRejected(UnicodeBatchRejectionReason.UnsupportedLineSeparator);
            if (char.GetUnicodeCategory(current) == UnicodeCategory.Control)
                return new UnicodeBatchRejected(UnicodeBatchRejectionReason.ControlCharacter);
        }

        var events = new UnicodeKeyEvent[text.Length * 2];
        for (var index = 0; index < text.Length; index++)
        {
            var unit = text[index];
            events[index * 2] = new UnicodeKeyEvent(unit, false);
            events[index * 2 + 1] = new UnicodeKeyEvent(unit, true);
        }
        return new UnicodeBatchCreated(new UnicodeInsertionBatch(text, events));
    }

    public override string ToString() =>
        $"UnicodeInsertionBatch(Utf16Length={Utf16Length}, EventCount={Events.Count})";
}
