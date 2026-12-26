using Newtonsoft.Json.Linq;

namespace Dellow.Services.ModelViewer;

/// <summary> Where a file says that a bone is on the character. Parts that it does not say are null. </summary>
public readonly record struct SavedBone(Vector3? Position, Quaternion? Rotation, Vector3? Scale);

/// <summary> A pose that was saved with Anamnesis, Brio or Ktisis. </summary>
public sealed class PoseFile
{
    private const int MaxLength = 16 * 1024 * 1024;
    private const int MaxBones = 4096;
    private const float MaxDistance = 1000f;

    /// <summary> Names that old versions of Anamnesis gave to the bones. Those with a side are written without it. </summary>
    private static readonly Dictionary<string, string> OldNames = new(StringComparer.Ordinal)
    {
        ["Root"] = "n_root", ["Abdomen"] = "n_hara", ["Waist"] = "j_kosi", ["SpineA"] = "j_sebo_a", ["SpineB"] = "j_sebo_b",
        ["SpineC"] = "j_sebo_c", ["Neck"] = "j_kubi", ["Head"] = "j_kao", ["HairA"] = "j_kami_a", ["HairB"] = "j_kami_b",
        ["HairFront"] = "j_kami_f", ["Ear"] = "j_mimi", ["EarringA"] = "n_ear_a", ["EarringB"] = "n_ear_b",
        ["Leg"] = "j_asi_a", ["Knee"] = "j_asi_b", ["Calf"] = "j_asi_c", ["Foot"] = "j_asi_d", ["Toes"] = "j_asi_e",
        ["Breast"] = "j_mune", ["Clavicle"] = "j_sako", ["Arm"] = "j_ude_a", ["Forearm"] = "j_ude_b", ["Hand"] = "j_te",
        ["Shoulder"] = "n_hkata", ["Elbow"] = "n_hhiji", ["Wrist"] = "n_hte", ["Weapon"] = "n_buki",
        ["ThumbA"] = "j_oya_a", ["ThumbB"] = "j_oya_b", ["IndexA"] = "j_hito_a", ["IndexB"] = "j_hito_b",
        ["MiddleA"] = "j_naka_a", ["MiddleB"] = "j_naka_b", ["RingA"] = "j_kusu_a", ["RingB"] = "j_kusu_b",
        ["PinkyA"] = "j_ko_a", ["PinkyB"] = "j_ko_b", ["TailA"] = "n_sippo_a", ["TailB"] = "n_sippo_b",
        ["TailC"] = "n_sippo_c", ["TailD"] = "n_sippo_d", ["TailE"] = "n_sippo_e",
        ["ClothBackA"] = "j_sk_b_a", ["ClothBackB"] = "j_sk_b_b", ["ClothBackC"] = "j_sk_b_c",
        ["ClothFrontA"] = "j_sk_f_a", ["ClothFrontB"] = "j_sk_f_b", ["ClothFrontC"] = "j_sk_f_c",
        ["ClothSideA"] = "j_sk_s_a", ["ClothSideB"] = "j_sk_s_b", ["ClothSideC"] = "j_sk_s_c"
    };

    private PoseFile(IReadOnlyDictionary<string, SavedBone> bones)
        => Bones = bones;

    /// <summary> The bones by the names that the game uses. </summary>
    public IReadOnlyDictionary<string, SavedBone> Bones { get; }

    /// <exception cref="InvalidDataException"> The file is not a pose. </exception>
    public static PoseFile Load(string path)
    {
        if (new FileInfo(path).Length > MaxLength)
            throw new InvalidDataException("The file is too large for a pose.");

        return Parse(File.ReadAllText(path));
    }

