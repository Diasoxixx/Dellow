namespace Dellow.Features.Pmp;

/// <summary> Describes the parts of an item, such as "strap on chest, left". </summary>
internal static class PartNames
{
    /// <summary> Parts that are closer together than this, in meters, are not left and right or above and below each other. </summary>
    private const float MinimumDistance = 0.01f;

    /// <summary> How many times as large as another part one has to be to call it large. </summary>
    private const float MinimumSizeRatio = 1.3f;

    /// <returns> The description of each part, or null if nothing is known about it. Several parts can have the same. </returns>
    /// <param name="parts"> All parts that are listed together. </param>
    /// <param name="hasNames"> Whether the parts already have names of their own, so that they do not need to be told apart. </param>
    public static Dictionary<ModelPart, string?> Create(IReadOnlyCollection<ModelPart> parts, bool hasNames)
    {
        // The material only helps if it is not the same for everything.
        var hasLabels = parts.Select(part => part.GetLabel()).Distinct().Skip(1).Any();
        var names = parts.ToDictionary(part => part, part =>
        {
            var words = new[] { hasLabels ? part.GetLabel() : null, part.Location.GetName() }.OfType<string>().ToArray();
            return words.Length == 0 ? null : string.Join(" on ", words);
        });

        if (hasNames)
            return names;

        Distinguish(names, FindSides);
        Distinguish(names, FindHeights);
        Distinguish(names, FindSizes);
        return names;
    }

    /// <summary> Adds a word to parts with the same name, if it tells at least some of them apart. </summary>
    private static void Distinguish(Dictionary<ModelPart, string?> names, Func<ModelPart[], Func<ModelPart, string?>?> find)
    {
        foreach (var group in names.Where(item => item.Value != null && item.Key.Location.HasBounds)
                     .GroupBy(item => item.Value!, item => item.Key).Where(group => group.Skip(1).Any()).ToArray())
            if (find([.. group]) is { } getWord)
                foreach (var part in group)
                    if (getWord(part) is { } word)
                        names[part] = $"{group.Key}, {word}";
    }

    private static Func<ModelPart, string?>? FindSides(ModelPart[] parts)
    {
        // A side only means something if there is a part on the other one.
        return parts.Any(part => GetSide(part) == "left") && parts.Any(part => GetSide(part) == "right") ? GetSide : null;

        static string? GetSide(ModelPart part)
            => part.Location.Center.X switch
            {
                > MinimumDistance => "left",
                < -MinimumDistance => "right",
                _ => null
            };
    }

    private static Func<ModelPart, string?>? FindHeights(ModelPart[] parts)
    {
        var sorted = parts.OrderBy(part => part.Location.Center.Y).ToArray();
        var (lower, upper) = sorted.Zip(sorted.Skip(1)).MaxBy(pair => pair.Second.Location.Center.Y - pair.First.Location.Center.Y);
        // Large parts that overlap for the most part would only confuse with such a name.
        var minimum = Math.Max(MinimumDistance, parts.Average(part => part.Location.Size) / 2);
        if (upper.Location.Center.Y - lower.Location.Center.Y < minimum)
            return null;

        var border = upper.Location.Center.Y;
        return part => part.Location.Center.Y >= border ? "upper" : "lower";
    }

    private static Func<ModelPart, string?>? FindSizes(ModelPart[] parts)
    {
        var sorted = parts.OrderBy(part => part.Location.Size).ToArray();
        var (smaller, larger) = sorted.Zip(sorted.Skip(1)).MaxBy(pair => pair.Second.Location.Size / Math.Max(pair.First.Location.Size, 0.001f));
        if (larger.Location.Size < Math.Max(smaller.Location.Size, 0.001f) * MinimumSizeRatio)
            return null;

        var border = larger.Location.Size;
        return part => part.Location.Size >= border ? "large" : "small";
    }
}
