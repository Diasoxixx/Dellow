using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Tails hang differently on each race, and the game has no data that leads from one to another. The unmodded tails show
/// where the bones of a race are, because the skin bends where two bones meet. This moves each part of a tail from the
/// bones of the old race to those of the new one.
/// </summary>
public static class TailFitter
{
    private const string BonePrefix = "n_sippo_";
    private const float MinimumLength = 1e-3f;

    private static bool IsTailBone(string bone)
        => bone.StartsWith(BonePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary> The matrix for each bone that moves the tail. Empty if the tails cannot be compared. </summary>
    public static IReadOnlyDictionary<string, TransformMatrix> GetMatrices(MdlFile from, MdlFile to)
    {
        var fromVertices = RacialModelDeformer.ReadVertices(from);
        var toVertices = RacialModelDeformer.ReadVertices(to);
        var bones = GetBones(fromVertices).Intersect(GetBones(toVertices)).Order(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, TransformMatrix>();
        if (bones.Length == 0 || FindJoints(fromVertices, bones) is not { } fromJoints
                              || FindJoints(toVertices, bones) is not { } toJoints)
            return result;

        // Thickness changes with the length of the whole tail, so that it stays even.
        var thickness = Math.Clamp(GetLength(toJoints) / GetLength(fromJoints), 0.5f, 2f);
        for (var i = 0; i < bones.Length; ++i)
            result[bones[i]] = Align(fromJoints[i], fromJoints[i + 1], toJoints[i], toJoints[i + 1], thickness);

        // The part inside of the body stays connected to the tail.
        foreach (var bone in fromVertices.SelectMany(vertex => vertex.Weights).Select(item => item.Bone).Distinct())
            if (!IsTailBone(bone))
                result[bone] = result[bones[0]];
        return result;
    }

    private static HashSet<string> GetBones(IEnumerable<RacialModelDeformer.Vertex> vertices)
        => vertices.SelectMany(vertex => vertex.Weights).Select(item => item.Bone).Where(IsTailBone).ToHashSet();

    /// <summary> The start of each bone, and the end of the last one. </summary>
    private static Vector3[]? FindJoints(IReadOnlyList<RacialModelDeformer.Vertex> vertices, string[] bones)
    {
        var centers = bones.Select(bone => GetCenter(vertices, vertex => vertex.GetWeight(bone))!.Value).ToArray();
        var result = new Vector3[bones.Length + 1];
        for (var i = 1; i < bones.Length; ++i)
        {
            var (last, next) = (bones[i - 1], bones[i]);
            result[i] = GetCenter(vertices, vertex => vertex.GetWeight(last) * vertex.GetWeight(next))
                        ?? (centers[i - 1] + centers[i]) / 2f;
        }

        // Bones start and end equally far from their center.
        result[^1] = bones.Length > 1 ? 2f * centers[^1] - result[^2] : centers[0];
        var start = GetCenter(vertices,
            vertex => vertex.GetWeight(bones[0]) * vertex.Weights.Where(item => !IsTailBone(item.Bone)).Sum(item => item.Weight));
        if (start == null && bones.Length == 1)
            return null;

        result[0] = start ?? 2f * centers[0] - result[1];
        return result.Zip(result.Skip(1), Vector3.Distance).Any(length => length < MinimumLength) ? null : result;
    }

    private static Vector3? GetCenter(IEnumerable<RacialModelDeformer.Vertex> vertices,
        Func<RacialModelDeformer.Vertex, float> getWeight)
    {
        var (sum, total) = (Vector3.Zero, 0f);
        foreach (var vertex in vertices)
        {
            var weight = getWeight(vertex);
            sum += vertex.Position * weight;
            total += weight;
        }

        return total > 0f ? sum / total : null;
    }

    private static float GetLength(Vector3[] joints)
        => joints.Zip(joints.Skip(1), Vector3.Distance).Sum();

    private static TransformMatrix Align(Vector3 fromStart, Vector3 fromEnd, Vector3 toStart, Vector3 toEnd, float thickness)
    {
        var from = Vector3.Normalize(fromEnd - fromStart);
        var to = Vector3.Normalize(toEnd - toStart);
        var stretch = Vector3.Distance(toStart, toEnd) / Vector3.Distance(fromStart, fromEnd);
        var rotation = GetRotation(from, to);

        var x = Turn(Vector3.UnitX);
        var y = Turn(Vector3.UnitY);
        var z = Turn(Vector3.UnitZ);
        return new TransformMatrix(x, y, z, toStart - (x * fromStart.X + y * fromStart.Y + z * fromStart.Z));

        Vector3 Turn(Vector3 axis)
            => Vector3.Transform(axis * thickness + from * (Vector3.Dot(axis, from) * (stretch - thickness)), rotation);
    }

    private static Quaternion GetRotation(Vector3 from, Vector3 to)
    {
        var dot = Vector3.Dot(from, to);
        // Opposite directions have no shortest way. Tails swing up and down, which is around the X axis.
        return dot < -0.9999f
            ? Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI)
            : Quaternion.Normalize(new Quaternion(Vector3.Cross(from, to), 1f + dot));
    }
}
