using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.ModelViewer;

/// <summary> A change of one bone, on top of any pose. Bones below it stay unless it says otherwise. </summary>
/// <param name="Translation"> In the directions of the bone. </param>
/// <param name="ChildScale"> How much the bones below it are scaled, if they are. </param>
public sealed record BoneChange(Vector3 Translation, Quaternion Rotation, Vector3 Scale, Vector3 ChildScale,
    bool MovesChildren, bool TurnsChildren, bool ScalesChildren)
{
    public static BoneChange FromScale(Vector3 scale)
        => new(Vector3.Zero, Quaternion.Identity, scale, scale, true, true, true);
}

/// <summary> How the body of a character differs from the usual one of its race. </summary>
/// <param name="Height"> The size of the whole character. </param>
/// <param name="Bones"> The changes of each bone, in the order in which they happen. </param>
public sealed record BodyShape(float Height, IReadOnlyDictionary<string, IReadOnlyList<BoneChange>> Bones)
{
    private const float MaxScale = 100f;

    public static readonly BodyShape None = new(1f, new Dictionary<string, IReadOnlyList<BoneChange>>());

    /// <summary> The height, bust and tail from the character creation, and the changes of Customize+. </summary>
    internal static BodyShape FromLook(LookFiles files)
    {
        var look = files.Look;
        var bones = new Dictionary<string, IReadOnlyList<BoneChange>>(StringComparer.Ordinal);
        var height = 1f;
        if (look.Design["Customize"] is JObject customize)
        {
            var (clan, female) = SnapshotRaceConverter.GetClan(look.Design);
            if (clan != SubRace.Unknown && Enum.IsDefined(clan) && ReadScales(files.Game, clan) is { } scales)
            {
                height = Blend(CustomizeIndex.Height, female ? RspAttribute.FemaleMinSize : RspAttribute.MaleMinSize,
                    female ? RspAttribute.FemaleMaxSize : RspAttribute.MaleMaxSize);
                // The same setting is the length of the tail for those who have one, and the muscles for others.
                Add(bones, "n_sippo_a", BoneChange.FromScale(new Vector3(GetTailScale(files.Game, look.Manipulations, clan, female,
                    SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.MuscleMass)))));
                if (female)
                {
                    var bust = BoneChange.FromScale(new Vector3(
                        Blend(CustomizeIndex.BustSize, RspAttribute.BustMinX, RspAttribute.BustMaxX),
                        Blend(CustomizeIndex.BustSize, RspAttribute.BustMinY, RspAttribute.BustMaxY),
                        Blend(CustomizeIndex.BustSize, RspAttribute.BustMinZ, RspAttribute.BustMaxZ)));
                    Add(bones, "j_mune_l", bust);
                    Add(bones, "j_mune_r", bust);
                }

                float Blend(CustomizeIndex index, RspAttribute minimum, RspAttribute maximum)
                    => BodyShape.Blend(scales, look.Manipulations, clan, SnapshotRaceConverter.ReadCustomize(customize, index), minimum, maximum);
            }
        }

        foreach (var (name, change) in ReadCustomizePlus(CustomizePlusUtil.GetProfileJson(look.CustomizePlus)))
            Add(bones, name, change);
        return new BodyShape(height, bones);
    }

    /// <summary> How much larger the game shows the tails of a clan than their models are. </summary>
    /// <param name="changes"> The settings of mods. </param>
    /// <param name="length"> The length from the character creation. </param>
    internal static float GetTailScale(GameRaceData game, MetaDictionary changes, SubRace clan, bool female, byte length)
        => clan != SubRace.Unknown && Enum.IsDefined(clan) && ReadScales(game, clan) is { } scales
            ? Blend(scales, changes, clan, length, female ? RspAttribute.FemaleMinTail : RspAttribute.MaleMinTail,
                female ? RspAttribute.FemaleMaxTail : RspAttribute.MaleMaxTail)
            : 1f;

    private static float Blend(CmpData.Scale scales, MetaDictionary changes, SubRace clan, byte value, RspAttribute minimum, RspAttribute maximum)
    {
        var result = float.Lerp(Get(minimum), Get(maximum), Math.Min(value / 100f, 1f));
        return result is > 0.01f and < MaxScale ? result : 1f;

        float Get(RspAttribute attribute)
            => changes.TryGetValue(new RspIdentifier(clan, attribute), out RspEntry entry) ? entry.Value : scales.Get(attribute);
    }

    /// <summary> Read the bones of a Customize+ profile or template. Returns nothing if it is broken. </summary>
    public static IEnumerable<(string Bone, BoneChange Change)> ReadCustomizePlus(string json)
    {
        if (!CustomizePlusUtil.TryNormalizeIpcProfileJson(json, out var normalized)
            || JObject.Parse(normalized)["Bones"] is not JObject bones)
            yield break;

        foreach (var property in bones.Properties())
        {
            if (property.Value is not JObject bone)
                continue;

            var scale = ReadVector(bone["Scaling"], Vector3.One, MaxScale);
            var angles = ReadVector(bone["Rotation"], Vector3.Zero, 3600f) * (MathF.PI / 180);
            // Customize+ scales the whole character instead of only this bone.
            var isRoot = property.Name == "n_root";
            yield return (property.Name, new BoneChange(
                ReadVector(bone["Translation"], Vector3.Zero, MaxScale),
                Quaternion.CreateFromYawPitchRoll(angles.X, angles.Y, angles.Z),
                scale,
                ReadFlag(bone["ChildScaleIndependent"]) ? ReadVector(bone["ChildScaling"], Vector3.One, MaxScale) : scale,
                isRoot || ReadFlag(bone["PropagateTranslation"]),
                isRoot || ReadFlag(bone["PropagateRotation"]),
                isRoot || ReadFlag(bone["PropagateScale"])));
        }
    }

    private static CmpData.Scale? ReadScales(GameRaceData game, SubRace clan)
    {
        var data = game.ReadFile("chara/xls/charamake/human.cmp");
        if (data == null || data.Length < Unsafe.SizeOf<CmpData>())
            return null;

        ref readonly var table = ref MemoryMarshal.AsRef<CmpData>(data);
        return table.GetScale(clan);
    }

    private static void Add(Dictionary<string, IReadOnlyList<BoneChange>> bones, string name, BoneChange change)
        => bones[name] = [.. bones.GetValueOrDefault(name, []), change];

    private static bool ReadFlag(JToken? token)
        => token is JValue { Value: true };

    private static Vector3 ReadVector(JToken? token, Vector3 fallback, float limit)
    {
        if (token is not JObject value)
            return fallback;

        return new Vector3(Read("X", fallback.X), Read("Y", fallback.Y), Read("Z", fallback.Z));

        float Read(string name, float other)
            => value[name] is JValue { Type: JTokenType.Float or JTokenType.Integer } number
               && float.TryParse(number.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture,
                   out var result)
               && Math.Abs(result) <= limit
                ? result
                : other;
    }
}
