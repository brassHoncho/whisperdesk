namespace WhisperDesk.Core;

public static class MicrophoneSelectionPolicy
{
    public static string? Choose(
        string? savedId,
        IReadOnlyList<string> availableIds,
        string? systemDefaultId)
    {
        ArgumentNullException.ThrowIfNull(availableIds);

        if (!string.IsNullOrEmpty(savedId))
        {
            return ContainsOrdinal(availableIds, savedId) ? savedId : null;
        }

        if (!string.IsNullOrEmpty(systemDefaultId) && ContainsOrdinal(availableIds, systemDefaultId))
        {
            return systemDefaultId;
        }

        return availableIds.Count == 1 ? availableIds[0] : null;
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> values, string value)
    {
        for (var index = 0; index < values.Count; index++)
        {
            if (string.Equals(values[index], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
