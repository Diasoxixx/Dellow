// Draws one mesh of the 3D viewer. This is a simple stand-in for the shaders of the game, not a copy of them.

cbuffer View : register(b0)
{
    row_major float4x4 ViewProjection;
    float3 CameraPosition;
    float Brightness;
    // Directions to the lights. They move with the camera, so that what is in view is never dark. In a place, the key light
    // is the sun and stays where it is.
    float3 KeyLight;
    float Unused0;
    float3 FillLight;
    float Unused1;
    float3 Up;
    // Not zero if the bones are used.
    float HasPose;
    // From the model to the map of what the key light reaches.
    row_major float4x4 ShadowProjection;
    // The point on the floor below the model, and how far the shadow around it reaches.
    float3 Floor;
    float FloorRadius;
    // Half of the width of the shadow map.
    float ShadowRadius;
    float FloorShadowHeight;
    float2 Unused2;
    // The colors that the surroundings give to the light, from above and from the sides.
    float3 RoomAbove;
    float Unused20;
    float3 RoomAround;
    float Unused21;
};

struct ColorRow
{
    float3 Diffuse;
    float Roughness;
    float3 Specular;
    float Metalness;
    float3 Emissive;
    // Which fabric pattern, how it lies on the texture coordinates, and how strong it is.
    float TileIndex;
    float4 TileTransform;
    float TileAlpha;
    // How much fabric glows at its edges, how much of that has its own color, and how narrow it is.
    float3 Sheen;
    // Not zero if the mask texture has the roughness.
    float MaskRoughness;
    // Which picture of a shiny ball it reflects. Below zero, the amount colors what is reflected instead of adding to it.
    float SphereIndex;
    float SphereAmount;
    // Above zero, the second row of a pair only shows where the surface is seen from the side.
    float Anisotropy;
};

#define SURFACE_SKIN 1
#define SURFACE_FACE 2
#define SURFACE_FUR 3
#define SURFACE_HAIR 4
#define SURFACE_FACE_HAIR 5
#define SURFACE_EYE 6
#define SURFACE_TATTOO 7
#define SURFACE_STOCKINGS 8
#define SURFACE_REFLECTION 9

// What plain skin is multiplied with: the usual texture and the usual setting of its materials.
#define SKIN_BRIGHTNESS 1.2

// The materials of the character are up to twice as bright as their textures, so less of the light is spread
// evenly than for gear alone. What is reflected like in a mirror stays.
#define SPREAD_LIGHT 0.72

#define HAS_NORMAL 1
#define HAS_INDEX 2
#define HAS_MASK 4
#define HAS_DIFFUSE 8
#define HAS_SPECULAR 16
#define HAS_ROWS 32
#define HAS_INDEX_ROWS 64
#define HAS_FACE_PAINT 128
#define FACE_PAINT_IN_RED 256
#define MIRRORED_FACE_PAINT 512
#define HAS_LEGACY_TATTOO 1024
#define LEGACY_TATTOO_IN_RED 2048
#define HAS_TILE_NORMALS 4096
#define HAS_TILE_ORB 8192
#define HAS_SPHERES 16384
#define HAS_VERTEX_COLORS 32768

cbuffer Material : register(b1)
{
    uint Surface;
    uint Flags;
    // Pixels with less opacity are not drawn at all in the solid pass.
    float SolidOpacity;
    // Which pictures are on it, or zero.
    float StampNumber;
    // The colors of the character, ready to be used with light.
    float3 SkinColor;
    float Unused4;
    float3 HairColor;
    float Unused5;
    float3 HighlightsColor;
    float Unused6;
    float3 FeaturesColor;
    float Unused7;
    float3 RightEyeColor;
    float Unused8;
    float3 LeftEyeColor;
    float Unused9;
    // The last number of these two is how much they cover.
    float4 LipsColor;
    float4 FacePaintColor;
    // Around the right and the left iris.
    float2 LimbalRings;
    float2 UnusedRings;
    float4 Glow;
    float4 EyeWhite;
    // What the colors of the character are multiplied with.
    float3 Tint;
    float NormalScale;
    // The pores of skin: the layer of the patterns, how strong, and how often they repeat.
    float4 SkinTile;
    // How much the edges glow, how much of that has the color of the surface, and how narrow it is.
    float3 EdgeSheen;
    float LipRoughness;
    // Which ball an eye reflects, how much, and how deep the iris is.
    float3 Eye;
    float UnusedEye;
    ColorRow Rows[32];
};

Texture2D NormalMap : register(t0);
Texture2D IndexMap : register(t1);
Texture2D MaskMap : register(t2);
Texture2D DiffuseMap : register(t3);
Texture2D SpecularMap : register(t4);
Texture2D FacePaintMap : register(t5);
Texture2D LegacyTattooMap : register(t6);
Texture2DArray TileNormals : register(t7);
Texture2DArray TileOrb : register(t8);
Texture2D<float> ShadowMap : register(t9);
// How high above the floor the lowest part of the model is.
Texture2D<float> HeightMap : register(t10);
Texture2DArray Spheres : register(t16);
SamplerState WrapSampler : register(s0);
SamplerComparisonState ShadowSampler : register(s1);
SamplerState HeightSampler : register(s2);

// A picture that is pressed onto the model, before any pose. See StampProjection.
struct Stamp
{
    float3 Position;
    float Number;
    float3 Right;
    float Strength;
    float3 Up;
    // Not zero if the texture below has one place for both sides of the body.
    float IsOnBothSides;
    float3 Forward;
    float Unused0;
    float3 Normal;
    float Unused1;
};

#define STAMP_COUNT 8

cbuffer Stamps : register(b6)
{
    float StampCount;
    float3 UnusedStamps;
    Stamp AllStamps[STAMP_COUNT];
};

Texture2D StampPictures[STAMP_COUNT] : register(t21);
SamplerState StampSampler : register(s4);

struct Bone
{
    row_major float4x4 Movement;
};

// Only for the vertex shader.
StructuredBuffer<Bone> Bones : register(t0);

struct VertexInput
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    // The direction in which the texture goes up, and whether it is mirrored. Zero if the model does not say.
    float4 Upward : BINORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float2 EyeSides : TEXCOORD2;
    uint4 Bones0 : BLENDINDICES0;
    uint4 Bones1 : BLENDINDICES1;
    float4 Amounts0 : BLENDWEIGHT0;
    float4 Amounts1 : BLENDWEIGHT1;
    float4 Color : COLOR;
};

struct PixelInput
{
    float4 Position : SV_Position;
    float3 WorldPosition : TEXCOORD3;
    float3 Normal : NORMAL;
    // The directions in which the texture goes to the right and up. Zero if the model does not say.
    float3 Rightward : TANGENT;
    float3 Upward : BINORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float2 EyeSides : TEXCOORD2;
    float4 Color : COLOR;
    // Before any pose.
    float3 ModelPosition : TEXCOORD4;
    float3 ModelNormal : TEXCOORD5;
};

