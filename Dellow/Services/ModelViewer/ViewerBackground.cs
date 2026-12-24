using System.Runtime.InteropServices;

namespace Dellow.Services.ModelViewer;

/// <summary> What is behind the model. </summary>
public abstract record ViewerBackground
{
    private ViewerBackground()
    { }

    /// <summary> Changes from one color at the top of the picture to another one at the bottom. </summary>
    public sealed record Colors(Vector3 Top, Vector3 Bottom) : ViewerBackground;

    /// <summary> Fills the window without being stretched. What does not fit is cut off. </summary>
    public sealed record Picture(ViewerTexture Texture) : ViewerBackground;

    /// <summary> A place that the model stands in, which turns and moves along with it. </summary>
    public sealed record Place(ViewerScenery Scenery) : ViewerBackground;
}

/// <summary> A place of the game. The origin is where the character stands, on the ground. </summary>
/// <param name="Horizon"> The color of everything that is far away, and of the lower part of the sky. </param>
/// <param name="Sky"> The color of the sky straight above. </param>
/// <param name="Problems"> What could not be read, and why. </param>
public sealed record ViewerScenery(IReadOnlyList<SceneryMesh> Meshes, Vector3 Horizon, Vector3 Sky,
    IReadOnlyList<string> Problems);

/// <param name="Indices"> Three for each triangle, counterclockwise when seen from the front. </param>
/// <param name="Instances"> Where this mesh is, once for each time that it is there. For row vectors. </param>
public sealed record SceneryMesh(SceneryVertex[] Vertices, ushort[] Indices, SceneryMaterial Material,
    IReadOnlyList<Matrix4x4> Instances);

/// <summary> The layout has to match the input of the vertex shader. </summary>
/// <param name="Color"> How much of the second set of textures is used is in the fourth number, from zero to one. </param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SceneryVertex(Vector3 Position, Vector3 Normal, Vector2 Uv, Vector2 SecondUv, Vector4 Color);

/// <summary> Textures that are missing are null. </summary>
/// <param name="IsCutOut"> Whether parts with little opacity in the first texture are not there, as for leaves. </param>
public sealed record SceneryMaterial(ViewerTexture? Diffuse, ViewerTexture? SecondDiffuse, ViewerTexture? Normal,
    ViewerTexture? SecondNormal, bool IsCutOut, bool IsTransparent, bool HidesBackfaces);
