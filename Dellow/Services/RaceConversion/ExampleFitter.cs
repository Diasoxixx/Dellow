using System.Runtime.InteropServices;
using Penumbra.GameData.Data;
using Vertex = Dellow.Services.RaceConversion.RacialModelDeformer.Vertex;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Learns from the game what reshaping with the bones alone gets wrong, such as the shape of the head or the chest. Many
/// unmodded models exist for both races. Their versions share textures, so points with the same texture coordinates belong
/// together, and the distance between them is what is still missing.
/// </summary>
public sealed class ExampleFitter
{
    private const int MinimumMatches = 50;
    private const int TestedMatches = 300;
    private const float MaximumDistance = 0.08f;
    private const float CellSize = 0.025f;
    private const float Smoothness = 0.02f;
    private const float UvCellSize = 1f / 512f;

    // Only worth it if the models that were not used for learning clearly get closer to the ones of the game.
    private const float MaximumRemainingError = 0.85f;
    private const float MinimumError = 0.0005f;

    private readonly record struct Match(Vector3 Position, Vector3 Offset);

    /// <summary> Several cells next to each other in memory, so that the processor can compare a point with all at once. </summary>
    private readonly record struct Block(Vector<float> X, Vector<float> Y, Vector<float> Z,
        Vector<float> OffsetX, Vector<float> OffsetY, Vector<float> OffsetZ);

    // Fills up the last block. So far away that it does not count.
    private static readonly Match EmptyCell = new(new Vector3(1e6f), Vector3.Zero);

    private readonly Block[] _blocks;

    private ExampleFitter(IEnumerable<List<Match>> examples)
    {
        // There can be hundreds of thousands of points, so only the sum of each cell is kept.
        var numbers = new Dictionary<(int, int, int), int>();
        var cells = new List<(Vector3 Position, Vector3 Offset, int Count)>();
        foreach (var matches in examples)
            foreach (var match in matches)
            {
                ref var number = ref CollectionsMarshal.GetValueRefOrAddDefault(numbers, ToCell(match.Position), out var isKnown);
                if (!isKnown)
                {
                    number = cells.Count;
                    cells.Add(default);
                }

                ref var cell = ref CollectionsMarshal.AsSpan(cells)[number];
                cell = (cell.Position + match.Position, cell.Offset + match.Offset, cell.Count + 1);
            }

        _blocks = cells.Select(cell => new Match(cell.Position / cell.Count, cell.Offset / cell.Count))
            .Chunk(Vector<float>.Count)
            .Select(ToBlock)
            .ToArray();
    }

    private static Block ToBlock(Match[] cells)
    {
        return new Block(Get(cell => cell.Position.X), Get(cell => cell.Position.Y), Get(cell => cell.Position.Z),
            Get(cell => cell.Offset.X), Get(cell => cell.Offset.Y), Get(cell => cell.Offset.Z));

        Vector<float> Get(Func<Match, float> getValue)
            => new(Enumerable.Range(0, Vector<float>.Count)
                .Select(i => getValue(i < cells.Length ? cells[i] : EmptyCell)).ToArray());
    }

    /// <summary> Returns null if there are not enough examples, or if they do not agree with each other. </summary>
    /// <param name="examples"> Unmodded models that were reshaped, and what they look like on the new race. </param>
    public static ExampleFitter? Create(IEnumerable<(IReadOnlyList<Vertex> Reshaped, IReadOnlyList<Vertex> Real)> examples)
    {
        var matches = examples.Select(example => FindMatches(example.Reshaped, example.Real))
            .Where(found => found.Count >= MinimumMatches).ToArray();
        if (matches.Length < 2)
            return null;

        var (before, after) = (0f, 0f);
        for (var i = 0; i < matches.Length; ++i)
        {
            var others = new ExampleFitter(matches.Where((_, j) => j != i));
            var step = Math.Max(1, matches[i].Count / TestedMatches);
            var tested = matches[i].Where((_, j) => j % step == 0).ToArray();
            before += tested.Average(match => match.Offset.Length());
            after += tested.Average(match => (match.Offset - others.GetOffset(match.Position)).Length());
        }

        PluginLog.Debug(
            $"Compared {matches.Length} unmodded models: {before / matches.Length * 1000f:F1} mm off, {after / matches.Length * 1000f:F1} mm after fitting.");
        return before / matches.Length < MinimumError || after > before * MaximumRemainingError
            ? null
            : new ExampleFitter(matches);
    }

    /// <param name="turn"> How directions change at the position, so that light still falls on the surface correctly. </param>
    public Vector3 Move(Vector3 position, out TransformMatrix turn)
    {
        var offset = GetOffset(position, out var x, out var y, out var z);
        turn = new TransformMatrix(Vector3.UnitX + x, Vector3.UnitY + y, Vector3.UnitZ + z, Vector3.Zero);
        return position + offset;
    }

    private Vector3 GetOffset(Vector3 position)
        => GetOffset(position, out _, out _, out _);

