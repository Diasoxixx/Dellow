using Dellow.Services.Bodies;

namespace Dellow.Services.BodySwap;

/// <summary>
/// Finds out which size of a body gear was made for if its skin does not say it. Most tops leave out the skin that they cover,
/// but they lie close to the body that they were made on.
/// </summary>
internal static class SizeFinder
{
    // Clothes between these heights lie on the skin.
    private const float LowestHeight = -0.001f;
    private const float HighestHeight = 0.004f;
    // What is deeper below the skin is meant to be there.
    private const float LargestDepth = 0.02f;
    private const float Reach = 0.03f;
    // Clothes that come out of the skin say more than ones that are loose.
    private const float DepthWeight = 4f;
    // Places where the sizes are closer to each other than this do not tell them apart.
    private const float SmallestDifference = 0.0015f;
    private const int SmallestPointCount = 40;
    private const int LargestPointCount = 4000;

    /// <param name="shapes"> The ones that the skin fits, from the most likely one. </param>
    public static KnownBody Find(IReadOnlyList<KnownBody> shapes, IReadOnlyList<GearMesh> meshes)
    {
        if (shapes.Count == 1)
            return shapes[0];

        var clothes = meshes.Where(mesh => mesh.SkinKind == null).SelectMany(mesh => mesh.Positions).Distinct().ToArray();
        var step = Math.Max(1, clothes.Length / LargestPointCount);
        clothes = clothes.Where((_, i) => i % step == 0).ToArray();
        var heights = shapes.AsParallel().AsOrdered().WithDegreeOfParallelism(GearWarper.ThreadCount).Select(shape =>
        {
            var surface = new BodySurface(shape, Reach);
            return Array.ConvertAll(clothes, position => MathF.Min(surface.GetHeight(position)?.Height ?? Reach, Reach));
        }).ToArray();
        var used = Enumerable.Range(0, clothes.Length)
            .Where(i => heights.Max(height => height[i]) - heights.Min(height => height[i]) > SmallestDifference).ToArray();
        if (used.Length < SmallestPointCount)
            return shapes[0];

        return shapes.Zip(heights).MaxBy(item => used.Sum(i => item.Second[i] switch
        {
            < LowestHeight and > -LargestDepth => -DepthWeight,
            >= LowestHeight and < HighestHeight => 1f,
            _ => 0f
        })).First;
    }
}