// Moves a point along with its bones. Without any, it stays where it is.
void ApplyPose(VertexInput input, out float3 position, out float3 normal, out float3 upward)
{
    position = input.Position;
    normal = input.Normal;
    upward = input.Upward.xyz;
    float total = dot(input.Amounts0, 1.0) + dot(input.Amounts1, 1.0);
    if (HasPose == 0.0 || total <= 0.0)
        return;

    float4x4 movement = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        movement += Bones[input.Bones0[i]].Movement * input.Amounts0[i];
        movement += Bones[input.Bones1[i]].Movement * input.Amounts1[i];
    }

    movement /= total;
    position = mul(float4(input.Position, 1.0), movement).xyz;
    // Right angles to the surface stay right angles this way, even if a bone stretches it.
    float3x3 turn = float3x3(cross(movement[1].xyz, movement[2].xyz), cross(movement[2].xyz, movement[0].xyz),
        cross(movement[0].xyz, movement[1].xyz));
    normal = mul(input.Normal, turn);
    // Normals that the model leaves out are zero, and have to stay that way.
    normal *= rsqrt(max(dot(normal, normal), 0.000001)) * length(input.Normal);
    upward = mul(input.Upward.xyz, (float3x3)movement);
    upward *= rsqrt(max(dot(upward, upward), 0.000001)) * length(input.Upward.xyz);
}

PixelInput VertexMain(VertexInput input)
{
    PixelInput output;
    ApplyPose(input, output.WorldPosition, output.Normal, output.Upward);
    output.Rightward = cross(output.Upward, output.Normal) * input.Upward.w;
    output.Position = mul(float4(output.WorldPosition, 1.0), ViewProjection);
    output.Uv = input.Uv;
    output.SecondUv = input.SecondUv;
    output.EyeSides = input.EyeSides;
    output.Color = input.Color;
    output.ModelPosition = input.Position;
    output.ModelNormal = input.Normal;
    return output;
}

struct ShadowInput
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

ShadowInput ShadowVertexMain(VertexInput input)
{
    ShadowInput output;
    float3 position, normal, upward;
    ApplyPose(input, position, normal, upward);
    output.Position = mul(float4(position, 1.0), ShadowProjection);
    output.Uv = input.Uv;
    return output;
}

// Seen from the floor upward.
float4 HeightVertexMain(VertexInput input) : SV_Position
{
    float3 position, normal, upward;
    ApplyPose(input, position, normal, upward);
    float3 offset = position - Floor;
    // What reaches into the floor touches it.
    return float4(offset.xz / FloorRadius, max(offset.y, 0.0) / FloorShadowHeight, 1.0);
}

void ShadowMain(ShadowInput input)
{
    float4 normalMap = NormalMap.Sample(WrapSampler, input.Uv);
    float opacity = Surface == SURFACE_HAIR ? normalMap.a : Surface == 0 ? normalMap.b : 1.0;
    // See-through parts have a higher limit, but still make a shadow.
    if ((Flags & HAS_NORMAL) != 0)
        clip(opacity - min(SolidOpacity, 0.5));
}

struct Shading
{
    float3 Albedo;
    float Opacity;
    float3 Specular;
    float Roughness;
    float3 Emissive;
    float Metalness;
    float3 Normal;
    // The direction of the model without the normal map, toward the camera.
    float3 Surface;
    // How much light from the room gets here.
    float Occlusion;
    float3 Sheen;
    // How easily light goes through, for skin and hair.
    float Softness;
    // How much of the room an eye reflects.
    float Gloss;
    // The direction from the roots of hair to its tips.
    float3 Strand;
    // What a polished surface shows no matter where the light is, and what it does to the reflection of the room.
    float3 Sphere;
    float3 Reflection;
};

bool Has(uint flag)
{
    return (Flags & flag) != 0;
}

bool IsSkin()
{
    return Surface == SURFACE_SKIN || Surface == SURFACE_FACE || Surface == SURFACE_FUR;
}

bool IsHair()
{
    return Surface == SURFACE_HAIR || Surface == SURFACE_FACE_HAIR;
}

ColorRow BlendRows(ColorRow a, ColorRow b, float amount)
{
    ColorRow result;
    result.Diffuse = lerp(a.Diffuse, b.Diffuse, amount);
    result.Roughness = lerp(a.Roughness, b.Roughness, amount);
    result.Specular = lerp(a.Specular, b.Specular, amount);
    result.Metalness = lerp(a.Metalness, b.Metalness, amount);
    result.Emissive = lerp(a.Emissive, b.Emissive, amount);
    // Patterns cannot be blended, so they are read separately.
    result.TileIndex = a.TileIndex;
    result.TileTransform = a.TileTransform;
    result.TileAlpha = a.TileAlpha;
    result.Sheen = lerp(a.Sheen, b.Sheen, amount);
    result.MaskRoughness = a.MaskRoughness;
    result.SphereIndex = a.SphereIndex;
    result.SphereAmount = lerp(a.SphereAmount, b.SphereAmount, amount);
    result.Anisotropy = a.Anisotropy;
    return result;
}

// How much of the second row there is. Some fabrics show it only at their edges, which makes them change their color.
float GetBlend(ColorRow first, float amount, float nv)
{
    return first.Anisotropy > 0.0 ? amount * (1.0 - pow(max(1.0 - nv, 0.0001), 1.0 / first.Anisotropy)) : amount;
}

// Red picks one of the 16 pairs of rows, and green blends between the two.
ColorRow ReadPair(int2 pixel, int2 size, float nv)
{
    int2 wrapped = ((pixel % size) + size) % size;
    float2 index = IndexMap.Load(int3(wrapped, 0)).rg;
    int pair = clamp((int)round(index.r * 15.0), 0, 15) * 2;
    return BlendRows(Rows[pair], Rows[pair + 1], GetBlend(Rows[pair], 1.0 - index.g, nv));
}

// Neighbors in the index texture can be unrelated rows, so the colors have to be blended instead of the numbers.
ColorRow ReadIndexedRow(float2 uv, float nv)
{
    uint width, height;
    IndexMap.GetDimensions(width, height);
    int2 size = int2(width, height);
    float2 position = uv * float2(size) - 0.5;
    float2 corner = floor(position);
    float2 amount = position - corner;
    int2 pixel = int2(corner);
    ColorRow top = BlendRows(ReadPair(pixel, size, nv), ReadPair(pixel + int2(1, 0), size, nv), amount.x);
    ColorRow bottom = BlendRows(ReadPair(pixel + int2(0, 1), size, nv), ReadPair(pixel + int2(1, 1), size, nv), amount.x);
    return BlendRows(top, bottom, amount.y);
}

