using Penumbra.GameData.Enums;

namespace Dellow.Services.LookTools;

/// <summary> Finds the main colors of a picture, and turns them into dyes for an outfit. </summary>
public static class PictureColors
{
    public const int MaximumColors = 5;
    private const int MaximumSamples = 12000;
    private const int GroupCount = 10;
    private const int Rounds = 16;
    private const byte SmallestOpacity = 128;
    // Colors closer than this look like the same one in another light.
    private const float SmallestDistance = 0.09f;
    // Less than this is a detail that nobody would name.
    private const float SmallestShare = 0.015f;
    // What a picture is about is rarely at its edge.
    private const float EdgeWeight = 0.35f;
    // Strong colors are noticed more than gray ones that cover the same area.
    private const float ChromaWeight = 6f;

    /// <summary> Which of the colors a piece gets for its first and second dye. </summary>
    private static readonly Dictionary<EquipSlot, (int First, int Second)> Places = new()
    {
        [EquipSlot.Head] = (1, 2),
        [EquipSlot.Body] = (0, 1),
        [EquipSlot.Hands] = (0, 2),
        [EquipSlot.Legs] = (1, 0),
        [EquipSlot.Feet] = (2, 0),
        [EquipSlot.MainHand] = (0, 3),
        [EquipSlot.OffHand] = (0, 3)
    };

    private static readonly (int First, int Second) PlaceOfAccessories = (3, 4);

