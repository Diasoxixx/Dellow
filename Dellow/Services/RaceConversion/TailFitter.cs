using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Tails hang differently on each race, and the game has no data that leads from one to another. This moves each part of a
/// tail from the bones of the old race to those of the new one. The skeletons say where these are.
/// </summary>
public static class TailFitter
{
    private const string BonePrefix = "n_sippo_";
    internal const string FirstBone = BonePrefix + "a";
    private const float MinimumLength = 1e-3f;

    internal static bool IsTailBone(string bone)
        => bone.StartsWith(BonePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary> The matrix for each bone that moves the tail. Null if one of the skeletons does not say where they are. </summary>
    internal static IReadOnlyDictionary<string, TransformMatrix>? GetMatrices(SkeletonFile from, SkeletonFile to)
    {
        var bones = from.Bones.Where(IsTailBone).Intersect(to.Bones, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (bones.Length < 2 || FindJoints(from, bones) is not { } fromJoints || FindJoints(to, bones) is not { } toJoints)
            return null;

        var result = Align(bones, fromJoints, toJoints);
        // The part inside of the body stays connected to the tail.
        foreach (var bone in from.GetParents(bones[0]))
            result[bone] = result[bones[0]];
        return result;
    }

    private static Dictionary<string, TransformMatrix> Align(string[] bones, Vector3[] from, Vector3[] to)
    {
        // Thickness changes with the length of the whole tail, so that it stays even.
        var thickness = Math.Clamp(GetLength(to) / GetLength(from), 0.5f, 2f);
        return Enumerable.Range(0, bones.Length)
            .ToDictionary(i => bones[i], i => Align(from[i], from[i + 1], to[i], to[i + 1], thickness));
    }

    /// <summary> The start of each bone, and the end of the last one, which is as long as the one before. </summary>
    private static Vector3[]? FindJoints(SkeletonFile skeleton, string[] bones)
    {
        var result = new Vector3[bones.Length + 1];
        for (var i = 0; i < bones.Length; ++i)
        {
            if (skeleton.GetPosition(bones[i]) is not { } position)
                return null;
            result[i] = position;
        }

        result[^1] = 2f * result[^2] - result[^3];
        return HasLength(result) ? result : null;
    }

    private static bool HasLength(Vector3[] joints)
        => !joints.Zip(joints.Skip(1), Vector3.Distance).Any(length => length < MinimumLength);

    /// <summary>
    /// The same without skeletons, which is less exact. The skin of the unmodded tails bends where two bones meet, but it can
    /// be much thicker on one side of them. Empty if the tails cannot be compared.
    /// </summary>
    public static IReadOnlyDictionary<string, TransformMatrix> GetMatrices(MdlFile from, MdlFile to)
    {
        var fromVertices = RacialModelDeformer.ReadVertices(from);
        var toVertices = RacialModelDeformer.ReadVertices(to);
        var bones = GetBones(fromVertices).Intersect(GetBones(toVertices)).Order(StringComparer.Ordinal).ToArray();
        if (bones.Length == 0 || FindJoints(fromVertices, bones) is not { } fromJoints
                              || FindJoints(toVertices, bones) is not { } toJoints)
            return new Dictionary<string, TransformMatrix>();

        var result = Align(bones, fromJoints, toJoints);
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
        var centers = bones.Select(bone => PartAdjustment.GetCenter(vertices, vertex => vertex.GetWeight(bone))!.Value).ToArray();
        var result = new Vector3[bones.Length + 1];
        for (var i = 1; i < bones.Length; ++i)
        {
            var (last, next) = (bones[i - 1], bones[i]);
            result[i] = PartAdjustment.GetCenter(vertices, vertex => vertex.GetWeight(last) * vertex.GetWeight(next))
                        ?? (centers[i - 1] + centers[i]) / 2f;
        }

        // Bones start and end equally far from their center.
        result[^1] = bones.Length > 1 ? 2f * centers[^1] - result[^2] : centers[0];
        var start = PartAdjustment.GetCenter(vertices,
            vertex => vertex.GetWeight(bones[0]) * vertex.Weights.Where(item => !IsTailBone(item.Bone)).Sum(item => item.Weight));
        if (start == null && bones.Length == 1)
            return null;

        result[0] = start ?? 2f * centers[0] - result[1];
        return HasLength(result) ? result : null;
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
