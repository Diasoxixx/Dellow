using System.Runtime.InteropServices;

namespace Dellow.Services.ModelViewer;

/// <summary> Everything that is needed to draw a model, without any connection to the game or the graphics card. </summary>
/// <param name="HiddenPartCount"> Parts that the look or the item turns off. They are not in the meshes. </param>
/// <param name="Problems"> The materials and textures that could not be read, and why. </param>
public sealed record ViewerModel(IReadOnlyList<ViewerMesh> Meshes, Vector3 Minimum, Vector3 Maximum, int HiddenPartCount,
    IReadOnlyList<string> Problems)
{
    public Vector3 Center
        => (Minimum + Maximum) / 2f;

    public float Radius
        => Math.Max((Maximum - Minimum).Length() / 2f, 0.001f);
}

/// <param name="Indices"> Three for each triangle, counterclockwise when seen from the front. </param>
public sealed record ViewerMesh(ViewerVertex[] Vertices, ushort[] Indices, ViewerMaterial Material);

/// <summary> The layout has to match the input of the vertex shader. </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ViewerVertex(Vector3 Position, Vector3 Normal, Vector2 Uv);

/// <summary> The numbers have to match the ones in the shader. </summary>
public enum ViewerSurface
{
    /// <summary> Colored by textures, and by a table of colors that dyes change. </summary>
    Gear = 0,
    Skin = 1,
    Hair = 2
}

/// <summary> How a surface looks. Textures that are missing are null. </summary>
/// <param name="Rows"> The table of colors, or null. </param>
/// <param name="HasIndexRows"> Whether the rows are used in pairs that the index texture picks, instead of one after another. </param>
/// <param name="Tint"> The skin or hair color. Unused for gear. </param>
public sealed record ViewerMaterial(ViewerSurface Surface, bool IsTransparent, bool HidesBackfaces, ViewerTexture? Normal,
    ViewerTexture? Index, ViewerTexture? Mask, ViewerTexture? Diffuse, ViewerTexture? Specular, ViewerColorRow[]? Rows,
    bool HasIndexRows, Vector3 Tint)
{
    public static readonly ViewerMaterial Unknown = new(ViewerSurface.Gear, false, false, null, null, null, null, null, null,
        false, Vector3.One);
}

/// <summary> One row of the table of colors. The layout has to match the one in the shader. </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ViewerColorRow
{
    public Vector3 Diffuse;
    public float Roughness;
    public Vector3 Specular;
    public float Metalness;
    public Vector3 Emissive;
    private readonly float _unused;
}
