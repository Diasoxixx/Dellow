using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

/// <summary> Everything that is needed to draw a model, without any connection to the game or the graphics card. </summary>
/// <param name="HiddenPartCount"> Parts that the look or the item turns off. They are not in the meshes. </param>
/// <param name="Problems"> The materials and textures that could not be read, and why. </param>
/// <param name="Face"> Where the face is, or null if there is none. </param>
public sealed record ViewerModel(IReadOnlyList<ViewerMesh> Meshes, ViewerBounds Bounds, int HiddenPartCount,
    IReadOnlyList<string> Problems, ViewerBounds? Face = null)
{
    /// <summary> The materials that are nowhere. What uses them is not in the meshes. </summary>
    public IReadOnlyList<MissingMaterial> MissingMaterials { get; init; } = [];

    /// <summary> The names of the bones that the points of the meshes follow. </summary>
    public IReadOnlyList<string> Bones { get; init; } = [];

    /// <summary> The weapons, which are next to the character until something moves their bones. </summary>
    public IReadOnlyList<ViewerWeapon> Weapons { get; init; } = [];

    /// <summary> Around the character without its weapons, or null without a character. </summary>
    public ViewerBounds? Character { get; init; }

    /// <summary> What was read and what was left out, to find out why something looks wrong. Has no names of characters. </summary>
    public string Report { get; init; } = string.Empty;

    /// <summary> The fabric patterns that the rows of colors pick from, as normal maps. Gear is smooth without them. </summary>
    public ViewerTextureArray? TileNormals { get; init; }

    /// <summary> How the same patterns change the roughness, the color and the shine, in the channels after red. </summary>
    public ViewerTextureArray? TileOrb { get; init; }

    /// <summary> Pictures of shiny balls, which rows of colors and eyes reflect. </summary>
    public ViewerTextureArray? Spheres { get; init; }
}

/// <param name="Name"> The name of the file. </param>
/// <param name="PieceName"> What the material is for. </param>
/// <param name="GamePaths"> Where the game looks for it. </param>
/// <param name="Similar"> The paths of others in the same model, starting with the one with the closest name. </param>
public sealed record MissingMaterial(string Name, string PieceName, IReadOnlyList<string> GamePaths, IReadOnlyList<string> Similar);

/// <param name="Bone"> The bone in <see cref="ViewerModel.Bones"/> that all of the weapon follows. </param>
/// <param name="Shift"> How far it was moved to be next to the character. </param>
public sealed record ViewerWeapon(string Bone, Vector3 Shift, PrimaryId Id, bool IsOffHand);

public readonly record struct ViewerBounds(Vector3 Minimum, Vector3 Maximum)
{
    public Vector3 Center
        => (Minimum + Maximum) / 2f;

    public float Radius
        => Math.Max((Maximum - Minimum).Length() / 2f, 0.001f);
}

/// <param name="Indices"> Three for each triangle, counterclockwise when seen from the front. </param>
public sealed record ViewerMesh(ViewerVertex[] Vertices, ushort[] Indices, ViewerMaterial Material)
{
    /// <summary> The path of the model in the game that this is from. </summary>
    public string ModelPath { get; init; } = string.Empty;

    /// <summary> The number of the mesh in that model. </summary>
    public int MeshIndex { get; init; } = -1;

    /// <summary> Whether the triangles are the other way around in that model. </summary>
    public bool IsTurned { get; init; }

    /// <summary> Whether it is a piece of gear that is worn, and not a weapon or a part of the character. </summary>
    public bool IsGear { get; init; }

    /// <summary> Whether it has the skin of the body on it, which gear also has. </summary>
    public bool IsSkin { get; init; }

    /// <summary> Whether pictures for the skin can be on it. </summary>
    /// <remarks>
    /// Many face mods give the teeth their own material with the shader of faces. They are close behind the cheeks and the chin,
    /// and would get a part of a picture there.
    /// </remarks>
    public bool TakesSkinPictures
        => Material is { Surface: ViewerSurface.Skin or ViewerSurface.Face or ViewerSurface.Fur, Path.Length: > 0 }
           && !Material.Path.EndsWith("_teeth.mtrl", StringComparison.OrdinalIgnoreCase);

    /// <summary> Whether pictures for this piece of gear can be on it. </summary>
    public bool TakesGearPictures
        => IsGear && ModelPath.Length > 0 && Material is { Surface: ViewerSurface.Gear, TakesPictures: true, Path.Length: > 0 } && HasLayout;

    private bool? _hasLayout;

    /// <summary> Whether different places have different parts of the texture. Gear with a single color often has just one point. </summary>
    private bool HasLayout
        => _hasLayout ??= FindLayout();

