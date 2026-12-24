namespace Dellow.Common.Utilities;

public static class HistoryEntryUtil
{
    public static bool TryParseTimestamp(string? timestamp, out DateTime parsedUtc)
    {
        return DateTime.TryParse(timestamp, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsedUtc);
    }

    public static string FormatEntryPreview(HistoryEntryBase entry)
    {
        var time = entry.Timestamp;
        if (TryParseTimestamp(entry.Timestamp, out var parsedUtc))
            time = parsedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

        var name = string.IsNullOrWhiteSpace(entry.Description) ? "Unnamed Entry" : entry.Description;
        return $"{name}  ({time})";
    }

    /// <summary> Finds the Customize+ profile that was used together with a design. </summary>
    /// <returns> The entry of the history, a new one if the history does not have it, or null if there was no profile. </returns>
    public static CustomizeHistoryEntry? FindCustomizeEntry(IReadOnlyList<CustomizeHistoryEntry> entries,
        GlamourerHistoryEntry? design)
    {
        if (design?.CustomizeData == null)
            return FindClosestCustomizeEntry(entries, design);
        if (design.CustomizeData.Length == 0)
            return null;

        return entries.LastOrDefault(entry => string.Equals(entry.CustomizeData, design.CustomizeData, StringComparison.Ordinal))
               ?? new CustomizeHistoryEntry { Description = design.Description, CustomizeData = design.CustomizeData };
    }

    /// <summary> Old designs do not say which profile they were used with. </summary>
    private static CustomizeHistoryEntry? FindClosestCustomizeEntry(IReadOnlyList<CustomizeHistoryEntry> entries,
        GlamourerHistoryEntry? design)
    {
        if (!TryParseTimestamp(design?.Timestamp, out var designTimestamp))
            return entries.LastOrDefault();

        CustomizeHistoryEntry? closest = null;
        var closestDelta = TimeSpan.MaxValue;
        foreach (var entry in entries)
        {
            if (!TryParseTimestamp(entry.Timestamp, out var entryTimestamp))
                continue;

            var delta = (entryTimestamp - designTimestamp).Duration();
            if (delta < closestDelta)
            {
                closestDelta = delta;
                closest = entry;
            }
        }

        return closest ?? entries.LastOrDefault();
    }
}