// Materials from before Dawntrail have the row in the alpha channel of the normal map.
ColorRow ReadLegacyRow(float alpha)
{
    float position = alpha * 15.0;
    int first = clamp((int)floor(position), 0, 15);
    return BlendRows(Rows[first], Rows[min(first + 1, 15)], saturate(position - (float)first));
}

// The direction in which the texture goes down, along the surface.
float3 ReadStrand(float3 normal, float3 position, float2 uvDx, float2 uvDy)
{
    float3 dx = ddx(position);
    float3 dy = ddy(position);
    float3 strand = (cross(dy, normal) * uvDx.y + cross(normal, dx) * uvDy.y) * sign(dot(cross(dx, dy), normal));
    // Most strands hang down, which is a good guess for hair without such a direction.
    float3 down = float3(0.0, -1.0, 0.15);
    down -= normal * dot(down, normal);
    float size = dot(strand, strand);
    return size > 1e-20 ? strand * rsqrt(size) : normalize(down + 0.0001);
}

// Works out the directions of the texture from how it lies on the screen.
float3 ApplySlope(float3 normal, float3 position, float2 uvDx, float2 uvDy, float2 slope)
{
    float3 dx = ddx(position);
    float3 dy = ddy(position);
    float3 crossY = cross(dy, normal);
    float3 crossX = cross(normal, dx);
    float3 tangent = crossY * uvDx.x + crossX * uvDy.x;
    float3 bitangent = crossY * uvDx.y + crossX * uvDy.y;
    float scale = max(dot(tangent, tangent), dot(bitangent, bitangent));
    if (scale <= 0.0)
        return normal;

    // The vertical axis of textures points down, but the green channel points up.
    float inverse = rsqrt(scale) * sign(dot(cross(dx, dy), normal));
    float depth = sqrt(saturate(1.0 - dot(slope, slope)));
    return normalize(tangent * (slope.x * inverse) - bitangent * (slope.y * inverse) + normal * max(depth, 0.05));
}

// Follows the directions of the model like the game, so that the light does not change where two pieces meet.
float3 ApplyNormalMap(PixelInput input, float3 normal, float2 slope)
{
    if (dot(input.Upward, input.Upward) < 0.01 || dot(input.Rightward, input.Rightward) < 0.01)
        return ApplySlope(normal, input.WorldPosition, ddx(input.Uv), ddy(input.Uv), slope);

    float depth = sqrt(saturate(1.0 - dot(slope, slope)));
    return normalize(normalize(input.Rightward) * slope.x + normalize(input.Upward) * slope.y + normal * max(depth, 0.05));
}

// Adds a pattern to the normal, and returns how it changes the roughness, the color and the shine.
float3 ApplyPattern(float2x2 turn, float layer, float alpha, float amount, float2 uv, float2 uvDx, float2 uvDy,
    float3 position, inout float3 normal)
{
    float3 place = float3(mul(turn, uv), layer);
    float2 dx = mul(turn, uvDx);
    float2 dy = mul(turn, uvDy);
    if (Has(HAS_TILE_NORMALS))
    {
        // Patterns that are too small to see are flat in the smaller pictures of the texture.
        float2 slope = TileNormals.SampleGrad(WrapSampler, place, dx, dy).rg * 2.0 - 1.0;
        normal = ApplySlope(normal, position, dx, dy, slope * clamp(alpha, 0.0, 2.0) * amount);
    }

    float3 neutral = float3(0.5, 1.0, 1.0);
    return Has(HAS_TILE_ORB)
        ? lerp(neutral, TileOrb.SampleGrad(WrapSampler, place, dx, dy).gba, saturate(alpha) * amount)
        : neutral;
}

struct RowPick
{
    int First;
    int Second;
    float Amount;
};

// The nearest rows are enough for patterns and pictures, which cannot be blended.
RowPick PickRows(float2 uv, float legacyRow, float nv)
{
    RowPick pick;
    pick.First = pick.Second = clamp((int)round(legacyRow * 15.0), 0, 15);
    pick.Amount = 0.0;
    if (Has(HAS_INDEX_ROWS))
    {
        uint width, height;
        IndexMap.GetDimensions(width, height);
        int2 size = int2(width, height);
        int2 pixel = (((int2)floor(uv * float2(size)) % size) + size) % size;
        float2 index = IndexMap.Load(int3(pixel, 0)).rg;
        pick.First = clamp((int)round(index.r * 15.0), 0, 15) * 2;
        pick.Second = pick.First + 1;
        pick.Amount = GetBlend(Rows[pick.First], 1.0 - index.g, nv);
    }

    return pick;
}

float3 ApplyRowPattern(ColorRow row, float amount, float2 uv, float2 dx, float2 dy, float3 position, inout float3 normal)
{
    float2x2 turn = float2x2(row.TileTransform.xy, row.TileTransform.zw);
    return ApplyPattern(turn, row.TileIndex, row.TileAlpha, amount, uv, dx, dy, position, normal);
}

float3 ApplyTiles(RowPick pick, float2 uv, float3 position, inout float3 normal)
{
    float2 dx = ddx(uv);
    float2 dy = ddy(uv);
    float3 first = ApplyRowPattern(Rows[pick.First], 1.0 - pick.Amount, uv, dx, dy, position, normal);
    float3 second = ApplyRowPattern(Rows[pick.Second], pick.Amount, uv, dx, dy, position, normal);
    return float3(first.x + second.x - 0.5, first.yz * second.yz);
}

// Moves the first number up or down by the second one, which changes nothing at one half. Zero and one stay as they are.
float SoftLight(float value, float change)
{
    value = saturate(value);
    return change <= 0.5
        ? 2.0 * value * change + value * value * (1.0 - 2.0 * change)
        : 2.0 * value * (1.0 - change) + sqrt(value) * (2.0 * change - 1.0);
}

float GetBrightness(float3 color)
{
    return dot(color, float3(0.299, 0.587, 0.114));
}

// How much a picture that lies on the face covers. It does not repeat outside of its borders.
float ReadDecal(float4 color, float2 uv, bool isInRed)
{
    bool isInside = all(uv >= 0.0) && all(uv <= 1.0);
    return isInside ? (isInRed ? color.r : color.a) : 0.0;
}