    private bool FindLayout()
    {
        const float smallest = 1e-9f;
        var (all, usable) = (0f, 0f);
        for (var i = 0; i + 2 < Indices.Length; i += 3)
        {
            var (a, b, c) = (Vertices[Indices[i]], Vertices[Indices[i + 1]], Vertices[Indices[i + 2]]);
            var area = Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length();
            var (first, second) = (b.Uv - a.Uv, c.Uv - a.Uv);
            all += area;
            if (MathF.Abs(first.X * second.Y - first.Y * second.X) > smallest)
                usable += area;
        }

        return usable > all / 2f;
    }
}

/// <summary> The layout has to match the input of the vertex shader. </summary>
/// <param name="SecondUv"> Where face paint and tattoos are on the texture. </param>
/// <param name="Upward">
/// The direction along the surface in which the texture goes up. The last number is 1 or -1, for whether the texture is
/// mirrored. All of it is zero if the model does not say.
/// </param>
/// <param name="EyeSides">
/// How much of the color of the left and of the right eye it has. On the skin of the body, the first number is how much it follows
/// the neck. Not used for anything else.
/// </param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct ViewerVertex(Vector3 Position, Vector3 Normal, Vector4 Upward, Vector2 Uv, Vector2 SecondUv,
    Vector2 EyeSides)
{
    public ViewerBoneWeights Weights { get; init; }

    /// <summary>
    /// The colors that the model has at this point, from zero to one. On skin, they are how much the muscles show, nothing, the
    /// shine and the pores. On gear, they are a color and the opacity.
    /// </summary>
    public Vector4 Color { get; init; } = Vector4.One;
}

/// <summary> Up to eight bones that a point follows, and how much. Without any weight, it stays where it is. </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ViewerBoneWeights
{
    public const int Count = 8;

    /// <summary> Numbers in <see cref="ViewerModel.Bones"/>. </summary>
    public BoneNumbers Bones;

    /// <summary> From 0 to 255. All of them together are 255, or zero. </summary>
    public BoneAmounts Amounts;

    /// <param name="weights"> The bones and how much of each, starting with the strongest. All of them together are one. </param>
    public static ViewerBoneWeights Create(ReadOnlySpan<(ushort Bone, float Weight)> weights)
    {
        var result = new ViewerBoneWeights();
        var rest = (int)byte.MaxValue;
        for (var number = 0; number < Math.Min(weights.Length, Count); ++number)
        {
            var (bone, weight) = weights[number];
            var amount = Math.Min((int)MathF.Round(weight * byte.MaxValue), rest);
            result.Bones[number] = bone;
            result.Amounts[number] = (byte)amount;
            rest -= amount;
        }

        // What rounding left over goes to the strongest one.
        result.Amounts[0] += (byte)rest;
        return result;
    }

    /// <summary> How the bones move a point. The same as in the vertex shader. </summary>
    /// <param name="bones"> The movement of each bone. The others stay where they are. </param>
    public readonly Matrix4x4 GetMovement(ReadOnlySpan<Matrix4x4> bones)
    {
        var result = new Matrix4x4();
        var total = 0f;
        for (var i = 0; i < Count; ++i)
        {
            if (Amounts[i] == 0)
                continue;

            var amount = Amounts[i] / (float)byte.MaxValue;
            total += amount;
            result += (Bones[i] < bones.Length ? bones[Bones[i]] : Matrix4x4.Identity) * amount;
        }

        return total > 0f ? result : Matrix4x4.Identity;
    }

    [InlineArray(Count)]
    public struct BoneNumbers
    {
        private ushort _first;
    }

    [InlineArray(Count)]
    public struct BoneAmounts
    {
        private byte _first;
    }
}

/// <summary> The numbers have to match the ones in the shader. </summary>
public enum ViewerSurface
{
    /// <summary> Colored by textures, and by a table of colors that dyes change. </summary>
    Gear = 0,
    Skin = 1,
    /// <summary> Skin with a mask for the lips, and with face paint. </summary>
    Face = 2,
    /// <summary> Skin with a mask for fur in the hair colors. </summary>
    Fur = 3,
    Hair = 4,
    /// <summary> Eyebrows, eyelashes and beards, which use the feature color instead of highlights. </summary>
    FaceHair = 5,
    Eye = 6,
    /// <summary> Moles and tattoos on their own layer. </summary>
    Tattoo = 7,
    /// <summary> Thin fabric over skin, which are both one surface. </summary>
    Stockings = 8,
    /// <summary> Shows a picture of a shiny ball, which moves with the camera. The picture is in the specular texture. </summary>
    Reflection = 9
}

