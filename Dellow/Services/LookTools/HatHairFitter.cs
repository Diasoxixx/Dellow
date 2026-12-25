using Dellow.Services.ClippingFix;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.LookTools;

/// <param name="Moves"> How far each point of a mesh moves. Only has the meshes that change. </param>
/// <param name="Before"> How much of the hair that is behind the hat comes through it, from zero to one. </param>
/// <param name="After"> The same with the new shape. </param>
/// <param name="Coverage"> How much of the top of the head is under the hat, from zero to one. </param>
public sealed record HatHairResult(IReadOnlyDictionary<MeshKey, Vector3[]> Moves, float Before, float After, float Coverage);

/// <summary>
/// Presses hair down so that it stays below a hat. The hat is looked at from the middle of the head, which tells how much room
/// there is in each direction. Hair that needs more than that is pulled in, and gets free again below the edge of the hat.
/// </summary>
public static class HatHairFitter
{
    // The directions are on a square that is folded around the head.
    private const int Resolution = 72;
    private const int CellCount = Resolution * Resolution;
    // Everything below is for a head of the usual size, where the outer corners of the eyes are this far from the middle.
    private const float UsualEyeWidth = 0.043f;
    // From the eyes to the middle of the head.
    private const float EyeDepth = 0.055f;
    private const float SmallestHead = 0.062f;
    private const float LargestHead = 0.12f;
    private const float SampleDistance = 0.0025f;
    private const float Margin = 0.0025f;
    // Hair closer to the hat than this gets thinner, so that its layers stay in order.
    private const float SoftDepth = 0.02f;
    private const float SkinMargin = 0.0015f;
    // Ribbons and feathers do not hold any hair back, so only what covers this much of its surroundings counts.
    private const float SurroundingAngle = 0.26f;
    private const float SmallestCover = 0.33f;
    // How quickly hair gets free again next to the hat, and where the hat has no influence anymore.
    private const float Flare = 1.4f;
    private const float FreeAngle = 0.55f;
    // The part of the head that a hat is worn on.
    private const float CrownHeight = 0.6f;
    private const float SmallestMove = 0.0001f;
    // A little more than from the middle of a cell to its corner.
    private const float CellRadius = 0.03f;