// The numbers are the ones of SkinStamper, which makes the same with the textures when the look is saved.
float4 ReadStamp(Stamp stamp, Texture2D picture, float3 position, float3 normal, float3 dx, float3 dy)
{
    float3 offset = position - stamp.Position;
    float3 place = float3(dot(offset, stamp.Right), dot(offset, stamp.Up), dot(offset, stamp.Forward));
    if (any(abs(place) >= 1.0))
        return 0.0;

    float toward = dot(normal, stamp.Normal) / max(length(normal), 0.000001);
    float strength = smoothstep(0.1, 0.35, toward) * stamp.Strength;
    float2 half2 = float2(0.5, -0.5);
    return picture.SampleGrad(StampSampler, place.xy * half2 + 0.5, float2(dot(dx, stamp.Right), dot(dx, stamp.Up)) * half2,
        float2(dot(dy, stamp.Right), dot(dy, stamp.Up)) * half2) * strength;
}

// All pictures on this point together: their light, and how much of the surface they cover.
float4 ReadStamps(PixelInput input)
{
    float3 dx = ddx(input.ModelPosition);
    float3 dy = ddy(input.ModelPosition);
    const float3 mirror = float3(-1.0, 1.0, 1.0);
    float4 result = 0.0;
    [branch]
    if (StampNumber > 0.0 && StampCount > 0.0)
    {
        [unroll]
        for (int i = 0; i < STAMP_COUNT; ++i)
        {
            [branch]
            if (i < StampCount && AllStamps[i].Number == StampNumber)
            {
                float4 color = ReadStamp(AllStamps[i], StampPictures[i], input.ModelPosition, input.ModelNormal, dx, dy);
                if (AllStamps[i].IsOnBothSides > 0.0 && color.a <= 0.0)
                    color = ReadStamp(AllStamps[i], StampPictures[i], input.ModelPosition * mirror, input.ModelNormal * mirror,
                        dx * mirror, dy * mirror);
                result = result * (1.0 - color.a) + color;
            }
        }
    }

    return result;
}

