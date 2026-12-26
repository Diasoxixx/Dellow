namespace Dellow.Services.LookCards;

/// <summary> One line of the comparison of two looks. </summary>
/// <param name="Topic"> What is compared, such as a piece of gear. </param>
/// <param name="Left"> What the first look has. </param>
/// <param name="Right"> What the second look has. </param>
public sealed record LookComparisonRow(string Topic, string Left, string Right, bool IsSame);

/// <param name="Traits"> What is different about the character itself, such as "hairstyle". </param>
public sealed record LookComparison(IReadOnlyList<LookComparisonRow> Rows, IReadOnlyList<string> Traits);

/// <summary> Compares two looks with each other, of which none is the older one. </summary>
public static class LookComparer
{
    private const string Nothing = "-";

    /// <param name="leftRace"> The race and gender, or an empty text if they are not known. </param>
    /// <param name="rightRace"> The same for the second look. </param>
    public static LookComparison Compare(LookVersion left, string leftRace, LookVersion right, string rightRace)
    {
        var rows = new List<LookComparisonRow>();
        if (leftRace.Length > 0 && rightRace.Length > 0)
            Add("Race", leftRace, rightRace, leftRace == rightRace);

        foreach (var slot in left.Pieces.Concat(right.Pieces).Select(piece => piece.Slot).Distinct().OrderBy(LookCardReader.GetOrder))
        {
            var (leftGear, rightGear) = (DescribeGear(left, slot), DescribeGear(right, slot));
            Add(slot, leftGear, rightGear, leftGear == rightGear);
        }

        AddMods(left, right);
        var hasSameDyes = !LookVersionComparer.HasChanged(left, right, "Materials");
        AddSwitch("Advanced dyes", left.Design?["Materials"]?.HasValues == true, right.Design?["Materials"]?.HasValues == true, hasSameDyes);
        AddSwitch("Customize+", left.Profile.Length > 0, right.Profile.Length > 0, left.Profile == right.Profile);
        return new LookComparison(rows, LookVersionComparer.GetChangedTraits(left, right));

        void Add(string topic, string leftText, string rightText, bool isSame)
            => rows.Add(new LookComparisonRow(topic, leftText, rightText, isSame));

        void AddSwitch(string topic, bool isLeftOn, bool isRightOn, bool isSame)
        {
            if (isLeftOn || isRightOn)
                Add(topic, isLeftOn ? "Yes" : Nothing, !isRightOn ? Nothing : isLeftOn && !isSame ? "Yes, different" : "Yes", isSame);
        }

        void AddMods(LookVersion leftLook, LookVersion rightLook)
        {
            var (leftFiles, rightFiles) = (LookVersionComparer.GetAllFiles(leftLook), LookVersionComparer.GetAllFiles(rightLook));
            foreach (var kind in LookVersionComparer.GetKinds(leftFiles.Keys.Union(rightFiles.Keys, StringComparer.OrdinalIgnoreCase)))
                Add($"Mods: {kind.Name}", CountFiles(leftFiles, kind.Paths), CountFiles(rightFiles, kind.Paths), kind.Paths.All(path =>
                    string.Equals(leftFiles.GetValueOrDefault(path), rightFiles.GetValueOrDefault(path), StringComparison.OrdinalIgnoreCase)));
        }
    }

    private static string CountFiles(IReadOnlyDictionary<string, string> files, IReadOnlyList<string> paths)
        => paths.Count(files.ContainsKey) switch { 0 => Nothing, 1 => "1 file", var count => $"{count} files" };

    /// <summary> Two rings have the same slot name, and it does not matter which hand they are on. </summary>
    private static string DescribeGear(LookVersion look, string slot)
    {
        var pieces = look.Pieces.Where(piece => piece.Slot == slot)
            .Select(piece => piece.Dyes.Count == 0 ? piece.Name : $"{piece.Name} ({string.Join(", ", piece.Dyes.Select(dye => dye.Name))})")
            .Order(StringComparer.Ordinal).ToArray();
        return pieces.Length == 0 ? Nothing : string.Join('\n', pieces);
    }
}
