using Dellow.Services.RaceConversion;

namespace Dellow.Services.OutfitLab;

/// <summary> A mixed outfit that is not saved as a look. It only remembers which look each piece is from. </summary>
public sealed class KeptOutfit
{
    public string Name { get; set; } = string.Empty;

    /// <summary> The name of the look that wears it. </summary>
    public string Character { get; set; } = string.Empty;

    /// <summary> The name of the look for each piece, or null to wear nothing there. In the order in which they were picked. </summary>
    public List<KeyValuePair<RaceConversionParts, string?>> Pieces { get; set => field = value ?? []; } = [];

    public static KeptOutfit Create(string name, string characterPath, IEnumerable<OutfitLabChoice> choices)
        => new()
        {
            Name = name,
            Character = Path.GetFileName(characterPath),
            Pieces = choices.Select(choice => KeyValuePair.Create(choice.Part, Path.GetFileName(choice.SnapshotPath))).ToList()
        };

    /// <summary> The pieces of the looks that are still there, for a character that can be another one by now. </summary>
    /// <param name="missing"> The names of the looks that are gone. </param>
    public List<OutfitLabChoice> GetChoices(string workingDirectory, string characterPath, out IReadOnlyList<string> missing)
    {
        var gone = Pieces.Select(piece => piece.Value).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => name.Length == 0 || name != Path.GetFileName(name) || !Directory.Exists(Path.Combine(workingDirectory, name))).ToArray();
        missing = gone;
        // Their own pieces do not have to be picked.
        var own = Path.GetFileName(characterPath);
        return Pieces.Where(piece => piece.Value == null || (!gone.Contains(piece.Value, StringComparer.OrdinalIgnoreCase)
                                                             && !string.Equals(piece.Value, own, StringComparison.OrdinalIgnoreCase)))
            .Select(piece => new OutfitLabChoice(piece.Key, piece.Value == null ? null : Path.Combine(workingDirectory, piece.Value))).ToList();
    }

    public bool HasSamePieces(KeptOutfit other)
        => string.Equals(Character, other.Character, StringComparison.OrdinalIgnoreCase) && Pieces.Count == other.Pieces.Count
           && Pieces.All(piece => other.Pieces.Exists(item => item.Key == piece.Key
                                                              && string.Equals(item.Value, piece.Value, StringComparison.OrdinalIgnoreCase)));

    /// <summary> Whether a look wears it or has a piece of it. </summary>
    public bool Uses(string lookName)
        => Pieces.Select(piece => piece.Value).Prepend(Character).Contains(lookName, StringComparer.OrdinalIgnoreCase);

    /// <summary> Follows a look that got another name. </summary>
    /// <returns> Whether it is in this outfit. </returns>
    public bool RenameLook(string oldName, string newName)
    {
        var isUsed = false;
        if (IsOld(Character))
            (Character, isUsed) = (newName, true);
        for (var i = 0; i < Pieces.Count; ++i)
            if (IsOld(Pieces[i].Value))
                (Pieces[i], isUsed) = (KeyValuePair.Create(Pieces[i].Key, (string?)newName), true);
        return isUsed;

        bool IsOld(string? name)
            => string.Equals(name, oldName, StringComparison.OrdinalIgnoreCase);
    }
}