Shading ReadMaterial(PixelInput input, bool isFront)
{
    Shading result;
    result.Albedo = 0.6;
    result.Opacity = 1.0;
    result.Specular = 1.0;
    result.Roughness = 0.6;
    result.Emissive = 0.0;
    result.Metalness = 0.0;
    result.Sheen = 0.0;
    result.Softness = 0.5;
    result.Gloss = 0.0;
    result.Sphere = 0.0;
    result.Reflection = 1.0;

    // Read all of them first, because the size of the picture to use is not known inside of branches.
    float4 normalMap = NormalMap.Sample(WrapSampler, input.Uv);
    float4 mask = MaskMap.Sample(WrapSampler, input.Uv);
    // Below a picture, skin has none of its own color.
    float4 stamp = ReadStamps(input);
    float skinInfluence = Has(HAS_NORMAL) ? normalMap.b : 1.0;
    if (IsSkin())
    {
        normalMap.b *= 1.0 - stamp.a;
        normalMap.a *= Surface == SURFACE_SKIN ? 1.0 : 1.0 - stamp.a;
    }

    float3 view = normalize(CameraPosition - input.WorldPosition);
    // The iris is below the surface of the eye, so it seems to move behind it.
    float2 insideUv = input.Uv;
    if (Surface == SURFACE_EYE && Has(HAS_MASK))
    {
        float ahead = max(dot(view, normalize(input.Normal + 0.00001)), 0.35);
        float2 aside = float2(dot(view, input.Rightward), -dot(view, input.Upward)) / ahead;
        insideUv -= aside * Eye.z * mask.b;
    }

    float4 insideMask = MaskMap.Sample(WrapSampler, insideUv);
    float4 diffuse = DiffuseMap.Sample(WrapSampler, insideUv);
    float4 specular = SpecularMap.Sample(WrapSampler, input.Uv);
    float2 paintUv = input.SecondUv;
    if (Has(MIRRORED_FACE_PAINT))
        paintUv.x = 1.0 - paintUv.x;
    float paint = ReadDecal(FacePaintMap.Sample(WrapSampler, paintUv), paintUv, Has(FACE_PAINT_IN_RED));
    float tattoo = ReadDecal(LegacyTattooMap.Sample(WrapSampler, input.SecondUv), input.SecondUv, Has(LEGACY_TATTOO_IN_RED));

    float3 normal = input.Normal;
    // Some mods leave them out.
    if (dot(normal, normal) < 0.0001)
        normal = cross(ddx(input.WorldPosition), ddy(input.WorldPosition));
    normal = normalize(normal);
    float3 plainNormal = normal;
    result.Strand = ReadStrand(normal, input.WorldPosition, ddx(input.Uv), ddy(input.Uv));
    // Muscles only show on the parts of the skin that the model says.
    float bump = IsSkin() ? lerp(1.0, NormalScale, input.Color.r) : NormalScale;
    float3 mapped = ApplyNormalMap(input, normal, (normalMap.rg * 2.0 - 1.0) * bump);
    if (Has(HAS_NORMAL))
        normal = mapped;
    float nv = abs(dot(normal, view));
    // The roughness, the color and the shine.
    float3 pattern = float3(0.5, 1.0, 1.0);
    RowPick pick = PickRows(input.Uv, Has(HAS_NORMAL) ? normalMap.a : 0.0, nv);
    if ((Flags & (HAS_TILE_NORMALS | HAS_TILE_ORB)) != 0)
    {
        if (Has(HAS_ROWS))
            pattern = ApplyTiles(pick, input.Uv, input.WorldPosition, normal);
        else if (IsSkin() && SkinTile.y > 0.0)
            pattern = ApplyPattern(float2x2(SkinTile.z, 0.0, 0.0, SkinTile.w), round(SkinTile.x),
                SkinTile.y * (Has(HAS_NORMAL) ? normalMap.b : 1.0) * input.Color.a, 1.0, input.Uv, ddx(input.Uv), ddy(input.Uv),
                input.WorldPosition, normal);
    }

    result.Normal = isFront ? normal : -normal;
    // Where the surface would be on a ball in front of the camera.
    float3 right = normalize(cross(Up, view) + float3(0.00001, 0.0, 0.0));
    float2 ball = float2(dot(result.Normal, right), -dot(result.Normal, cross(view, right))) * 0.49 + 0.5;
    float4 reflection = SpecularMap.Sample(WrapSampler, ball);
    // The triangles themselves would show as edges in the shadows. Some mods have normals that point the wrong way.
    float3 flat = cross(ddx(input.WorldPosition), ddy(input.WorldPosition));
    flat *= sign(dot(flat, CameraPosition - input.WorldPosition));
    result.Surface = dot(plainNormal, flat) < 0.0 ? -plainNormal : plainNormal;
    result.Occlusion = 1.0;

    // Textures have colors as they look on the screen, but light has to be added up in their squares.
    float3 diffuseColor = diffuse.rgb * diffuse.rgb;
    if (Surface == SURFACE_SKIN || Surface == SURFACE_FACE || Surface == SURFACE_FUR)
    {
        float3 plain = Has(HAS_DIFFUSE) ? diffuseColor : 0.8;
        float influence = skinInfluence * (1.0 - stamp.a);
        if (stamp.a > 0.0)
            plain = saturate((plain * lerp(1.0, SkinColor, skinInfluence) * (1.0 - stamp.a) + stamp.rgb / max(Tint, 0.001))
                             / max(lerp(1.0, SkinColor, influence), 0.001));
        result.Albedo = plain * lerp(1.0, SkinColor, influence);
        result.Roughness = 0.5;
        float lips = Surface == SURFACE_FACE && Has(HAS_NORMAL) ? normalMap.a * LipsColor.a : 0.0;
        if (Has(HAS_MASK))
        {
            result.Specular = mask.r;
            result.Roughness = mask.g;
            // The fur of Hrothgar has something else there.
            result.Softness = Surface == SURFACE_FUR ? 0.5 : mask.b;
        }

        if (Surface == SURFACE_FUR && Has(HAS_NORMAL))
        {
            // The skin color wins where both are set.
            float3 fur = lerp(HairColor, HighlightsColor, Has(HAS_MASK) ? mask.a : 0.0);
            result.Albedo = lerp(result.Albedo, plain * fur, normalMap.a * (1.0 - normalMap.b));
        }

        result.Specular *= pattern.z * input.Color.b;
        // Lipstick is glossy.
        result.Roughness = max(SoftLight(result.Roughness * lerp(1.0, LipRoughness, lips), pattern.x), 0.2);
        result.Sheen = float3(EdgeSheen.x * input.Color.b, EdgeSheen.yz);

        // Only set for skin that has a place for this in the texture.
        if (Has(HAS_NORMAL))
            result.Emissive = Glow.rgb * normalMap.a;
        if (Has(HAS_LEGACY_TATTOO))
            result.Albedo = lerp(result.Albedo, FeaturesColor, tattoo);
        if (Surface == SURFACE_FACE)
        {
            result.Albedo = lerp(result.Albedo, LipsColor.rgb, lips);
            if (Has(HAS_FACE_PAINT))
                result.Albedo = lerp(result.Albedo, FacePaintColor.rgb, paint * FacePaintColor.a);
        }

        result.Albedo *= Tint * pattern.y;
        return result;
    }

    if (Surface == SURFACE_HAIR || Surface == SURFACE_FACE_HAIR)
    {
        float influence = Has(HAS_NORMAL) ? normalMap.b : 0.0;
        result.Albedo = lerp(HairColor, Surface == SURFACE_HAIR ? HighlightsColor : FeaturesColor, influence);
        result.Opacity = Has(HAS_NORMAL) ? normalMap.a : 1.0;
        result.Roughness = 0.5;
        if (Has(HAS_MASK))
        {
            result.Albedo *= mask.a;
            result.Specular = mask.r;
            result.Roughness = clamp(mask.g, 0.25, 1.0);
            result.Softness = mask.b;
        }

        result.Albedo *= Tint;
        result.Sheen = EdgeSheen;
        return result;
    }

    if (Surface == SURFACE_EYE)
    {
        float3 color = LeftEyeColor * input.EyeSides.x + RightEyeColor * input.EyeSides.y;
        result.Albedo = (Has(HAS_DIFFUSE) ? diffuseColor : 0.8) * lerp(EyeWhite.rgb, color, Has(HAS_MASK) ? mask.b : 0.0)
                        * Tint;
        result.Emissive = Has(HAS_MASK) ? Glow.rgb * insideMask.r : 0.0;
        // Au Ra have a bright ring at the border of the iris.
        float ring = length(insideUv - floor(insideUv) - 0.5);
        ring = smoothstep(0.138, 0.158, ring) * (1.0 - smoothstep(0.174, 0.194, ring))
               * dot(LimbalRings.yx, saturate(input.EyeSides)) * (Has(HAS_MASK) ? mask.b : 0.0);
        result.Albedo = lerp(result.Albedo, FeaturesColor * Tint, saturate(ring));
        result.Emissive += FeaturesColor * saturate(ring) * 0.25;
        if (Has(HAS_SPHERES) && Eye.y > 0.0)
        {
            float3 sphere = Spheres.SampleLevel(WrapSampler, float3(ball, round(Eye.x)), 0).rgb;
            result.Sphere = sphere * sphere * saturate(Eye.y) * (Has(HAS_MASK) ? mask.g : 0.5);
        }

        result.Roughness = 0.12;
        result.Gloss = Has(HAS_MASK) ? mask.g : 0.5;
        // Parts that do not reflect the room stay dark.
        result.Specular = lerp(0.25, 1.0, saturate(result.Gloss));
        return result;
    }

    if (Surface == SURFACE_REFLECTION)
    {
        // The light is already in the picture.
        result.Albedo = 0.0;
        result.Specular = 0.0;
        if (Has(HAS_SPECULAR))
            result.Emissive = reflection.rgb * reflection.rgb * (Has(HAS_MASK) ? mask.g : 1.0);
        result.Emissive += Has(HAS_MASK) ? Glow.rgb * mask.r : 0.0;
        return result;
    }

    if (Surface == SURFACE_TATTOO)
    {
        // Moles are the parts without the color that the character picked.
        result.Albedo = lerp(float3(0.05, 0.022, 0.015), FeaturesColor, Has(HAS_NORMAL) ? normalMap.b : 1.0);
        result.Opacity = Has(HAS_NORMAL) ? normalMap.a : 1.0;
        return result;
    }

    if (Has(HAS_ROWS))
    {
        ColorRow row;
        if (Has(HAS_INDEX_ROWS))
            row = ReadIndexedRow(input.Uv, nv);
        else
            row = ReadLegacyRow(Has(HAS_NORMAL) ? normalMap.a : 0.0);
        result.Albedo = row.Diffuse * pattern.y;
        if (Has(HAS_VERTEX_COLORS))
            result.Albedo *= input.Color.rgb * input.Color.rgb;
        result.Specular = saturate(row.Specular) * pattern.z;
        result.Roughness = row.Roughness;
        result.Metalness = saturate(row.Metalness);
        result.Emissive = row.Emissive;
        result.Sheen = row.Sheen;
        // One half in the table keeps what the texture has, zero is polished and one is dull.
        if (Has(HAS_MASK) && row.MaskRoughness > 0.0)
        {
            float change = row.Roughness * 2.0 - 1.0;
            result.Roughness = saturate(mask.g + change * (change < 0.0 ? mask.g : 1.0 - mask.g));
        }

        result.Roughness = SoftLight(result.Roughness, pattern.x);
        if (Has(HAS_SPHERES) && row.SphereAmount != 0.0)
        {
            float layer = Rows[pick.Amount > 0.5 ? pick.Second : pick.First].SphereIndex;
            float3 sphere = Spheres.SampleLevel(WrapSampler, float3(ball, round(layer)), 0).rgb;
            sphere *= sphere;
            if (row.SphereAmount > 0.0)
                result.Sphere = sphere * row.SphereAmount * 0.8;
            else
                result.Reflection = lerp(1.0, sphere, saturate(-row.SphereAmount));
        }

        if (Has(HAS_DIFFUSE))
            result.Albedo *= diffuseColor;
    }
    else if (Has(HAS_DIFFUSE))
    {
        result.Albedo = diffuseColor;
    }

    if (Has(HAS_NORMAL))
        result.Opacity = normalMap.b;
    if (Surface == SURFACE_STOCKINGS)
    {
        // Here, this is how much of the skin below shows through. All of it is solid.
        float skin = result.Opacity * (1.0 - result.Metalness);
        result.Albedo = lerp(result.Albedo, SkinColor * SKIN_BRIGHTNESS, Has(HAS_NORMAL) ? skin : 0.0);
        result.Opacity = 1.0;
    }

    if (Has(HAS_SPECULAR))
        result.Specular *= specular.rgb * specular.rgb;
    if (Has(HAS_MASK))
    {
        // The newer materials have the square root of it.
        result.Specular *= Has(HAS_ROWS) && Has(HAS_INDEX_ROWS) ? mask.r * mask.r : mask.r;
        result.Occlusion *= mask.b;
    }

    if (stamp.a > 0.0)
    {
        // It is printed onto the fabric, so metal and light are below it.
        float rest = 1.0 - stamp.a;
        result.Albedo = result.Albedo * rest + stamp.rgb * pattern.y;
        result.Metalness *= rest;
        result.Emissive *= rest;
        result.Sphere *= rest;
        result.Reflection = lerp(1.0, result.Reflection, rest);
    }

    return result;
}

