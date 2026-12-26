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
}
