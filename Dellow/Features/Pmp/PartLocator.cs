using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;

namespace Dellow.Features.Pmp;

/// <summary> Finds out where on the body the parts of a model are, from the bones that move them. </summary>
public sealed partial class PartLocator
{
    private const double MinimumForOneRegion = 0.6;
    private const double MinimumForTwoRegions = 0.75;
    private const double MinimumForOneSide = 0.85;

    /// <summary> Most of the face also moves with the head, so its own bones count from this share on. </summary>
    private const double MinimumForFace = 0.3;

    /// <summary> In the order in which a name lists them. </summary>
    private enum Region
    {
        Unknown,
        Head,
        Neck,
        Shoulder,
        Chest,
        Waist,
        Hips,
        Skirt,
        UpperArm,
        Forearm,
        Hand,
        Thigh,
        LowerLeg,
        Foot,
        Tail,
        Mouth,
        Nose,
        Eye,
        Eyebrow,
        Cheek,
        Ear
    }

    private enum Side
    {
        None,
        Left,
        Right
    }

    /// <summary> How the names of the bones of each region start. </summary>
    private static readonly (Region Region, string[] Prefixes)[] BonePrefixes =
    [
        (Region.Head, ["j_kao", "j_f_", "j_kami_", "j_mimi", "n_ear", "j_ago", "j_ex_met"]),
        (Region.Neck, ["j_kubi"]),
        (Region.Shoulder, ["j_sako", "n_hkata"]),
        (Region.Chest, ["j_sebo_b", "j_sebo_c", "j_mune"]),
        (Region.Waist, ["j_sebo_a", "ya_fukubu", "iv_fukubu"]),
        (Region.Hips, ["j_kosi", "iv_shiri", "ya_shiri"]),
        (Region.Skirt, ["j_sk_"]),
        (Region.UpperArm, ["j_ude_a", "iv_nitoukin"]),
        (Region.Forearm, ["j_ude_b", "n_hte", "n_hhiji"]),
        (Region.Hand,
        [
            "j_te", "j_hito", "j_ko_", "j_kusu", "j_naka", "j_oya", "iv_hito", "iv_ko_", "iv_kusu", "iv_naka", "iv_oya"
        ]),
        (Region.Thigh, ["j_asi_a", "ya_daitai", "iv_daitai"]),
        (Region.LowerLeg, ["j_asi_b", "j_asi_c"]),
        (Region.Foot, ["j_asi_d", "j_asi_e", "iv_asi_"]),
        (Region.Tail, ["n_sippo"])
    ];

    /// <summary> The bones that say where on the head a part is. The others only say that it is there. </summary>
    private static readonly (Region Region, string[] Prefixes)[] FacePrefixes =
    [
        (Region.Mouth, ["j_f_lip", "j_f_ulip", "j_f_dlip", "j_f_umlip", "j_f_dmlip", "j_f_uslip", "j_f_dslip", "j_f_hagukiup", "j_f_hagukidn", "j_ago"]),
        (Region.Nose, ["j_f_hana", "j_f_uhana"]),
        (Region.Eyebrow, ["j_f_mayu", "j_f_mmayu", "j_f_miken"]),
        (Region.Eye, ["j_f_mab", "j_f_eye", "j_f_umab", "j_f_dmab"]),
        (Region.Cheek, ["j_f_hoho", "j_f_dhoho", "j_f_shoho"]),
        (Region.Ear, ["n_ear", "j_mimi"])
    ];

    // All parts of a mesh share its vertices, so they are only read once for each mesh.
    private static readonly ConditionalWeakTable<MdlFile, ConcurrentDictionary<int, List<(string Bone, float Weight)>[]>>
        MeshWeights = [];

    private static readonly ConditionalWeakTable<MdlFile, ConcurrentDictionary<int, Vector3[]>> MeshPositions = [];

    private readonly Dictionary<(Region Region, Side Side), double> _weights = [];
    private readonly Dictionary<(Region Region, Side Side), double> _faceWeights = [];
    private Vector3 _minimum = new(float.MaxValue);
    private Vector3 _maximum = new(float.MinValue);

    /// <summary> Whether <see cref="Center"/> and <see cref="Size"/> are known. </summary>
    public bool HasBounds
        => _minimum.X <= _maximum.X;

    /// <summary> In meters. X points to the left of the character and Y points up. </summary>
    public Vector3 Center
        => (_minimum + _maximum) / 2;

    public float Size
        => Vector3.Distance(_minimum, _maximum);