// A bell curve with the area of one.
float Bell(float value, float width)
{
    return exp(-0.5 * value * value / (width * width)) / (2.50663 * width);
}

float Mirror(float cosine)
{
    return 0.0465 + 0.9535 * pow(1.0 - saturate(cosine), 5.0);
}

// Each strand is a clear, colored cylinder. Light bounces off its surface, goes through it, or bounces inside of it, after the
// model that Marschner described and the approximation that Karis presented for it.
float3 AddStrandLight(Shading surface, float3 view, float3 light, float shadow)
{
    // The details of the normal map move the bands a little, so that they do not look like rings.
    float3 strand = normalize(surface.Strand + surface.Normal * 0.05);
    float sinL = dot(strand, light);
    float sinV = dot(strand, view);
    float vl = dot(view, light);
    float cosHalf = max(cos(0.5 * abs(asin(clamp(sinV, -1.0, 1.0)) - asin(clamp(sinL, -1.0, 1.0)))), 0.05);
    float3 acrossL = light - sinL * strand;
    float3 acrossV = view - sinV * strand;
    float cosPhi = dot(acrossL, acrossV) * rsqrt(dot(acrossL, acrossL) * dot(acrossV, acrossV) + 0.0001);
    float cosHalfPhi = sqrt(saturate(0.5 + 0.5 * cosPhi));
    float width = max(surface.Roughness * surface.Roughness, 0.05);
    float sum = sinL + sinV;
    float3 color = clamp(surface.Albedo, 0.001, 1.0);

    // The scales of hair tilt the bands: the white one toward the roots, the colored one toward the tips.
    const float tilt = 0.035;
    float3 result = Bell(sum - 2.0 * tilt, width * 1.414 * cosHalfPhi + 0.02) * 0.25 * cosHalfPhi
                    * Mirror(sqrt(saturate(0.5 + 0.5 * vl)));
    float3 inside = Bell(sum - 4.0 * tilt, width * 2.0) * exp(17.0 * cosPhi - 16.78)
                    * pow(1.0 - Mirror(cosHalf * 0.5), 2.0) * Mirror(cosHalf * 0.5) * pow(color, 0.8 / cosHalf);
    float3 through = Bell(sum + tilt, width * 0.5 + 0.05) * exp(-3.65 * cosPhi - 3.98)
                     * pow(1.0 - Mirror(cosHalf), 2.0) * pow(color, 0.5 / cosHalf) * surface.Softness;
    return (surface.Specular.r * (result + inside) + through) * 3.14159 * shadow;
}

// How much of the key light gets to a point, from zero to one. The shadow is sharp next to what throws it and gets softer
// farther away, like that of a lamp with a size.
float ReadShadow(float3 position, float3 surface)
{
    const float lampSize = 0.09;
    const float sharpest = 0.004;
    const float softest = 0.022;
    const float search = 0.02;
    const int searchCount = 12;
    const int count = 24;
    // In meters.
    float width = 2.0 * ShadowRadius;
    float texel = width / 2048.0;
    float toLight = dot(surface, KeyLight);
    // The far side is always in the shadow of the near one.
    if (toLight < -0.3)
        return 0.2;

    float slant = sqrt(saturate(1.0 - toLight * toLight));
    // A small step out of the surface, so that it does not shade itself.
    float4 projected = mul(float4(position + surface * (texel * 1.5 + 0.0015 * slant), 1.0), ShadowProjection);
    float2 uv = projected.xy * float2(0.5, -0.5) + 0.5;
    float depth = projected.z - (texel + 0.0015 * slant) / width;
    // The surface itself gets closer to the light on one side, so what is compared has to follow it. The rows of the
    // projection say how the directions of the light lie in the model.
    float3 lightRight = normalize(float3(ShadowProjection[0][0], ShadowProjection[1][0], ShadowProjection[2][0]));
    float3 lightUp = normalize(float3(ShadowProjection[0][1], ShadowProjection[1][1], ShadowProjection[2][1]));
    float2 slope = float2(dot(surface, lightRight), -dot(surface, lightUp)) / max(abs(toLight), 0.25) * (toLight < 0.0 ? -1.0 : 1.0);
    slope = clamp(slope, -3.0, 3.0);

    float blocked = 0.0;
    float blockers = 0.0;
    int i;
    [loop]
    for (i = 0; i < searchCount; ++i)
    {
        float angle = i * 2.39996;
        float2 offset = float2(cos(angle), sin(angle)) * sqrt((i + 0.5) / searchCount) * (search / width);
        float found = ShadowMap.SampleLevel(HeightSampler, uv + offset, 0);
        float limit = depth + min(dot(offset, slope), 0.0) - 0.001 / width;
        if (found < limit)
        {
            blocked += limit - found;
            blockers += 1.0;
        }
    }

    if (blockers == 0.0)
        return 1.0;

    float radius = clamp(blocked / blockers * width * lampSize, max(sharpest, texel * 1.5), softest) / width;
    float light = 0.0;
    [loop]
    for (i = 0; i < count; ++i)
    {
        float angle = i * 2.39996;
        float2 offset = float2(cos(angle), sin(angle)) * sqrt((i + 0.5) / count) * radius;
        light += ShadowMap.SampleCmpLevelZero(ShadowSampler, uv + offset, depth + min(dot(offset, slope), 0.0));
    }

    // Never all of it, so that a face below a hat can still be seen.
    return lerp(0.2, 1.0, light / count);
}

