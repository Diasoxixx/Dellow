using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dellow.Services.RaceConversion;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;

namespace Dellow.Features.Pmp;

/// <summary> Finds out where on the body the parts of a model are, from the bones that move them. </summary>
public sealed class PartLocator
{
    private const double MinimumForOneRegion = 0.6;
    private const double MinimumForTwoRegions = 0.75;
    private const double MinimumForOneSide = 0.85;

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
        Tail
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
        (Region.Head, ["j_kao", "j_f_", "j_kami_", "j_mimi", "n_ear", "j_ago"]),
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

    // All parts of a mesh share its vertices, so they are only read once for each mesh.
    private static readonly ConditionalWeakTable<MdlFile, ConcurrentDictionary<int, List<(string Bone, float Weight)>[]>>
        MeshWeights = [];

    private readonly Dictionary<(Region Region, Side Side), double> _weights = [];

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
                foreach (var (bone, weight) in weights[vertex])
                {
                    var key = (GetRegion(bone), GetSide(bone));
                    _weights[key] = _weights.GetValueOrDefault(key) + weight;
                }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Could not find out where a part of mesh {meshIndex} is: {ex.Message}");
        }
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
            return GetName([regions[0].Region]);

        return regions[0].Weight + regions[1].Weight >= known * MinimumForTwoRegions
            ? GetName([regions[0].Region, regions[1].Region])
            : null;
    }

    private string GetName(Region[] regions)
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
            => sided.Sum(region => _weights.GetValueOrDefault((region, which)));
    }

    private static HashSet<ushort> ReadVertexIndices(MdlFile model, MdlStructs.SubmeshStruct subMesh)
    {
        var start = checked((int)(model.IndexOffset[0] + (long)subMesh.IndexOffset * sizeof(ushort)));
        var length = checked((int)(subMesh.IndexCount * (long)sizeof(ushort)));
        return [.. MemoryMarshal.Cast<byte, ushort>(model.RemainingData.AsSpan(start, length))];
    }

    private static Region GetRegion(string bone)
        => BonePrefixes.FirstOrDefault(item => item.Prefixes.Any(prefix => bone.StartsWith(prefix, StringComparison.Ordinal)))
            .Region;

    private static Side GetSide(string bone)
        => bone.EndsWith("_l", StringComparison.Ordinal) ? Side.Left
            : bone.EndsWith("_r", StringComparison.Ordinal) ? Side.Right
            : Side.None;

    private static bool HasSides(Region region)
        => region is Region.Shoulder or Region.UpperArm or Region.Forearm or Region.Hand or Region.Thigh or Region.LowerLeg
            or Region.Foot;

    private static string GetSingular(Region region)
        => region switch
        {
            Region.UpperArm => "upper arm",
            Region.LowerLeg => "lower leg",
            _ => region.ToString().ToLowerInvariant()
        };

    private static string GetPlural(Region region)
        => region == Region.Foot ? "feet" : GetSingular(region) + "s";
}