    private static readonly Vector3[] Directions = CreateDirections();
    private static readonly ParallelOptions Threads = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <param name="model"> The character with its hair and head gear. </param>
    /// <param name="hats"> The paths of the models that the hair has to stay below. </param>
    /// <param name="hair"> The path of the model of the hair. </param>
    /// <param name="kept"> For each mesh of the hair, the points that stay where they are. Meshes without any can be missing. </param>
    /// <returns> Null if there is no head gear or hair. </returns>
    public static HatHairResult? Fit(ViewerModel model, IReadOnlySet<string> hats, string hair,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? kept = null)
    {
        var hatMeshes = model.Meshes.Where(mesh => hats.Contains(mesh.ModelPath)).ToArray();
        var hairMeshes = model.Meshes.Where(mesh => string.Equals(mesh.ModelPath, hair, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hatMeshes.Length == 0 || hairMeshes.Length == 0)
            return null;

        var (center, scale) = FindHead(model, hairMeshes);
        var skin = FindSkin(model, center, scale);
        var room = FindRoom(hatMeshes, center, scale, skin);
        var hat = room.Index().Where(item => item.Item < float.MaxValue)
            .Select(item => (Direction: Directions[item.Index], Room: item.Item)).ToArray();
        var crown = Directions.Count(direction => direction.Y > CrownHeight);
        var coverage = hat.Count(item => item.Direction.Y > CrownHeight) / (float)crown;

        var moves = new Dictionary<MeshKey, Vector3[]>();
        var before = 0;
        var after = 0;
        var covered = 0;
        foreach (var mesh in hairMeshes)
        {
            var own = new Vector3[mesh.Vertices.Length];
            var still = kept?.GetValueOrDefault(mesh.MeshIndex) ?? new HashSet<int>();
            Parallel.For(0, own.Length, Threads, i => own[i] = still.Contains(i) ? Vector3.Zero : GetMove(mesh.Vertices[i].Position));
            foreach (var index in mesh.Indices.Distinct().Where(index => !still.Contains(index)))
            {
                var from = mesh.Vertices[index].Position - center;
                var limit = room[GetCell(Vector3.Normalize(from))];
                if (limit == float.MaxValue)
                    continue;

                ++covered;
                before += from.Length() > limit ? 1 : 0;
                after += (from + own[index]).Length() > limit ? 1 : 0;
            }

            if (own.Any(move => move != Vector3.Zero))
                moves[new MeshKey(mesh.ModelPath, mesh.MeshIndex)] = own;
        }

        return new HatHairResult(moves, before / (float)Math.Max(covered, 1), after / (float)Math.Max(covered, 1), coverage);

        Vector3 GetMove(Vector3 position)
        {
            var from = position - center;
            var length = from.Length();
            if (length < float.Epsilon)
                return Vector3.Zero;

            var direction = from / length;
            var limit = GetLimit(hat, direction) - Margin * scale;
            var soft = SoftDepth * scale;
            var start = limit - soft;
            if (length <= start)
                return Vector3.Zero;

            var target = limit - soft * MathF.Exp((start - length) / soft);
            // Hair below the skin leaves a bald spot at the edge of the hat.
            var cell = GetCell(direction);
            if (room[cell] == float.MaxValue)
                target = Math.Max(target, Math.Min(length, skin[cell] + SkinMargin * scale));
            return length - target < SmallestMove ? Vector3.Zero : direction * (target - length);
        }
    }

    /// <summary> How far away hair can be in a direction, which grows quickly next to the hat. </summary>
    private static float GetLimit((Vector3 Direction, float Room)[] hat, Vector3 direction)
    {
        var result = float.MaxValue;
        foreach (var (other, room) in hat)
        {
            // Close enough to the angle for the small ones that matter.
            var distance = Math.Max(Vector3.Distance(direction, other) - CellRadius, 0f);
            if (distance < FreeAngle)
                result = Math.Min(result, room * (1f + Flare * distance / (1f - distance / FreeAngle)));
        }

        return result;
    }

    /// <summary> The middle of the head at the height of the eyes, and how large the head is compared to the usual one. </summary>
    private static (Vector3 Center, float Scale) FindHead(ViewerModel model, IReadOnlyList<ViewerMesh> hair)
    {
        var eyes = GetPoints(model.Meshes.Where(mesh => mesh.Material.Surface == ViewerSurface.Eye)).ToArray();
        if (eyes.Length > 0)
        {
            var (minimum, maximum) = (eyes.Aggregate(Vector3.Min), eyes.Aggregate(Vector3.Max));
            var scale = (maximum.X - minimum.X) / 2f / UsualEyeWidth;
            var middle = (minimum + maximum) / 2f;
            return (middle with { Z = middle.Z - EyeDepth * scale }, scale);
        }

        // Without a face, the hair is the only thing that tells where the head is.
        const float eyesBelowTop = 0.11f;
        var top = GetPoints(hair).Max(point => point.Y);
        return (new Vector3(0f, top - eyesBelowTop, 0.03f), 1f);
    }

    /// <summary> How far the skin of the face is from the middle of the head in each direction, or zero where there is none. </summary>
    private static float[] FindSkin(ViewerModel model, Vector3 center, float scale)
    {
        var result = new float[CellCount];
        foreach (var point in Sample(model.Meshes.Where(mesh => mesh.Material.Surface == ViewerSurface.Face), scale))
        {
            var from = point - center;
            var length = from.Length();
            // Ears stand out, but there is hair below them.
            if (length < SmallestHead * scale / 2f || length > LargestHead * scale)
                continue;

            ref var cell = ref result[GetCell(from / length)];
            cell = Math.Max(cell, length);
        }

        return result;
    }

    /// <summary> How far away the hat is in each direction, or the largest number where there is none. </summary>
    private static float[] FindRoom(IEnumerable<ViewerMesh> hats, Vector3 center, float scale, float[] skin)
    {
        var all = new float[CellCount];
        Array.Fill(all, float.MaxValue);
        foreach (var point in Sample(hats, scale))
        {
            var from = point - center;
            var length = from.Length();
            if (length < float.Epsilon)
                continue;

            // What is inside of the head cannot be seen, so there has to be some other part of the hat that is.
            var index = GetCell(from / length);
            var head = Math.Max(skin[index], SmallestHead * scale);
            if (length > head - SkinMargin * scale)
                all[index] = Math.Min(all[index], Math.Max(length, head));
        }

        var result = (float[])all.Clone();
        var smallestDot = MathF.Cos(SurroundingAngle);
        Parallel.For(0, CellCount, Threads, i =>
        {
            if (all[i] == float.MaxValue)
                return;

            var (count, covered) = (0, 0);
            for (var j = 0; j < CellCount; ++j)
                if (Vector3.Dot(Directions[i], Directions[j]) >= smallestDot)
                {
                    ++count;
                    covered += all[j] == float.MaxValue ? 0 : 1;
                }

            if (covered < count * SmallestCover)
                result[i] = float.MaxValue;
        });
        return result;
    }

    private static IEnumerable<Vector3> GetPoints(IEnumerable<ViewerMesh> meshes)
        => meshes.SelectMany(mesh => mesh.Indices, (mesh, index) => mesh.Vertices[index].Position);

    /// <summary> Points on all triangles that are close enough together to not miss any direction. </summary>
    private static IEnumerable<Vector3> Sample(IEnumerable<ViewerMesh> meshes, float scale)
    {
        var distance = SampleDistance * scale;
        foreach (var mesh in meshes)
            for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                var (a, b, c) = (mesh.Vertices[mesh.Indices[i]].Position, mesh.Vertices[mesh.Indices[i + 1]].Position,
                    mesh.Vertices[mesh.Indices[i + 2]].Position);
                var longest = MathF.Sqrt(Math.Max(Vector3.DistanceSquared(a, b),
                    Math.Max(Vector3.DistanceSquared(b, c), Vector3.DistanceSquared(c, a))));
                var steps = Math.Clamp((int)MathF.Ceiling(longest / distance), 1, 256);
                for (var j = 0; j <= steps; ++j)
                    for (var k = 0; k <= steps - j; ++k)
                        yield return a + (b - a) * (j / (float)steps) + (c - a) * (k / (float)steps);
            }
    }

