using Dellow.Services.Bodies;

namespace Dellow.Services.BodySwap;

/// <summary> Compares the sizes of bodies by their names. Many mods use the same words, and some have words of their own. </summary>
internal static class BodySizes
{
    private static readonly string[][] Ranks =
        [["flat"], ["xxs"], ["xs"], ["small"], ["medium"], ["large"], ["xl", "xlarge"], ["xxl"]];

    /// <param name="Rank"> How large it is, or null if the name does not say it. </param>
    /// <param name="Style"> The other words, such as Buff. </param>
    private readonly record struct SizeName(int? Rank, string Style)
    {
        public static SizeName Parse(string size)
        {
            int? rank = null;
            var style = new List<string>();
            foreach (var word in size.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var index = Array.FindIndex(Ranks, names => names.Contains(word));
                if (index >= 0 && rank == null)
                    rank = index;
                else
                    style.Add(word);
            }

            return new SizeName(rank, string.Join(' ', style));
        }
    }

    /// <summary> Puts the same style together, from small to large. What has no known name stays where the mod has it. </summary>
    public static IReadOnlyList<KnownBody> Sort(IEnumerable<KnownBody> sizes)
        => sizes.Select(shape => (Shape: shape, Name: SizeName.Parse(shape.Size))).GroupBy(item => item.Name.Style)
            .SelectMany(group => group.OrderBy(item => item.Name.Rank ?? int.MaxValue)).Select(item => item.Shape).ToArray();

    /// <summary> The same size of another body, or the one with the most similar shape if there is none with this name. </summary>
    /// <param name="sizes"> At least one. </param>
    public static KnownBody FindClosest(KnownBody from, IReadOnlyList<KnownBody> sizes)
    {
        var name = SizeName.Parse(from.Size);
        var named = name.Rank == null ? [] : sizes.Select(shape => (Shape: shape, Name: SizeName.Parse(shape.Size)))
            .Where(item => item.Name.Rank == name.Rank).OrderByDescending(item => item.Name.Style == name.Style)
            .ThenBy(item => item.Name.Style.Length).Select(item => item.Shape).ToArray();
        return sizes.FirstOrDefault(shape => shape.Size.Length > 0 && shape.Size == from.Size)
               ?? named.FirstOrDefault()
               ?? sizes.MinBy(shape => BodyRecognizer.Compare(from.Points, shape.Points).Distance)!;
    }
}
