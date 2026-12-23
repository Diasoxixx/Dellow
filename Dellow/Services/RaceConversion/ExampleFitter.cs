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

    private readonly Match[] _cells;

    private ExampleFitter(IEnumerable<Match> matches)
        => _cells = matches.GroupBy(match => ToCell(match.Position))
            .Select(group => new Match(Average(group.Select(match => match.Position)),
                Average(group.Select(match => match.Offset))))
            .ToArray();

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
            var others = new ExampleFitter(matches.Where((_, j) => j != i).SelectMany(found => found));
            var step = Math.Max(1, matches[i].Count / TestedMatches);
            var tested = matches[i].Where((_, j) => j % step == 0).ToArray();
            before += tested.Average(match => match.Offset.Length());
            after += tested.Average(match => (match.Offset - others.GetOffset(match.Position)).Length());
        }

        PluginLog.Debug(
            $"Compared {matches.Length} unmodded models: {before / matches.Length * 1000f:F1} mm off, {after / matches.Length * 1000f:F1} mm after fitting.");
        return before / matches.Length < MinimumError || after > before * MaximumRemainingError
            ? null
            : new ExampleFitter(matches.SelectMany(found => found));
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
        (x, y, z) = (Vector3.Zero, Vector3.Zero, Vector3.Zero);
        var slope = Vector3.Zero;
        var sum = Vector3.Zero;
        var total = 0f;
        foreach (var cell in _cells)
        {
            var difference = position - cell.Position;
            var distance = difference.LengthSquared() + Smoothness * Smoothness;
            var weight = 1f / (distance * distance);
            sum += cell.Offset * weight;
            total += weight;

            var change = difference * (-4f * weight / distance);
            slope += change;
            x += cell.Offset * change.X;
            y += cell.Offset * change.Y;
            z += cell.Offset * change.Z;
        }

        var result = sum / total;
        x = (x - result * slope.X) / total;
        y = (y - result * slope.Y) / total;
        z = (z - result * slope.Z) / total;
        return result;
    }

    private static List<Match> FindMatches(IReadOnlyList<Vertex> reshaped, IReadOnlyList<Vertex> real)
    {
        var cells = real.ToLookup(vertex => ToCell(vertex.Uv), vertex => (vertex.Uv, vertex.Position));
        var result = new List<Match>();
        foreach (var vertex in reshaped)
        {
            var (x, y) = ToCell(vertex.Uv);
            var closest = Vector3.Zero;
            var minimum = MaximumDistance;
            // Mirrored parts have the same texture coordinates, so the closest point counts.
            for (var i = -1; i <= 1; ++i)
                for (var j = -1; j <= 1; ++j)
                    foreach (var (uv, position) in cells[(x + i, y + j)])
                    {
                        var distance = Vector3.Distance(position, vertex.Position);
                        if (distance >= minimum || Vector2.Distance(uv, vertex.Uv) > UvCellSize)
                            continue;

                        minimum = distance;
                        closest = position;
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

    private static Vector3 Average(IEnumerable<Vector3> values)
    {
        var (sum, count) = (Vector3.Zero, 0);
        foreach (var value in values)
        {
            sum += value;
            ++count;
        }

        return sum / count;
    }
}