float3 AddLight(Shading surface, float3 view, float3 light, float3 color, float3 reflectance, float shadow)
{
    float3 middle = normalize(view + light);
    float nl = saturate(dot(surface.Normal, light));
    float nv = max(dot(surface.Normal, view), 0.001);
    float nh = saturate(dot(surface.Normal, middle));
    float vh = saturate(dot(view, middle));
    float alpha = max(surface.Roughness * surface.Roughness, 0.02);
    float alphaSquared = alpha * alpha;
    float spread = nh * nh * (alphaSquared - 1.0) + 1.0;
    float distribution = alphaSquared / (3.14159 * spread * spread);
    float k = (surface.Roughness + 1.0) * (surface.Roughness + 1.0) / 8.0;
    float visibility = 0.25 / ((nl * (1.0 - k) + k) * (nv * (1.0 - k) + k));
    float3 fresnel = reflectance + (1.0 - reflectance) * pow(1.0 - vh, 5.0);
    float3 matte = surface.Albedo * (1.0 - surface.Metalness) * SPREAD_LIGHT;
    float3 shine = saturate(surface.Specular) * fresnel * min(distribution * visibility, 16.0) * nl * shadow;
    if (IsSkin())
    {
        // Light goes a little way through skin, red the most. That makes the edges of shadows soft and warm.
        float around = saturate((dot(surface.Normal, light) + 0.35) / 1.35);
        float3 depth = float3(0.75, 0.35, 0.25);
        depth = saturate(depth * (0.5 + surface.Softness));
        float3 through = pow(shadow, float3(0.7, 1.0, 1.1));
        return color * (matte * lerp(nl, around, depth) * through + shine);
    }

    if (IsHair())
    {
        // The side away from the light gets some of it too, because strands are not a closed surface.
        float around = saturate((dot(surface.Normal, light) + 0.3) / 1.3);
        return color * (matte * lerp(nl, around, 0.5) * shadow + AddStrandLight(surface, view, light, shadow) * around);
    }

    return color * (matte * nl * shadow + shine);
}

// The room around the model: bright above, darker below.
float3 ReadRoom(float3 direction)
{
    float height = dot(direction, Up);
    float3 room = lerp(float3(0.50, 0.50, 0.53) * RoomAround, float3(0.80, 0.84, 0.92) * RoomAbove,
        smoothstep(0.0, 1.0, height));
    return lerp(room, float3(0.24, 0.22, 0.20) * RoomAround, smoothstep(0.0, 1.0, -height));
}

// What polished surfaces show of the room. A soft window above the camera gives metal something to reflect.
float3 ReadReflection(float3 direction, float roughness)
{
    float window = saturate(dot(direction, normalize(KeyLight + Up * 0.6)));
    float3 sharp = ReadRoom(direction) + pow(window, 8.0) * 0.9;
    return lerp(sharp, ReadRoom(direction * 0.6) * 1.15, roughness);
}

// How much of the room a surface reflects, from the mobile approximation by Brian Karis.
float3 ReflectRoom(float3 reflectance, float roughness, float nv)
{
    float4 r = roughness * float4(-1.0, -0.0275, -0.572, 0.022) + float4(1.0, 0.0425, 1.04, -0.04);
    float a = min(r.x * r.x, exp2(-9.28 * nv)) * r.x + r.y;
    float2 amount = float2(-1.04, 1.04) * a + r.zw;
    return reflectance * amount.x + saturate(50.0 * max(reflectance.r, max(reflectance.g, reflectance.b))) * amount.y;
}

// Turns light into the color on the screen.
float3 ToneMap(float3 color)
{
    // Very bright colors move toward white slowly instead of all ending up the same.
    const float bright = 0.6;
    float3 rest = max(color - bright, 0.0) / (1.0 - bright);
    color = min(color, bright) + (1.0 - bright) * (1.0 - exp(-rest));
    return pow(saturate(color), 1.0 / 2.2);
}

// The light that ToneMap turns into a color.
float3 UndoToneMap(float3 color)
{
    const float bright = 0.6;
    float3 light = pow(saturate(color), 2.2);
    float3 rest = min(max(light - bright, 0.0) / (1.0 - bright), 0.998);
    return min(light, bright) - (1.0 - bright) * log(1.0 - rest);
}

// What the shaders write. With HDR, that is light, and Post.hlsl makes the picture from it.
float3 Finish(float3 color)
{
#ifdef HDR
    return min(max(color, 0.0), 60.0);
#else
    return ToneMap(color);
#endif
}

// The same for something that has the colors of the screen already.
float3 FinishScreenColor(float3 color)
{
#ifdef HDR
    return UndoToneMap(color);
#else
    return color;
#endif
}

// Black that covers as much as it would on the screen.
float FinishDarkness(float opacity)
{
#ifdef HDR
    return 1.0 - pow(saturate(1.0 - opacity), 2.2);
#else
    return opacity;
#endif
}

// Light things cover more when light is mixed than when the colors of the screen are, and dark things less. Without this,
// thin layers on eyes and the ends of dark hair would look different.
float FinishOpacity(float3 light, float opacity)
{
#ifdef HDR
    float3 color = ToneMap(light);
    float bright = max(color.r, max(color.g, color.b));
    return lerp(FinishDarkness(opacity), pow(saturate(opacity), 2.2), bright);
#else
    return opacity;
#endif
}

// A direction in two numbers from zero to one, never both zero.
float2 PackDirection(float3 direction)
{
    direction /= abs(direction.x) + abs(direction.y) + abs(direction.z);
    float2 packed = direction.xy;
    if (direction.z < 0.0)
        packed = (1.0 - abs(packed.yx)) * (packed.xy >= 0.0 ? 1.0 : -1.0);
    return clamp(packed * 0.5 + 0.5, 1.0 / 255.0, 1.0);
}

float3 UnpackDirection(float2 packed)
{
    packed = packed * 2.0 - 1.0;
    float3 direction = float3(packed, 1.0 - abs(packed.x) - abs(packed.y));
    float below = saturate(-direction.z);
    direction.xy += direction.xy >= 0.0 ? -below : below;
    return normalize(direction);
}

