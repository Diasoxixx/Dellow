using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.RaceConversion;

/// <summary> Changes that the user makes to a converted hair or tail, because no two heads and mods are the same. </summary>
/// <param name="Size"> The size as a factor. </param>
/// <param name="Width"> How wide it is from side to side, on top of the size. </param>
/// <param name="Up"> How far it moves up, in meters. </param>
/// <param name="Forward"> How far it moves to the front, in meters. </param>
public readonly record struct PartAdjustment(float Size, float Width, float Up, float Forward)
{
    public static readonly PartAdjustment None = new(1f, 1f, 0f, 0f);

    /// <param name="model"> The reshaped model, which this changes in place. </param>
    /// <param name="anchor"> The bone where the part is attached to the body. It grows and shrinks from there. </param>
    /// <param name="isPart">
    /// The bones of the part, or null for the whole model. Many mods for tails also contain ears, which must stay on the head.
    /// </param>
    public void Apply(MdlFile model, string anchor, Func<string, bool>? isPart = null)
    {
        if (this == None)
            return;

        var vertices = RacialModelDeformer.ReadVertices(model);
        // The end inside of the body follows other bones, but has to stay connected.
        var bones = isPart == null
            ? null
            : vertices.Where(vertex => vertex.Weights.Any(item => isPart(item.Bone)))
                .SelectMany(vertex => vertex.Weights).Select(item => item.Bone).ToHashSet();
        var center = GetCenter(vertices, vertex => vertex.GetWeight(anchor))
                     ?? GetCenter(vertices, vertex => bones == null ? 1f : vertex.Weights.Where(item => bones.Contains(item.Bone))
                         .Sum(item => item.Weight));
        if (center is not { } origin)
            return;

        var scale = new Vector3(Size * Width, Size, Size);
        RacialModelDeformer.Transform(model, new TransformMatrix(Vector3.UnitX * scale.X, Vector3.UnitY * scale.Y,
            Vector3.UnitZ * scale.Z, origin - scale * origin + new Vector3(0f, Up, Forward)), bones);
    }

    /// <summary> The average position of all vertices by their weight, or null if none has any. </summary>
    internal static Vector3? GetCenter(IEnumerable<RacialModelDeformer.Vertex> vertices,
        Func<RacialModelDeformer.Vertex, float> getWeight)
    {
        var (sum, total) = (Vector3.Zero, 0f);
        foreach (var vertex in vertices)
        {
            // One broken vertex would make the center useless, and everything that is moved with it.
            if (!RacialModelDeformer.IsFinite(vertex.Position))
                continue;

            var weight = getWeight(vertex);
            sum += vertex.Position * weight;
            total += weight;
        }

        return total > 0f ? sum / total : null;
    }
}
