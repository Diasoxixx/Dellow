using System.Text.RegularExpressions;

namespace Dellow.Features.Pmp;

/// <summary> A part of an item that can be shown and hidden, with what helps to tell it apart from the others. </summary>
internal sealed partial class ModelPart
{
    public readonly SortedSet<string> Materials = new(StringComparer.OrdinalIgnoreCase);
    public readonly PartLocator Location = new();

    /// <summary> What the creator of the mod called the material, or null for names such as "a". </summary>
    public string? GetLabel()
    {
        if (Materials.Count != 1 || MaterialNameRegex().Match(Materials.Min!) is not { Success: true } match)
            return null;

        var words = match.Groups["name"].Value.Split('_', StringSplitOptions.RemoveEmptyEntries).Where(word => word.Length > 1);
        return string.Join(' ', words).ToLowerInvariant() is { Length: > 0 } label ? label : null;
    }

    [GeneratedRegex(@"^mt_[cw]\d{4}[a-z]\d{4}_(?:(?:met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)(?:_|$))?(?<name>.*)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex MaterialNameRegex();
}