    /// <summary> The colors that stand out, the most important one first. </summary>
    /// <param name="pixels"> Four bytes for each: red, green, blue and opacity. </param>
    public static IReadOnlyList<Vector3> Find(ReadOnlySpan<byte> pixels, int width, int height)
    {
        var step = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt((float)width * height / MaximumSamples)));
        var samples = new List<(Vector3 Color, float Weight)>();
        for (var y = step / 2; y < height; y += step)
        for (var x = step / 2; x < width; x += step)
        {
            var index = (y * width + x) * 4;
            if (pixels[index + 3] < SmallestOpacity)
                continue;

            var fromMiddle = Math.Max(MathF.Abs(2f * x / width - 1f), MathF.Abs(2f * y / height - 1f));
            samples.Add((ToLab(new Vector3(pixels[index], pixels[index + 1], pixels[index + 2]) / 255f),
                1f - (1f - EdgeWeight) * fromMiddle * fromMiddle));
        }

        if (samples.Count == 0)
            return [];

        var groups = Group(samples);
        var total = groups.Sum(group => group.Weight);
        var result = new List<Vector3>();
        foreach (var (color, weight) in groups.Where(group => group.Weight >= total * SmallestShare)
                     .OrderByDescending(group => group.Weight * (1f + ChromaWeight * new Vector2(group.Color.Y, group.Color.Z).Length())))
            if (result.Count < MaximumColors && result.All(other => Vector3.Distance(other, color) >= SmallestDistance))
                result.Add(color);
        return result.Select(FromLab).ToArray();
    }

    /// <summary> The closest dye of each color. No dye is in it twice. </summary>
    public static IReadOnlyList<GameDye> FindDyes(IEnumerable<Vector3> colors, IReadOnlyList<GameDye> dyes)
    {
        var known = dyes.Select(dye => (Dye: dye, Color: ToLab(dye.Color))).ToArray();
        return known.Length == 0 ? [] : colors.Select(ToLab).Select(color => known.MinBy(item => Vector3.DistanceSquared(item.Color, color)).Dye)
            .Distinct().ToArray();
    }

    /// <param name="turn"> Each number up to the count of dyes gives them to other pieces. </param>
    public static ColorSet CreateSet(string name, IReadOnlyList<GameDye> dyes, IEnumerable<EquipSlot> worn, int turn = 0)
    {
        return new ColorSet
        {
            Name = name,
            Dyes = worn.ToDictionary(slot => slot, slot =>
            {
                var (first, second) = Places.GetValueOrDefault(slot, PlaceOfAccessories);
                return new DyePair(Get(first), Get(second));
            })
        };

        byte Get(int place)
            => dyes[(place + turn) % dyes.Count].Id;
    }

    /// <summary> Puts similar colors together. The same picture always gives the same groups. </summary>
    private static (Vector3 Color, float Weight)[] Group(List<(Vector3 Color, float Weight)> samples)
    {
        // Starts with colors that are far away from each other, so that small areas with another color are not lost.
        var total = samples.Sum(sample => sample.Weight);
        var centers = new List<Vector3> { samples.Aggregate(Vector3.Zero, (sum, sample) => sum + sample.Color * sample.Weight) / total };
        var distances = samples.Select(sample => Vector3.DistanceSquared(sample.Color, centers[0])).ToArray();
        while (centers.Count < GroupCount)
        {
            var farthest = distances.Index().MaxBy(item => item.Item);
            if (farthest.Item < SmallestDistance * SmallestDistance / 4f)
                break;

            var center = samples[farthest.Index].Color;
            centers.Add(center);
            for (var i = 0; i < distances.Length; ++i)
                distances[i] = Math.Min(distances[i], Vector3.DistanceSquared(samples[i].Color, center));
        }

        var groups = new (Vector3 Color, float Weight)[centers.Count];
        for (var round = 0; round < Rounds; ++round)
        {
            Array.Clear(groups);
            foreach (var (color, weight) in samples)
            {
                var closest = 0;
                for (var i = 1; i < centers.Count; ++i)
                    if (Vector3.DistanceSquared(centers[i], color) < Vector3.DistanceSquared(centers[closest], color))
                        closest = i;
                groups[closest] = (groups[closest].Color + color * weight, groups[closest].Weight + weight);
            }

            for (var i = 0; i < groups.Length; ++i)
                if (groups[i].Weight > 0f)
                    centers[i] = groups[i].Color / groups[i].Weight;
        }

        return groups.Index().Where(group => group.Item.Weight > 0f).Select(group => (centers[group.Index], group.Item.Weight)).ToArray();
    }

    /// <summary> Into Oklab, where the distance between two colors is how different they look. </summary>
    private static Vector3 ToLab(Vector3 color)
    {
        var (r, g, b) = (ToLinear(color.X), ToLinear(color.Y), ToLinear(color.Z));
        var l = MathF.Cbrt(0.4122214708f * r + 0.5363325363f * g + 0.0514459929f * b);
        var m = MathF.Cbrt(0.2119034982f * r + 0.6806995451f * g + 0.1073969566f * b);
        var s = MathF.Cbrt(0.0883024619f * r + 0.2817188376f * g + 0.6299787005f * b);
        return new Vector3(0.2104542553f * l + 0.7936177850f * m - 0.0040720468f * s,
            1.9779984951f * l - 2.4285922050f * m + 0.4505937099f * s,
            0.0259040371f * l + 0.7827717662f * m - 0.8086757660f * s);

        static float ToLinear(float value)
            => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
    }

    private static Vector3 FromLab(Vector3 lab)
    {
        var l = Cube(lab.X + 0.3963377774f * lab.Y + 0.2158037573f * lab.Z);
        var m = Cube(lab.X - 0.1055613458f * lab.Y - 0.0638541728f * lab.Z);
        var s = Cube(lab.X - 0.0894841775f * lab.Y - 1.2914855480f * lab.Z);
        return new Vector3(ToDisplay(4.0767416621f * l - 3.3077115913f * m + 0.2309699292f * s),
            ToDisplay(-1.2684380046f * l + 2.6097574011f * m - 0.3413193965f * s),
            ToDisplay(-0.0041960863f * l - 0.7034186147f * m + 1.7076147010f * s));

        static float Cube(float value)
            => value * value * value;

        static float ToDisplay(float value)
            => Math.Clamp(value <= 0.0031308f ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f, 0f, 1f);
    }
}
