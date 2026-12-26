using Dellow.Services.SnapshotManager;

namespace Dellow.Services;

/// <summary>
/// The looks for a job, in one text for the settings. With several of them, a random one is put on. Scenes write their outfits
/// in the same way.
/// </summary>
public static class JobLookNames
{
    // Not allowed in the names of folders, and so not in the names of looks.
    private const char Separator = '|';
    private const char OutfitMark = ':';

    public static string[] Read(string? text)
        => (text ?? string.Empty).Split(Separator, StringSplitOptions.RemoveEmptyEntries);

    public static bool Contains(string? text, string name)
        => Read(text).Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary> Stands for all looks with this tag, also for those that get it later. </summary>
    public static string FromTag(string tag)
        => $"#{tag}";

    /// <summary> Stands for an outfit that is kept on the Mix page. </summary>
    public static string FromOutfit(string outfit)
        => $"{OutfitMark}{outfit.Replace(Separator, '/')}";

    public static bool IsOutfit(string name)
        => name.StartsWith(OutfitMark);

    /// <summary> Looks can start with the mark of a tag, so this only changes outfits. </summary>
    public static string DescribeLook(string name)
        => IsOutfit(name) ? Describe(name) : name;

    /// <summary> How it is shown to the person. </summary>
    /// <param name="isMissing"> Whether there is no such look or outfit anymore. </param>
    public static string Describe(string name, bool isMissing = false)
        => (name.StartsWith('#') ? $"any with {name}" : name.StartsWith(OutfitMark) ? $"outfit '{name[1..]}'" : name)
           + (isMissing ? " (missing)" : string.Empty);

    /// <param name="note"> The note of the look, which has its tags. </param>
    public static bool IsOneOf(string? text, string name, string note)
        => Contains(text, name) || Read(text).Any(item => item.StartsWith('#') && LookTags.Has(note, item[1..]));

    public static string Add(string? text, string name)
        => string.Join(Separator, Read(text).Append(name).Distinct(StringComparer.OrdinalIgnoreCase));

    /// <returns> The looks that are left, or null without any. </returns>
    public static string? Remove(string? text, string name)
        => string.Join(Separator, Read(text).Where(other => !string.Equals(other, name, StringComparison.OrdinalIgnoreCase))) is { Length: > 0 } left
            ? left
            : null;

    public static string Rename(string text, string oldName, string newName)
        => string.Join(Separator, Read(text).Select(name => string.Equals(name, oldName, StringComparison.OrdinalIgnoreCase) ? newName : name));
}
