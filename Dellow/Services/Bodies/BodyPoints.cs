using Dellow.Services.ModelViewer;

namespace Dellow.Services.Bodies;

/// <summary>
/// The points of the skin in a model, by their place on the texture. Creators put the skin of the body mod into their gear as
/// it is, so its points stay at the same places, and only another body or another size has them somewhere else.
/// </summary>
internal static class BodyPoints
{
    // Fine enough to tell neighbors apart, and rough enough for what programs change when they save a model.
    private const int Steps = 4096;
    // Only some of the points are used. Which ones depends on their place, so that it is the same ones for all models.
    private const uint Share = 3;

    public static Dictionary<uint, Vector3> Read(IEnumerable<ViewerMesh> skin)
    {
        var result = new Dictionary<uint, Vector3>();
        foreach (var mesh in skin)
            foreach (var index in mesh.Indices)
            {
                var vertex = mesh.Vertices[index];
                var key = GetKey(vertex.Uv);
                // Both sides of some bodies share their place on the texture.
                if (IsUsed(key))
                    result.TryAdd(key, vertex.Position with { X = MathF.Abs(vertex.Position.X) });
            }

        return result;
    }

    /// <summary> The place on the texture that a point is stored for. </summary>
    public static Vector2 GetUv(uint key)
        => new Vector2(key >> 16, key & ushort.MaxValue) / Steps;

    private static uint GetKey(Vector2 uv)
        => (uint)(GetStep(uv.X) << 16 | GetStep(uv.Y));

    // The texture repeats.
    private static int GetStep(float value)
        => (int)MathF.Round((value - MathF.Floor(value)) * Steps) % Steps;

    private static bool IsUsed(uint key)
        => (unchecked(key * 2654435761u) >> 16) % Share == 0;
}