    private static Vector3[] CreateDirections()
    {
        var result = new Vector3[CellCount];
        for (var i = 0; i < CellCount; ++i)
        {
            var (x, z) = ((i % Resolution + 0.5f) / Resolution * 2f - 1f, (i / Resolution + 0.5f) / Resolution * 2f - 1f);
            var y = 1f - MathF.Abs(x) - MathF.Abs(z);
            if (y < 0f)
                (x, z) = (Fold(x, z), Fold(z, x));
            result[i] = Vector3.Normalize(new Vector3(x, y, z));
        }

        return result;
    }

    private static int GetCell(Vector3 direction)
    {
        direction /= MathF.Abs(direction.X) + MathF.Abs(direction.Y) + MathF.Abs(direction.Z);
        var (x, z) = (direction.X, direction.Z);
        if (direction.Y < 0f)
            (x, z) = (Fold(x, z), Fold(z, x));
        return GetIndex(z) * Resolution + GetIndex(x);

        static int GetIndex(float value)
            => Math.Clamp((int)((value + 1f) / 2f * Resolution), 0, Resolution - 1);
    }

    /// <summary> The lower half of all directions is on the corners of the square. </summary>
    private static float Fold(float value, float other)
        => (1f - MathF.Abs(other)) * (value < 0f ? -1f : 1f);
}