/// <summary>
/// The colors that a character picked. They are linear, which means the squares of what is saved for the screen.
/// The layout has to match the one in the shader.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ViewerColors
{
    public Vector3 Skin;
    private readonly float _unused0;
    public Vector3 Hair;
    private readonly float _unused1;
    /// <summary> The same as the hair if there are no highlights. </summary>
    public Vector3 Highlights;
    private readonly float _unused2;
    /// <summary> Tattoos, scales, limbal rings and the like. </summary>
    public Vector3 Features;
    private readonly float _unused3;
    public Vector3 RightEye;
    private readonly float _unused4;
    public Vector3 LeftEye;
    private readonly float _unused5;
    /// <summary> The fourth number is how much of the skin the lipstick covers, from zero to one. </summary>
    public Vector4 Lips;
    /// <summary> The fourth number is how much of the skin the face paint covers, from zero to one. </summary>
    public Vector4 FacePaint;
    /// <summary> How bright the ring around the right and the left iris is. </summary>
    public Vector2 LimbalRings;
    private readonly Vector2 _unused6;

    public static readonly ViewerColors White = new()
    {
        Skin = Vector3.One,
        Hair = Vector3.One,
        Highlights = Vector3.One,
        Features = Vector3.One,
        RightEye = Vector3.One,
        LeftEye = Vector3.One
    };
}

/// <summary> How a surface looks. Textures that are missing are null. </summary>
public sealed record ViewerMaterial(ViewerSurface Surface, bool IsTransparent, bool HidesBackfaces)
{
    public const float DefaultAlphaThreshold = 0.5f;

    /// <summary> Where the game looks for it, or empty if it was not found. </summary>
    public string Path { get; init; } = string.Empty;

    /// <summary> Where it is from, for the report. </summary>
    public string Description { get; init; } = "not read";

    public ViewerTexture? Normal { get; init; }
    public ViewerTexture? Index { get; init; }
    public ViewerTexture? Mask { get; init; }
    public ViewerTexture? Diffuse { get; init; }
    public ViewerTexture? Specular { get; init; }

    /// <summary> Only for faces. The shape is in the alpha channel or, for formats without one, in the red channel. </summary>
    public ViewerTexture? FacePaint { get; init; }

    /// <summary> The tattoo of characters from the first version of the game, only for the body. Works like face paint. </summary>
    public ViewerTexture? LegacyTattoo { get; init; }

    /// <summary> Whether the face paint is on the other side. </summary>
    public bool MirrorsFacePaint { get; init; }

    /// <summary> Gear is cut out where its opacity is lower than this. </summary>
    public float AlphaThreshold { get; init; } = DefaultAlphaThreshold;

    /// <summary> What the color of skin, hair and eyes is multiplied with, ready to be used with light. </summary>
    public Vector3 Tint { get; init; } = Vector3.One;

    /// <summary> How strong the normal map is. For skin, this is how much the muscles show. </summary>
    public float NormalScale { get; init; } = 1f;

    /// <summary> How rough lips with a color are, compared to the same lips without. </summary>
    public float LipRoughness { get; init; } = 1f;

    /// <summary> The pores of skin: the layer of the patterns, how strong it is, and how often it repeats on the texture. </summary>
    public Vector4 SkinTile { get; init; }

    /// <summary> How much skin and hair glow at the edges, how much of that has their color, and how narrow it is. </summary>
    public Vector3 Sheen { get; init; }

    /// <summary> Which of the shiny balls an eye reflects, and how much. </summary>
    public Vector2 EyeSphere { get; init; }

    /// <summary> How far the iris is below the surface of the eye. </summary>
    public float IrisDepth { get; init; }

    /// <summary> Whether the colors of the points change the color of gear. </summary>
    public bool HasVertexColors { get; init; }

    /// <summary> The color in which the glowing parts of eyes and skin glow. Black if there are none. </summary>
    public Vector3 Glow { get; init; }

    /// <summary> The color of the white part of eyes. </summary>
    public Vector3 EyeWhite { get; init; } = Vector3.One;

    /// <summary> The table of colors, or null. </summary>
    public ViewerColorRow[]? Rows { get; init; }

    /// <summary> Whether the rows are used in pairs that the index texture picks, instead of one after another. </summary>
    public bool HasIndexRows { get; init; }

    /// <summary> Whether Dellow knows how to put a picture into the textures of this gear. </summary>
    public bool TakesPictures { get; init; }

    /// <summary> The colors of the character. Unused for gear. </summary>
    public ViewerColors Colors { get; init; } = ViewerColors.White;

    public static readonly ViewerMaterial Unknown = new(ViewerSurface.Gear, false, false);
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
    /// <summary> The layer of the fabric patterns. </summary>
    public float TileIndex;
    /// <summary> How the pattern lies on the texture coordinates: UU, UV, VU and VV. </summary>
    public Vector4 TileTransform;
    /// <summary> How strong the pattern is, from zero to one. </summary>
    public float TileAlpha;
    /// <summary> How much fabric glows at its edges, how much of that has its own color, and how narrow it is. </summary>
    public Vector3 Sheen;
    /// <summary> Whether the mask texture has the roughness, from zero to one. Older materials have something else there. </summary>
    public float MaskRoughness;
    /// <summary> Which shiny ball it reflects. </summary>
    public float SphereIndex;
    /// <summary> How much of the ball there is. Below zero, it colors what is reflected instead of adding to it. </summary>
    public float SphereAmount;
    /// <summary> Above zero, the second row of a pair only shows where the surface is seen from the side. </summary>
    public float Anisotropy;
}
