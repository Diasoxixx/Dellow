namespace Dellow.Common.Utilities;

public static class LookNames
{
    /// <summary> Finds looks by a name that someone typed. The whole name wins over its start, and that over a part of it. </summary>
    public static IReadOnlyList<string> Find(IReadOnlyCollection<string> names, string text)
    {
        Func<string, bool>[] rules =
        [
            name => name.Equals(text, StringComparison.Ordinal),
            name => name.Equals(text, StringComparison.OrdinalIgnoreCase),
            name => name.StartsWith(text, StringComparison.OrdinalIgnoreCase),
            name => name.Contains(text, StringComparison.OrdinalIgnoreCase)
        ];
        return rules.Select(rule => names.Where(rule).ToArray()).FirstOrDefault(found => found.Length > 0) ?? [];
    }

    /// <summary> The look after or before another one. Starts again at the other end, and with the first or last one if the current one is not there. </summary>
    /// <returns> Null if there is no other look. </returns>
    public static string? GetNeighbor(IReadOnlyList<string> names, string? current, bool isForward)
    {
        var index = names.Index().Where(item => item.Item.Equals(current, StringComparison.OrdinalIgnoreCase))
            .Select(item => (int?)item.Index).FirstOrDefault();
        if (names.Count == 0 || (names.Count == 1 && index != null))
            return null;
        if (index is not { } known)
            return isForward ? names[0] : names[^1];
        return names[(known + (isForward ? 1 : names.Count - 1)) % names.Count];
    }
}