    /// <exception cref="InvalidDataException"> The text is not a pose. </exception>
    public static PoseFile Parse(string text)
    {
        JObject root;
        try
        {
            root = JObject.Parse(text);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The file is not a pose.", e);
        }

        if (root["Bones"] is not JObject saved)
            throw new InvalidDataException("The file has no bones. Only .pose files can be read.");

        var bones = new Dictionary<string, SavedBone>(StringComparer.Ordinal);
        foreach (var property in saved.Properties().Take(MaxBones))
        {
            if (property.Value is not JObject value)
                continue;

            var bone = new SavedBone(ReadVector(value["Position"], MaxDistance), ReadRotation(value["Rotation"]),
                ReadVector(value["Scale"], 100f));
            if (bone != default)
                bones[GetCurrentName(property.Name)] = bone;
        }

        return bones.Count > 0 ? new PoseFile(bones) : throw new InvalidDataException("The file has no bones that can be read.");
    }

    /// <summary> Save a pose, without the shape of the body. </summary>
    public static PoseFile FromPose(ViewerPose pose)
        => FromTransforms(pose.Skeleton, pose.GetUnshapedTransforms());

    /// <param name="transforms"> Where each bone of the skeleton is on the character. </param>
    public static PoseFile FromTransforms(ViewerSkeleton skeleton, IReadOnlyList<BoneTransform> transforms)
    {
        var bones = new Dictionary<string, SavedBone>(StringComparer.Ordinal);
        for (var i = 0; i < transforms.Count; ++i)
            bones.TryAdd(skeleton.Bones[i].Name,
                new SavedBone(transforms[i].Position, transforms[i].Rotation, transforms[i].Scale));
        return new PoseFile(bones);
    }

    /// <summary> The text of a .pose file. </summary>
    public string ToJson()
    {
        var bones = new JObject();
        foreach (var (name, bone) in Bones)
        {
            var value = new JObject();
            if (bone.Position is { } position)
                value["Position"] = Write(position.X, position.Y, position.Z);
            if (bone.Rotation is { } rotation)
                value["Rotation"] = Write(rotation.X, rotation.Y, rotation.Z, rotation.W);
            if (bone.Scale is { } scale)
                value["Scale"] = Write(scale.X, scale.Y, scale.Z);
            bones[name] = value;
        }

        return new JObject
        {
            ["FileExtension"] = ".pose", ["TypeName"] = "Anamnesis Pose", ["FileVersion"] = 2, ["Bones"] = bones
        }.ToString(Formatting.Indented);

        static string Write(params float[] numbers)
            => string.Join(", ", numbers.Select(number => number.ToString(CultureInfo.InvariantCulture)));
    }

    private static string GetCurrentName(string name)
    {
        if (OldNames.TryGetValue(name, out var current))
            return current;
        if (name.EndsWith("Left", StringComparison.Ordinal) && OldNames.TryGetValue(name[..^4], out current))
            return current + "_l";
        if (name.EndsWith("Right", StringComparison.Ordinal) && OldNames.TryGetValue(name[..^5], out current))
            return current + "_r";
        return name;
    }

    private static Vector3? ReadVector(JToken? token, float limit)
        => ReadNumbers(token, 3) is { } numbers && numbers.All(number => Math.Abs(number) <= limit)
            ? new Vector3(numbers[0], numbers[1], numbers[2])
            : null;

    private static Quaternion? ReadRotation(JToken? token)
    {
        if (ReadNumbers(token, 4) is not { } numbers)
            return null;

        var rotation = new Quaternion(numbers[0], numbers[1], numbers[2], numbers[3]);
        return rotation.LengthSquared() is > 1e-6f and < 1e6f ? Quaternion.Normalize(rotation) : null;
    }

    /// <summary> Numbers are either in one text, with commas between them, or have a name each. </summary>
    private static float[]? ReadNumbers(JToken? token, int count)
    {
        string?[] parts;
        if (token is JObject value)
            parts = new[] { "X", "Y", "Z", "W" }.Take(count).Select(name => (value[name] as JValue)?.ToString(CultureInfo.InvariantCulture))
                .ToArray();
        else if (token is JValue { Value: string text } && text.Length < 512)
            parts = text.Split(',');
        else
            return null;

        if (parts.Length != count)
            return null;

        var result = new float[count];
        for (var i = 0; i < count; ++i)
            if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out result[i])
                || !float.IsFinite(result[i]))
                return null;
        return result;
    }
}
