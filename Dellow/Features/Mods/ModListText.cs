namespace Dellow.Features.Mods;

/// <summary> Writes the mods of a look as a text, to send it to someone who wants the same clothes. </summary>
public static class ModListText
{
    public static string Create(string title, ModSearchResult result)
    {
        var lines = new List<string> { title };
        var unknown = new List<string>();
        // Pieces of the same mod go together, in the order of the look.
        var pieces = new List<(ModInfo Mod, bool IsSure, List<string> Names)>();
        foreach (var piece in result.Pieces)
        {
            var (mod, isSure) = piece.IsFound && piece.Mods.Count > 0 ? (piece.Mods[0].Mod, true) : (piece.Probably, false);
            if (mod == null)
            {
                unknown.Add(piece.Name);
                continue;
            }

            var index = pieces.FindIndex(other => other.IsSure == isSure && other.Mod.Name == mod.Name && other.Mod.Author == mod.Author);
            if (index >= 0)
                pieces[index].Names.Add(piece.Name);
            else
                pieces.Add((mod, isSure, [piece.Name]));
        }

        foreach (var (mod, isSure, names) in pieces)
            lines.Add($"- {(isSure ? string.Empty : "Probably ")}{mod.Name}{(mod.Author.Length > 0 ? $" by {mod.Author}" : string.Empty)}"
                      + $" ({string.Join(", ", names.Distinct())}){(mod.Link is { } link ? $"\n  {link}" : string.Empty)}");
        if (unknown.Count > 0)
            lines.Add($"Not found: {string.Join(", ", unknown.Distinct())}");
        return string.Join('\n', lines);
    }
}