    /// <summary> The weighted average of all cells, and how much it changes along each axis. </summary>
    private Vector3 GetOffset(Vector3 position, out Vector3 x, out Vector3 y, out Vector3 z)
    {
        var (pointX, pointY, pointZ) = (new Vector<float>(position.X), new Vector<float>(position.Y), new Vector<float>(position.Z));
        var smoothness = new Vector<float>(Smoothness * Smoothness);
        Vector<float> total = default, slopeX = default, slopeY = default, slopeZ = default;
        Vector<float> sumX = default, sumY = default, sumZ = default;
        Vector<float> xx = default, xy = default, xz = default;
        Vector<float> yx = default, yy = default, yz = default;
        Vector<float> zx = default, zy = default, zz = default;
        foreach (ref readonly var block in _blocks.AsSpan())
        {
            var (differenceX, differenceY, differenceZ) = (pointX - block.X, pointY - block.Y, pointZ - block.Z);
            var distance = differenceX * differenceX + differenceY * differenceY + differenceZ * differenceZ + smoothness;
            var weight = Vector<float>.One / (distance * distance);
            total += weight;
            sumX += block.OffsetX * weight;
            sumY += block.OffsetY * weight;
            sumZ += block.OffsetZ * weight;

            var factor = weight * -4f / distance;
            var (changeX, changeY, changeZ) = (differenceX * factor, differenceY * factor, differenceZ * factor);
            slopeX += changeX;
            slopeY += changeY;
            slopeZ += changeZ;
            xx += block.OffsetX * changeX;
            xy += block.OffsetY * changeX;
            xz += block.OffsetZ * changeX;
            yx += block.OffsetX * changeY;
            yy += block.OffsetY * changeY;
            yz += block.OffsetZ * changeY;
            zx += block.OffsetX * changeZ;
            zy += block.OffsetY * changeZ;
            zz += block.OffsetZ * changeZ;
        }

        var all = Vector.Sum(total);
        var result = Sum(sumX, sumY, sumZ) / all;
        x = (Sum(xx, xy, xz) - result * Vector.Sum(slopeX)) / all;
        y = (Sum(yx, yy, yz) - result * Vector.Sum(slopeY)) / all;
        z = (Sum(zx, zy, zz) - result * Vector.Sum(slopeZ)) / all;
        return result;

        static Vector3 Sum(Vector<float> first, Vector<float> second, Vector<float> third)
            => new(Vector.Sum(first), Vector.Sum(second), Vector.Sum(third));
    }

    private static List<Match> FindMatches(IReadOnlyList<Vertex> reshaped, IReadOnlyList<Vertex> real)
    {
        // The points of each cell are next to each other, because this goes through them millions of times.
        var points = new (Vector2 Uv, Vector3 Position)[real.Count];
        var cells = new Dictionary<(int, int), (int Start, int Count)>();
        foreach (var vertex in real)
            ++CollectionsMarshal.GetValueRefOrAddDefault(cells, ToCell(vertex.Uv), out _).Count;
        var start = 0;
        foreach (var key in cells.Keys)
        {
            ref var cell = ref CollectionsMarshal.GetValueRefOrNullRef(cells, key);
            (cell.Start, start, cell.Count) = (start, start + cell.Count, 0);
        }

        foreach (var vertex in real)
        {
            ref var cell = ref CollectionsMarshal.GetValueRefOrNullRef(cells, ToCell(vertex.Uv));
            points[cell.Start + cell.Count++] = (vertex.Uv, vertex.Position);
        }

        var result = new List<Match>();
        foreach (var vertex in reshaped)
        {
            var (x, y) = ToCell(vertex.Uv);
            var closest = Vector3.Zero;
            var minimum = MaximumDistance;
            // Mirrored parts have the same texture coordinates, so the closest point counts.
            for (var i = -1; i <= 1; ++i)
                for (var j = -1; j <= 1; ++j)
                {
                    if (!cells.TryGetValue((x + i, y + j), out var cell))
                        continue;

                    foreach (ref readonly var point in points.AsSpan(cell.Start, cell.Count))
                    {
                        var distance = Vector3.Distance(point.Position, vertex.Position);
                        if (distance >= minimum || Vector2.Distance(point.Uv, vertex.Uv) > UvCellSize)
                            continue;

                        minimum = distance;
                        closest = point.Position;
                    }
                }

            if (minimum < MaximumDistance)
                result.Add(new Match(vertex.Position, closest - vertex.Position));
        }

        // Models that were made separately for each race say nothing about the race.
        return result.Count * 2 >= reshaped.Count ? result : [];
    }

    private static (int, int) ToCell(Vector2 uv)
        => ((int)MathF.Floor(uv.X / UvCellSize), (int)MathF.Floor(uv.Y / UvCellSize));

    private static (int, int, int) ToCell(Vector3 position)
        => ((int)MathF.Floor(position.X / CellSize), (int)MathF.Floor(position.Y / CellSize),
            (int)MathF.Floor(position.Z / CellSize));
}
