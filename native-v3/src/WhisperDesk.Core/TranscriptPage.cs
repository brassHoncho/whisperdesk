namespace WhisperDesk.Core;

/// <summary>A continuation of one exact History search. Create a new query when the search changes.</summary>
public sealed class TranscriptPageCursor
{
    internal TranscriptPageCursor(string search, string createdUtcSortKey, string id)
    {
        Search = search;
        CreatedUtcSortKey = createdUtcSortKey;
        Id = id;
    }

    internal string Search { get; }
    // Keep the stored text: parsing/reformatting legacy timestamps changes SQLite's sort key.
    internal string CreatedUtcSortKey { get; }
    internal string Id { get; }
}

public sealed record TranscriptPage(IReadOnlyList<TranscriptRecord> Rows, TranscriptPageCursor? NextCursor)
{
    public bool HasMore => NextCursor is not null;
}
