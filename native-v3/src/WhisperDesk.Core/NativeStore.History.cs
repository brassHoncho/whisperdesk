namespace WhisperDesk.Core;

public sealed partial class NativeStore
{
    /// <summary>Reads older results using a stable timestamp/ID boundary, without offset drift on deletion.</summary>
    public async Task<TranscriptPage> ListTranscriptPageAsync(
        string? search = null,
        TranscriptPageCursor? cursor = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        var normalizedSearch = string.IsNullOrWhiteSpace(search) ? "" : search;
        if (cursor is not null && !string.Equals(cursor.Search, normalizedSearch, StringComparison.Ordinal))
            throw new ArgumentException("Start a new History page when the search changes.", nameof(cursor));

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        var predicates = new List<string>();
        if (normalizedSearch.Length > 0)
        {
            predicates.Add("instr(lower(text),lower($search))>0");
            command.Parameters.AddWithValue("$search", normalizedSearch);
        }
        if (cursor is not null)
        {
            predicates.Add("(created_utc < $created OR (created_utc = $created AND id < $id))");
            command.Parameters.AddWithValue("$created", cursor.CreatedUtcSortKey);
            command.Parameters.AddWithValue("$id", cursor.Id);
        }
        command.CommandText = "SELECT id,text,created_utc,provider_id FROM transcripts" +
            (predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", predicates)) +
            " ORDER BY created_utc DESC,id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$limit", limit + 1);

        var rows = new List<TranscriptRecord>();
        string? lastSortKey = null;
        var hasMore = false;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == limit)
            {
                hasMore = true;
                break;
            }
            lastSortKey = reader.GetString(2);
            rows.Add(new(reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(lastSortKey), reader.GetString(3)));
        }
        var next = hasMore ? new TranscriptPageCursor(normalizedSearch, lastSortKey!, rows[^1].Id) : null;
        return new(rows.AsReadOnly(), next);
    }
}
