using System.Globalization;

namespace WhisperDesk.Core;

public sealed record PaletteEntry(string Id, string Kind, string Title, string Text, string Detail)
{
    public bool HasUsableText => !string.IsNullOrWhiteSpace(Text);
}

public sealed partial class NativeStore
{
    // Match String.IsNullOrWhiteSpace for the Unicode whitespace code points
    // accepted by the managed palette contract before applying SQL LIMIT.
    private const string UsableTranscriptSql = "length(trim(text, char(9)||char(10)||char(11)||char(12)||char(13)||char(32)||char(133)||char(160)||char(5760)||char(8192)||char(8193)||char(8194)||char(8195)||char(8196)||char(8197)||char(8198)||char(8199)||char(8200)||char(8201)||char(8202)||char(8232)||char(8233)||char(8239)||char(8287)||char(12288))) > 0";
    private const string UsableSnippetSql = "length(trim(content, char(9)||char(10)||char(11)||char(12)||char(13)||char(32)||char(133)||char(160)||char(5760)||char(8192)||char(8193)||char(8194)||char(8195)||char(8196)||char(8197)||char(8198)||char(8199)||char(8200)||char(8201)||char(8202)||char(8232)||char(8233)||char(8239)||char(8287)||char(12288))) > 0";

    /// <summary>Returns recent matching transcripts followed by name-sorted snippets, bounded across both sources.</summary>
    public async Task<IReadOnlyList<PaletteEntry>> ListPaletteEntriesAsync(
        string? search = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        var normalizedSearch = string.IsNullOrWhiteSpace(search) ? "" : search;
        var transcripts = new List<PaletteEntry>(limit);
        var snippets = new List<PaletteEntry>(limit);

        await using var connection = await OpenAsync(ct);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id,text,created_utc FROM transcripts WHERE " + UsableTranscriptSql +
                (normalizedSearch.Length == 0 ? "" : " AND instr(lower(text),lower($search))>0") +
                " ORDER BY created_utc DESC,id DESC LIMIT $limit";
            if (normalizedSearch.Length > 0) command.Parameters.AddWithValue("$search", normalizedSearch);
            command.Parameters.AddWithValue("$limit", limit);

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var text = reader.GetString(1);
                var created = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
                transcripts.Add(new(id, "transcript", TranscriptTitle(text), text,
                    created.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id,name,content FROM snippets WHERE " + UsableSnippetSql +
                (normalizedSearch.Length == 0 ? "" : " AND (instr(lower(name),lower($search))>0 OR instr(lower(content),lower($search))>0)") +
                " ORDER BY lower(name),name,id LIMIT $limit";
            if (normalizedSearch.Length > 0) command.Parameters.AddWithValue("$search", normalizedSearch);
            command.Parameters.AddWithValue("$limit", limit);

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                snippets.Add(new(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), "snippet",
                    reader.GetString(1), reader.GetString(2), "Saved snippet"));
            }
        }

        var transcriptQuota = (limit + 1) / 2;
        var transcriptCount = Math.Min(transcripts.Count, transcriptQuota);
        var snippetCount = Math.Min(snippets.Count, limit - transcriptCount);
        var transcriptExtra = Math.Min(transcripts.Count - transcriptCount, limit - transcriptCount - snippetCount);
        var entries = new List<PaletteEntry>(transcriptCount + snippetCount + transcriptExtra);
        entries.AddRange(transcripts.Take(transcriptCount));
        entries.AddRange(snippets.Take(snippetCount));
        entries.AddRange(transcripts.Skip(transcriptCount).Take(transcriptExtra));
        return entries.AsReadOnly();
    }

    /// <summary>Re-reads one exact palette source so Copy never relies on possibly stale list content.</summary>
    public async Task<PaletteEntry?> GetPaletteEntryAsync(string kind, string id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(id);
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();

        if (string.Equals(kind, "transcript", StringComparison.Ordinal))
        {
            command.CommandText = "SELECT text,created_utc FROM transcripts WHERE id=$id";
            command.Parameters.AddWithValue("$id", id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            var text = reader.GetString(0);
            var created = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
            if (string.IsNullOrWhiteSpace(text))
                return new(id, "transcript", "Transcript with no recognized text", text,
                    created.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
            return new(id, "transcript", TranscriptTitle(text), text,
                created.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        }

        if (string.Equals(kind, "snippet", StringComparison.Ordinal) &&
            long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var snippetId) && snippetId > 0)
        {
            command.CommandText = "SELECT name,content FROM snippets WHERE id=$id";
            command.Parameters.AddWithValue("$id", snippetId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new(snippetId.ToString(CultureInfo.InvariantCulture), "snippet", reader.GetString(0),
                reader.GetString(1), "Saved snippet");
        }

        return null;
    }

    private static string TranscriptTitle(string text)
    {
        var lineEnd = text.IndexOfAny(['\r', '\n']);
        var title = (lineEnd < 0 ? text : text[..lineEnd]).Trim();
        if (title.Length == 0) return "Transcript";
        return title.Length <= 80 ? title : title[..80].TrimEnd() + "…";
    }
}
