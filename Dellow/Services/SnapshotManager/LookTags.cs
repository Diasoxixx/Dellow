using System.Text.RegularExpressions;

namespace Dellow.Services.SnapshotManager;

/// <summary> Words that start with "#" in the note of a look, to sort the looks by. They go along with the note. </summary>
public static partial class LookTags
{
    public const int MaximumLength = 30;

    /// <summary> The tags of a note without the "#", in its order. </summary>
    public static IReadOnlyList<string> Read(string note)
        => TagRegex().Matches(note).Select(match => match.Groups["Tag"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static bool Has(string note, string tag)
        => Read(note).Contains(tag, StringComparer.OrdinalIgnoreCase);

    /// <summary> Makes a tag of what someone typed, such as "beach-day" of "#Beach day". Empty if nothing is left. </summary>
    public static string Clean(string text)
    {
        var tag = OtherCharactersRegex().Replace(text.Trim().TrimStart('#').Trim(), "-").Trim('-');
        return tag.Length <= MaximumLength ? tag : tag[..MaximumLength].Trim('-');
    }

    /// <summary> Returns null if there is no room for it in the note. </summary>
    public static string? Add(string note, string tag)
    {
        if (Has(note, tag))
            return note;

        var result = $"{note} #{tag}".Trim();
        return result.Length <= LookNotes.MaximumLength ? result : null;
    }

    public static string Remove(string note, string tag)
        => string.Join(' ', TagRegex().Replace(note, match => string.Equals(match.Groups["Tag"].Value, tag, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : match.Value).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary> All tags of an album with the number of looks that have them, sorted by name. </summary>
    public static IReadOnlyList<(string Tag, int Count)> Count(IEnumerable<string> notes)
        => notes.SelectMany(Read).GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, group.Count())).OrderBy(item => item.Key, StringComparer.CurrentCultureIgnoreCase).ToArray();

    // Not in the middle of a word, such as "Look#2".
    [GeneratedRegex(@"(?<=^|\s)#(?<Tag>[\p{L}\p{M}\p{N}_-]+)")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}_-]+")]
    private static partial Regex OtherCharactersRegex();
}