    /// <summary> Adds the vertices of a part to what is known. Models that cannot be read are ignored. </summary>
    /// <param name="model"> The model that has the part. </param>
    /// <param name="meshIndex"> The mesh that has the part. Only those of the most detailed version count. </param>
    /// <param name="subMesh"> The part. </param>
    public void Add(MdlFile model, int meshIndex, MdlStructs.SubmeshStruct subMesh)
    {
        try
        {
            if (model.LodCount == 0 || meshIndex < model.Lods[0].MeshIndex
                                    || meshIndex >= model.Lods[0].MeshIndex + model.Lods[0].MeshCount)
                return;

            var vertices = ReadVertexIndices(model, subMesh);
            var weights = MeshWeights.GetOrCreateValue(model).GetOrAdd(meshIndex, index
                => RacialModelDeformer.ReadWeights(model, model.Meshes[index], model.VertexDeclarations[index].VertexElements, 0));
            foreach (var vertex in vertices.Where(vertex => vertex < weights.Length))
                foreach (var (fullName, weight) in weights[vertex])
                {
                    // Some body mods add bones that move together with one of the game.
                    var bone = AddedBoneRegex().Replace(fullName, string.Empty);
                    AddWeight(_weights, (GetRegion(BonePrefixes, bone), GetSide(bone)), weight);
                    if (GetRegion(FacePrefixes, bone) is var region and not Region.Unknown)
                        AddWeight(_faceWeights, (region, GetSide(bone)), weight);
                }

            var positions = MeshPositions.GetOrCreateValue(model).GetOrAdd(meshIndex, index
                => RacialModelDeformer.ReadPositions(model, index, 0).Positions);
            foreach (var vertex in vertices.Where(vertex => vertex < positions.Length))
            {
                _minimum = Vector3.Min(_minimum, positions[vertex]);
                _maximum = Vector3.Max(_maximum, positions[vertex]);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Could not find out where a part of mesh {meshIndex} is: {ex.Message}");
        }

        return;

        static void AddWeight(Dictionary<(Region, Side), double> known, (Region, Side) key, double weight)
            => known[key] = known.GetValueOrDefault(key) + weight;
    }

    /// <summary> A name such as "left hand" or "chest and upper arms", or null if the place is not clear. </summary>
    public string? GetName()
    {
        var regions = _weights.Where(item => item.Key.Region != Region.Unknown)
            .GroupBy(item => item.Key.Region, item => item.Value)
            .Select(group => (Region: group.Key, Weight: group.Sum()))
            .OrderByDescending(item => item.Weight).ThenBy(item => item.Region)
            .ToArray();
        var known = regions.Sum(item => item.Weight);
        if (known <= 0 || _weights.Values.Sum() - known > known)
            return null;

        if (regions[0].Weight >= known * MinimumForOneRegion)
            return (regions[0].Region == Region.Head ? GetFaceName(regions[0].Weight) : null) ?? GetName([regions[0].Region], _weights);

        return regions[0].Weight + regions[1].Weight >= known * MinimumForTwoRegions
            ? GetName([regions[0].Region, regions[1].Region], _weights)
            : null;
    }

    private string? GetFaceName(double headWeight)
    {
        var total = _faceWeights.Values.Sum();
        if (total <= 0 || total < headWeight * MinimumForFace)
            return null;

        var (region, weight) = _faceWeights.GroupBy(item => item.Key.Region, item => item.Value)
            .Select(group => (group.Key, group.Sum())).MaxBy(item => item.Item2);
        return weight >= total * MinimumForOneRegion ? GetName([region], _faceWeights) : null;
    }

    private static string GetName(Region[] regions, Dictionary<(Region Region, Side Side), double> weights)
    {
        Array.Sort(regions);
        var sided = regions.Where(HasSides).ToArray();
        var left = GetWeight(Side.Left);
        var right = GetWeight(Side.Right);
        var minimum = (left + right) * MinimumForOneSide;
        var side = left + right <= 0 ? null : left >= minimum ? "left " : right >= minimum ? "right " : null;

        return string.Join(" and ", regions.Select(region => !HasSides(region)
            ? GetSingular(region)
            : side == null
                ? GetPlural(region)
                // The side is only named once.
                : region == sided[0]
                    ? side + GetSingular(region)
                    : GetSingular(region)));

        double GetWeight(Side which)
            => sided.Sum(region => weights.GetValueOrDefault((region, which)));
    }

    private static HashSet<ushort> ReadVertexIndices(MdlFile model, MdlStructs.SubmeshStruct subMesh)
    {
        var start = checked((int)(model.IndexOffset[0] + (long)subMesh.IndexOffset * sizeof(ushort)));
        var length = checked((int)(subMesh.IndexCount * (long)sizeof(ushort)));
        return [.. MemoryMarshal.Cast<byte, ushort>(model.RemainingData.AsSpan(start, length))];
    }

    private static Region GetRegion((Region Region, string[] Prefixes)[] known, string bone)
        => known.FirstOrDefault(item => item.Prefixes.Any(prefix => bone.StartsWith(prefix, StringComparison.Ordinal)))
            .Region;

    private static Side GetSide(string bone)
        => bone.EndsWith("_l", StringComparison.Ordinal) ? Side.Left
            : bone.EndsWith("_r", StringComparison.Ordinal) ? Side.Right
            : Side.None;

    private static bool HasSides(Region region)
        => region is Region.Shoulder or Region.UpperArm or Region.Forearm or Region.Hand or Region.Thigh or Region.LowerLeg
            or Region.Foot or Region.Eye or Region.Eyebrow or Region.Cheek or Region.Ear;

    private static string GetSingular(Region region)
        => region switch
        {
            Region.UpperArm => "upper arm",
            Region.LowerLeg => "lower leg",
            _ => region.ToString().ToLowerInvariant()
        };

    private static string GetPlural(Region region)
        => region == Region.Foot ? "feet" : GetSingular(region) + "s";

    [GeneratedRegex("^nf_[^_]+_(?=[a-z]+_)")]
    private static partial Regex AddedBoneRegex();
}
