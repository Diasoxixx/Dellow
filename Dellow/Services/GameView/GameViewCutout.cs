using System.Globalization;

namespace Dellow.Services.GameView;

/// <summary> How the character can be told apart from the wall behind it. </summary>
internal enum GameViewCutoutKind
{
    /// <summary> Not at all, so the wall of the game stays. </summary>
    None,

    /// <summary> The picture is transparent where nothing is. </summary>
    Opacity,

    /// <summary> Another picture that the game makes on the way has something only where the character is. </summary>
    Buffers
}

/// <param name="Solid"> The number of the picture that has the character in it. Only for <see cref="GameViewCutoutKind.Buffers"/>. </param>
/// <param name="SolidLow"> Where nothing is, all of its numbers are from this to <paramref name="SolidHigh"/>. </param>
/// <param name="HasPositions"> Whether the first one says where each point is, as seen by the camera. </param>
/// <param name="Soft"> The number of another one that adds what the first one lacks, such as thin hair, or -1. </param>
internal readonly record struct GameViewCutout(GameViewCutoutKind Kind, int Solid = -1, Vector4 SolidLow = default,
    Vector4 SolidHigh = default, bool HasPositions = false, int Soft = -1, Vector4 SoftLow = default, Vector4 SoftHigh = default)
{
    // Everything smaller is only rounding. It has to be tiny, since distances are stored as very small numbers.
    private const float Rounding = 0.00002f;
    // Where nothing is, the game writes that it is very far away.
    private const float FarAway = -1000f;
    // This share of the wall can have other numbers at each end, as the character moves.
    private const float Outliers = 0.02f;

    // The character moves a bit between the two pictures that are compared.
    private const float MinimumEmpty = 0.95f;
    private const float MinimumFilled = 0.8f;
    private const float MinimumChange = 0.15f;
    private const float MaximumOpacity = 0.1f;
    // Fewer points than this can be a coincidence.
    private const float SmallestShare = 0.01f;

    /// <summary>
    /// Looks for the picture that says where each point is, as seen by the camera. It tells right away where nothing is, however
    /// the camera and the character move. Returns null if there is none, or if only the character or only the wall can be seen.
    /// </summary>
    public static GameViewCutout? FindPositions(IReadOnlyList<Vector4[]?> buffers)
    {
        foreach (var (number, buffer) in buffers.Index())
        {
            if (buffer == null)
                continue;

            var far = buffer.Min(value => value.Z);
            if (!(far < FarAway))
                continue;

            // The game puts everything that is not there at the same distance.
            var empty = buffer.Count(value => value.Z == far);
            var near = buffer.Count(value => value.Z is > FarAway and < 0f);
            var smallest = buffer.Length * SmallestShare;
            if (empty < smallest || near < smallest || empty + near < buffer.Length * MinimumEmpty)
                continue;

            var low = new Vector4(float.MinValue);
            var high = new Vector4(float.MaxValue) { Z = far / 2f };
            return new GameViewCutout(GameViewCutoutKind.Buffers, number, low, high, true);
        }

        return null;
    }

    /// <summary>
    /// Compares the picture with two different walls. What changed is the wall, and the rest is the character.
    /// Returns null if one of them can hardly be seen, so that nothing can be said.
    /// </summary>
    /// <param name="dark"> The points of the picture with nothing as the wall. </param>
    /// <param name="bright"> The same points with the bright wall. </param>
    /// <param name="buffers"> The same points of the other pictures, or null for the ones that cannot be used. </param>
    public static GameViewCutout? Find(ReadOnlySpan<Vector4> dark, ReadOnlySpan<Vector4> bright, IReadOnlyList<Vector4[]?> buffers,
        out string report)
    {
        var isWall = new bool[dark.Length];
        var (count, before, after) = (0, Vector4.Zero, Vector4.Zero);
        for (var i = 0; i < isWall.Length; ++i)
        {
            var change = Vector4.Abs(bright[i] - dark[i]);
            isWall[i] = MathF.Max(change.X, MathF.Max(change.Y, change.Z)) > MinimumChange;
            if (!isWall[i])
                continue;
            ++count;
            before += dark[i];
            after += bright[i];
        }

        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"wall {count} of {isWall.Length}"));
        var smallest = isWall.Length * SmallestShare;
        if (count < smallest || isWall.Length - count < smallest)
        {
            text.Append(string.Create(CultureInfo.InvariantCulture, $", first point {dark[0]:0.00} and {bright[0]:0.00}"));
            report = text.ToString();
            return null;
        }

        text.Append(string.Create(CultureInfo.InvariantCulture, $", {before / count:0.00} and {after / count:0.00}"));
        var results = new List<(int Number, Vector4 Low, Vector4 High, bool[] IsFilled, float EmptyShare, float FilledShare, bool IsSteady)>();
        foreach (var (number, buffer) in buffers.Index())
        {
            if (buffer == null || buffer.Length != isWall.Length)
                continue;

            var (low, high, isSteady) = FindRange(buffer, isWall, true);
            var isFilled = Array.ConvertAll(buffer, value => IsFilled(value, low, high));
            var (emptyShare, filledShare) = Rate(isWall, isFilled);
            // Some colors are the same everywhere, also on the character. The others can still tell something.
            if (!isSteady || filledShare <= 0f)
            {
                (low, high, isSteady) = FindRange(buffer, isWall, false);
                isFilled = Array.ConvertAll(buffer, value => IsFilled(value, low, high));
                (emptyShare, filledShare) = Rate(isWall, isFilled);
            }

            results.Add((number, low, high, isFilled, emptyShare, filledShare, isSteady));
            var range = isSteady ? "steady" : string.Create(CultureInfo.InvariantCulture, $"{low:0.###} to {high:0.###}");
            text.Append(string.Create(CultureInfo.InvariantCulture,
                $"; {number}: {range} {emptyShare:0.00} {filledShare:0.00}"));
        }

        if ((before / count).W < MaximumOpacity)
        {
            report = $"{text}; uses the opacity";
            return new GameViewCutout(GameViewCutoutKind.Opacity);
        }

        // Positions do not depend on the camera or on the light.
        var solid = results.Where(item => item.EmptyShare >= MinimumEmpty)
            .OrderByDescending(item => IsFarAway(item.High) && item.FilledShare >= MinimumFilled)
            .ThenByDescending(item => item.IsSteady && item.FilledShare >= MinimumFilled)
            .ThenByDescending(item => item.FilledShare).FirstOrDefault();
        if (solid.IsFilled == null || solid.FilledShare < MinimumFilled / 2f)
        {
            report = $"{text}; nothing fits";
            return new GameViewCutout(GameViewCutoutKind.None);
        }

        var result = new GameViewCutout(GameViewCutoutKind.Buffers, solid.Number, solid.Low, solid.High, IsFarAway(solid.High));
        var best = solid.FilledShare;
        foreach (var other in results.Where(item => item.Number != solid.Number && item.IsSteady))
        {
            var (emptyShare, filledShare) = Rate(isWall, other.IsFilled.Zip(solid.IsFilled, (a, b) => a || b).ToArray());
            if (emptyShare < MinimumEmpty || filledShare <= best + 0.005f)
                continue;
            best = filledShare;
            result = result with { Soft = other.Number, SoftLow = other.Low, SoftHigh = other.High };
        }

        report = string.Create(CultureInfo.InvariantCulture, $"{text}; uses {result.Solid} and {result.Soft} with {best:0.00}");
        return best >= MinimumFilled ? result : new GameViewCutout(GameViewCutoutKind.None);
    }

    private static bool IsFilled(Vector4 value, Vector4 low, Vector4 high)
        => value.X < low.X || value.Y < low.Y || value.Z < low.Z || value.W < low.W
           || value.X > high.X || value.Y > high.Y || value.Z > high.Z || value.W > high.W;

    /// <summary> How much of the wall is empty and how much of the character is not, from zero to one. </summary>
    private static (float Empty, float Filled) Rate(bool[] isWall, bool[] isFilled)
    {
        var (walls, empty, filled) = (0, 0, 0);
        for (var i = 0; i < isWall.Length; ++i)
        {
            if (isWall[i])
                ++walls;
            if (isWall[i] && !isFilled[i])
                ++empty;
            if (!isWall[i] && isFilled[i])
                ++filled;
        }

        return ((float)empty / walls, (float)filled / (isWall.Length - walls));
    }

    private static bool IsFarAway(Vector4 high)
        => high.Z < FarAway;

    /// <summary> Which numbers nearly all of the wall has. </summary>
    /// <remarks>
    /// A wall is not one number everywhere in every picture. But if one of the colors is, it is enough to look at that: it is
    /// something like "nothing is here", and stays the same when the camera moves.
    /// </remarks>
    private static (Vector4 Low, Vector4 High, bool IsSteady) FindRange(Vector4[] values, bool[] isWall,
        bool onlySteady)
    {
        var walls = values.Where((_, i) => isWall[i]).ToArray();
        var (low, high) = (Vector4.Zero, Vector4.Zero);
        var steady = new bool[4];
        for (var channel = 0; channel < 4; ++channel)
        {
            var numbers = walls.Select(value => value[channel]).Order().ToArray();
            var left = (int)(numbers.Length * Outliers);
            var (first, last) = (numbers[left], numbers[numbers.Length - 1 - left]);
            steady[channel] = first == last;
            var margin = (last - first) * 0.05f + Rounding;
            low[channel] = first - margin;
            high[channel] = last + margin;
        }

        // The last one is often 1 everywhere, also on the character.
        var isSteady = onlySteady && (steady[0] || steady[1] || steady[2]);
        for (var channel = 0; isSteady && channel < 4; ++channel)
            if (!steady[channel])
                (low[channel], high[channel]) = (float.MinValue, float.MaxValue);

        return (low, high, isSteady);
    }
}