float4 Shade(Shading surface, float3 position)
{
    surface.Roughness = clamp(surface.Roughness, 0.08, 1.0);
    // Nothing gives back more light than it gets. Pale skin keeps its color this way.
    surface.Albedo = max(surface.Albedo, 0.0) / max(1.0, max(surface.Albedo.r, max(surface.Albedo.g, surface.Albedo.b)));
    float3 view = normalize(CameraPosition - position);
    float nv = saturate(dot(surface.Normal, view));
    // Fabric and fine hair on skin catch light at the edges, in its color and partly in their own.
    float edge = max(surface.Sheen.x, 0.0) * pow(max(1.0 - nv, 0.0001), max(surface.Sheen.z, 0.01));
    surface.Albedo += edge * lerp(1.0, surface.Albedo / (GetBrightness(surface.Albedo) + 0.001), saturate(surface.Sheen.y))
                      * (1.0 - surface.Metalness);
    float3 reflectance = lerp(0.04, surface.Albedo, surface.Metalness);
    float shadow = ReadShadow(position, surface.Surface);
    // Where the key light does not get, a part of the room is usually hidden too.
    float occlusion = surface.Occlusion * lerp(0.78, 1.0, shadow);

    float3 color = surface.Albedo * (1.0 - surface.Metalness) * ReadRoom(surface.Normal) * 0.5 * SPREAD_LIGHT * occlusion;
    color += ReflectRoom(reflectance, surface.Roughness, nv) * ReadReflection(reflect(-view, surface.Normal), surface.Roughness)
             * saturate(surface.Specular) * surface.Reflection * occlusion;
    // The picture of the ball is as bright as the light that gets there.
    color += surface.Sphere * saturate(surface.Specular) * GetBrightness(ReadRoom(surface.Normal) + shadow * 0.5) * occlusion;
    surface.Albedo *= lerp(1.0, surface.Occlusion, 0.6);
    color += AddLight(surface, view, KeyLight, float3(1.0, 0.97, 0.93) * 1.05, reflectance, shadow);
    color += AddLight(surface, view, FillLight, float3(0.85, 0.92, 1.0) * 0.3, reflectance, 1.0);
    // A faint light from behind and above keeps dark clothes apart from the background.
    float rim = pow(1.0 - nv, 4.0) * saturate(dot(surface.Normal, Up) * 0.5 + 0.5);
    color += (surface.Albedo * SPREAD_LIGHT + 0.06) * rim * 0.35 * occlusion;
    if (Surface == SURFACE_EYE)
    {
        // The eye is wet, so it shows the window of the room as a small bright spot.
        float3 mirrored = reflect(-view, surface.Normal);
        float spot = smoothstep(0.955, 0.985, dot(mirrored, normalize(KeyLight + Up * 0.5)));
        color += (spot * 1.1 + ReadRoom(mirrored) * 0.05) * surface.Gloss;
    }

    return float4(Finish(color * Brightness + surface.Emissive), surface.Opacity);
}

struct FloorInput
{
    float4 Position : SV_Position;
    float2 Offset : TEXCOORD0;
};

FloorInput FloorVertexMain(uint number : SV_VertexID)
{
    const float2 corners[6] = {
        float2(-1.0, -1.0), float2(-1.0, 1.0), float2(1.0, 1.0),
        float2(-1.0, -1.0), float2(1.0, 1.0), float2(1.0, -1.0)
    };
    FloorInput output;
    output.Offset = corners[number];
    float3 position = Floor + float3(output.Offset.x, 0.0, output.Offset.y) * FloorRadius;
    output.Position = mul(float4(position, 1.0), ViewProjection);
    return output;
}

// The closer something is to the floor, the less light gets below it.
float ReadFloorShadow(float2 offset)
{
    const int count = 48;
    float2 uv = offset * float2(0.5, -0.5) + 0.5;
    float reach = 0.16 / (2.0 * FloorRadius);
    float dark = 0.0;
    float total = 0.0;
    [unroll]
    for (int i = 0; i < count; ++i)
    {
        float angle = i * 2.39996;
        float distance = (i + 0.5) / count;
        float height = HeightMap.SampleLevel(HeightSampler, uv + float2(cos(angle), sin(angle)) * distance * reach, 0);
        float weight = 1.0 - 0.7 * distance;
        dark += pow(1.0 - height, 3.0) * weight;
        total += weight;
    }

    return dark / total * 0.8 * saturate((1.0 - length(offset)) * 4.0);
}

float4 FloorMain(FloorInput input) : SV_Target
{
    return float4(0.0, 0.0, 0.0, FinishDarkness(ReadFloorShadow(input.Offset)));
}

struct ModelOutput
{
    float4 Color : SV_Target0;
    // For Post.hlsl: how much ambient occlusion shows, how much it glows, and the direction of the surface.
    float4 Details : SV_Target1;
};

// Faces look dirty with it, and eyes and hair have their own shading.
float GetOcclusionAmount(PixelInput input)
{
    if (Surface == SURFACE_EYE || Surface == SURFACE_REFLECTION)
        return 0.0;
    if (Surface == SURFACE_FACE || Surface == SURFACE_FACE_HAIR || Surface == SURFACE_TATTOO)
        return 0.2;
    // Up the neck, it gets less and less until it is the same as on the face. Otherwise there is a line where they meet.
    if (Surface == SURFACE_SKIN || Surface == SURFACE_FUR)
        return lerp(0.6, 0.2, smoothstep(0.0, 0.5, input.EyeSides.x));
    return Surface == SURFACE_HAIR ? 0.5 : 1.0;
}

float GetGlow(Shading surface)
{
    // These have the light of the room in there.
    if (Surface == SURFACE_REFLECTION)
        return 0.0;

    // Their patterns are fine lines, which more light around them would wash out.
    if (Surface == SURFACE_EYE)
        return 0.0;

    float glow = max(surface.Emissive.r, max(surface.Emissive.g, surface.Emissive.b));
    return saturate((glow - 0.05) * 2.0);
}

ModelOutput SolidMain(PixelInput input, bool isFront : SV_IsFrontFace)
{
    Shading surface = ReadMaterial(input, isFront);
    clip(surface.Opacity - SolidOpacity);
    ModelOutput output;
    output.Color = float4(Shade(surface, input.WorldPosition).rgb, 1.0);
    output.Details = float4(GetOcclusionAmount(input), GetGlow(surface), PackDirection(surface.Surface));
    return output;
}

ModelOutput TransparentMain(PixelInput input, bool isFront : SV_IsFrontFace)
{
    Shading surface = ReadMaterial(input, isFront);
    // The solid pass has already drawn the rest.
    clip(SolidOpacity - surface.Opacity - 0.0001);
    clip(surface.Opacity - 0.01);
    ModelOutput output;
    output.Color = Shade(surface, input.WorldPosition);
    output.Color.a = FinishOpacity(output.Color.rgb, output.Color.a);
    output.Details = float4(GetOcclusionAmount(input), GetGlow(surface), 0.0, output.Color.a);
    return output;
}
