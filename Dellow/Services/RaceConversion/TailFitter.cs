using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Tails hang differently on some races. This moves each part of a tail from the bones of the old race to those of the new one.
/// </summary>
public static class TailFitter
{
    private const string BonePrefix = "n_sippo_";
    internal const string FirstBone = BonePrefix + "a";
    internal const int BoneCount = 5;

    // Where the first two bones are on a character that does not move. The others go on in the same way.
    private static readonly (Vector3 First, Vector3 Second) SmallFemale = (new(0f, 0.93172f, -0.09508f), new(0f, 0.83866f, -0.25497f));
    private static readonly (Vector3 First, Vector3 Second) SmallMale = (new(0f, 1.02847f, -0.08078f), new(0f, 0.94537f, -0.22355f));
    private static readonly (Vector3 First, Vector3 Second) TallFemale = (new(0f, 1.13871f, -0.11528f), new(0f, 1.02604f, -0.30888f));
    private static readonly (Vector3 First, Vector3 Second) TallMale = (new(0f, 1.17322f, -0.15977f), new(0f, 1.07893f, -0.32178f));

    internal static bool IsTailBone(string bone)
        => bone.StartsWith(BonePrefix, StringComparison.OrdinalIgnoreCase);

    internal static string GetBone(int number)
        => $"{BonePrefix}{(char)('a' + number)}";

    /// <summary> Where a bone of the tail is and how it is turned. They point along the tail. Null for races without a tail. </summary>
    internal static TransformMatrix? GetFrame(GenderRace race, int number)
    {
        if (FindBones(race) is not { } bones)
            return null;

        var along = Vector3.Normalize(bones.Second - bones.First);
        return new TransformMatrix(along, Vector3.Cross(Vector3.UnitX, along), Vector3.UnitX, GetJoint(bones, number));
    }

    internal static bool HasTail(GenderRace race)
        => FindBones(race) != null;

    /// <summary>
    /// Whether tails are at the same place on both races, such as on Miqo'te and Au Ra of the same gender. Then a tail and its
    /// ears fit as they are.
    /// </summary>
    internal static bool IsSame(GenderRace from, GenderRace to)
        => FindBones(from) is { } first && first == FindBones(to);

    /// <summary> The matrix for each bone that moves the tail. Null for races without a tail. </summary>
    /// <param name="others"> Other bones that the tail is connected to, inside of the body. </param>
    internal static IReadOnlyDictionary<string, TransformMatrix>? GetMatrices(GenderRace from, GenderRace to, IEnumerable<string> others)
    {
        if (FindBones(from) is not { } fromBones || FindBones(to) is not { } toBones)
            return null;

        // All parts of a tail are equally long, so one length is enough for the thickness as well.
        var size = Vector3.Distance(toBones.First, toBones.Second) / Vector3.Distance(fromBones.First, fromBones.Second);
        var result = Enumerable.Range(0, BoneCount).ToDictionary(GetBone,
            i => Align(GetJoint(fromBones, i), GetJoint(fromBones, i + 1), GetJoint(toBones, i), GetJoint(toBones, i + 1), size));
        // The part inside of the body stays connected to the tail.
        foreach (var bone in others)
            result.TryAdd(bone, result[FirstBone]);
        return result;
    }

    private static Vector3 GetJoint((Vector3 First, Vector3 Second) bones, int number)
        => bones.First + (bones.Second - bones.First) * number;

    private static (Vector3 First, Vector3 Second)? FindBones(GenderRace race)
        => race switch
        {
            GenderRace.MiqoteFemale or GenderRace.AuRaFemale => SmallFemale,
            GenderRace.MiqoteMale or GenderRace.AuRaMale => SmallMale,
            GenderRace.HrothgarFemale => TallFemale,
            GenderRace.HrothgarMale => TallMale,
            _ => null
        };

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
