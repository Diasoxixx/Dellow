using Dellow.Services.ClippingFix;

namespace Dellow.Services.BodySwap;

/// <param name="Position"> A place on the skin. </param>
/// <param name="Move"> How far the skin moves there. </param>
internal readonly record struct SkinMove(Vector3 Position, Vector3 Move);

/// <summary>
/// Spreads the moves of the skin into the space around it. Close to the skin, everything moves like the skin below it. The
/// farther away it is, the more of the skin it follows, so that loose clothes keep their folds.
/// </summary>
internal sealed class MoveField
{
    // What is this close to the skin or closer follows only what is right below it.
    private const float SmallestWidth = 0.007f;
    // How much wider that gets with the distance to the skin.
    private const float WidthGrowth = 0.45f;
    private const float SlopeDamping = 0.15f;
    // Clothes that hang freely do not have to follow at all.
    private const float FallStart = 0.06f;
    private const float FallEnd = 0.35f;
    // The two sides of the body meet here.
    private const float Middle = 0.0003f;

    // The size of the cells that are put together, how far to look, and up to which distance from the skin to do so.
    private static readonly (float Cell, float Reach, float End)[] Settings =
        [(0.004f, 0.035f, 0.014f), (0.015f, 0.1f, 0.045f), (0.04f, FallEnd + 0.05f, float.MaxValue)];

    private readonly (SkinMove[] Moves, float[] Areas, PointGrid Grid)[] _levels;

    /// <param name="moves"> For the side where the first axis is positive. The other one is the same. </param>
    public MoveField(IEnumerable<SkinMove> moves)
    {
        var both = moves.SelectMany(move => move.Position.X < Middle
            ? [new SkinMove(move.Position with { X = 0f }, move.Move with { X = 0f })]
            : (SkinMove[])[move, new SkinMove(Mirror(move.Position), Mirror(move.Move))]).ToArray();
        _levels = Array.ConvertAll(Settings, setting =>
        {
            // Some parts of a body have a lot more points than others, which must not count more because of that.
            var thinned = both.GroupBy(move => GetCell(move.Position, setting.Cell)).Select(group => new SkinMove(
                group.Aggregate(Vector3.Zero, (sum, move) => sum + move.Position) / group.Count(),
                group.Aggregate(Vector3.Zero, (sum, move) => sum + move.Move) / group.Count())).ToArray();
            var positions = Array.ConvertAll(thinned, move => move.Position);
            var grid = new PointGrid(positions, setting.Reach);
            var areas = Array.ConvertAll(positions, position =>
            {
                var around = 0f;
                var width = 2.5f * setting.Cell;
                grid.Visit(position, (_, distance) => around += MathF.Max(0f, 1f - distance / (width * width)));
                return 1f / around;
            });
            return (thinned, areas, grid);
        });
    }

    public Vector3 GetMove(Vector3 position)
    {
        var nearest = float.MaxValue;
        var level = 0;
        for (; level < _levels.Length && nearest == float.MaxValue; ++level)
            _levels[level].Grid.Visit(position, (_, distance) => nearest = MathF.Min(nearest, distance));
        nearest = MathF.Sqrt(nearest);
        if (nearest >= FallEnd)
            return Vector3.Zero;

        for (level = Math.Max(level - 1, 0); nearest >= Settings[level].End; ++level)
        {
        }

        var result = GetMove(position, level);
        // The next level takes over slowly, so that there is no edge.
        var start = Settings[level].End * 0.7f;
        if (nearest > start && level + 1 < _levels.Length)
            result = Vector3.Lerp(result, GetMove(position, level + 1), (nearest - start) / (Settings[level].End - start));
        return result * (1f - Smooth((nearest - FallStart) / (FallEnd - FallStart)));
    }

    private Vector3 GetMove(Vector3 position, int number)
    {
        const int size = 4;
        var (moves, areas, grid) = _levels[number];
        var near = new List<(int Index, float Distance)>();
        var smallest = float.MaxValue;
        grid.Visit(position, (index, distance) =>
        {
            near.Add((index, distance));
            smallest = MathF.Min(smallest, distance);
        });
        var width = MathF.Max(SmallestWidth, MathF.Sqrt(smallest) * WidthGrowth);
        var sums = new LeastSquares(stackalloc double[size * size], stackalloc Vector3[size]);
        Span<float> row = stackalloc float[size];
        foreach (var (index, distance) in near)
        {
            var weight = MathF.Exp((smallest - distance) / (2f * width * width)) * areas[index];
            if (weight < 1e-5f)
                continue;

            var offset = (moves[index].Position - position) / width;
            (row[0], row[1], row[2], row[3]) = (1f, offset.X, offset.Y, offset.Z);
            sums.Add(row, moves[index].Move, weight);
        }

        if (near.Count == 0)
            return Vector3.Zero;

        Span<Vector3> result = stackalloc Vector3[1];
        sums.Solve([0f, SlopeDamping, SlopeDamping, SlopeDamping], result);
        return result[0];
    }

    /// <summary> Goes from zero to one without a sharp start or end. </summary>
    public static float Smooth(float share)
    {
        share = Math.Clamp(share, 0f, 1f);
        return share * share * (3f - 2f * share);
    }

    private static Vector3 Mirror(Vector3 value)
        => value with { X = -value.X };

    private static (int X, int Y, int Z) GetCell(Vector3 place, float size)
        => ((int)MathF.Floor(place.X / size), (int)MathF.Floor(place.Y / size), (int)MathF.Floor(place.Z / size));
}
