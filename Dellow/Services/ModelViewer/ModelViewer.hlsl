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
    float3 Unused;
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

cbuffer Material : register(b1)
{
    uint Surface;
    uint Flags;
    // Pixels with less opacity are not drawn at all in the solid pass.
    float SolidOpacity;
    float Unused3;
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
    float4 Glow;
    float4 EyeWhite;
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
SamplerState WrapSampler : register(s0);
SamplerComparisonState ShadowSampler : register(s1);
SamplerState HeightSampler : register(s2);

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
};

bool Has(uint flag)
{
    return (Flags & flag) != 0;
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
    result.Unused = 0.0;
    return result;
}

// Red picks one of the 16 pairs of rows, and green blends between the two.
ColorRow ReadPair(int2 pixel, int2 size)
{
    int2 wrapped = ((pixel % size) + size) % size;
    float2 index = IndexMap.Load(int3(wrapped, 0)).rg;
    int pair = clamp((int)round(index.r * 15.0), 0, 15);
    return BlendRows(Rows[pair * 2], Rows[pair * 2 + 1], 1.0 - index.g);
}

// Neighbors in the index texture can be unrelated rows, so the colors have to be blended instead of the numbers.
ColorRow ReadIndexedRow(float2 uv)
{
    uint width, height;
    IndexMap.GetDimensions(width, height);
    int2 size = int2(width, height);
    float2 position = uv * float2(size) - 0.5;
    float2 corner = floor(position);
    float2 amount = position - corner;
    int2 pixel = int2(corner);
    ColorRow top = BlendRows(ReadPair(pixel, size), ReadPair(pixel + int2(1, 0), size), amount.x);
    ColorRow bottom = BlendRows(ReadPair(pixel + int2(0, 1), size), ReadPair(pixel + int2(1, 1), size), amount.x);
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

// Adds the fabric pattern of a row to the normal, and returns how much light reaches the inside of it.
float ApplyTile(ColorRow row, float amount, float2 uv, float2 uvDx, float2 uvDy, float3 position, inout float3 normal)
{
    float strength = saturate(row.TileAlpha) * amount;
    float2x2 turn = float2x2(row.TileTransform.xy, row.TileTransform.zw);
    float3 place = float3(mul(turn, uv), row.TileIndex);
    float2 dx = mul(turn, uvDx);
    float2 dy = mul(turn, uvDy);
    if (Has(HAS_TILE_NORMALS))
    {
        float2 slope = TileNormals.SampleGrad(WrapSampler, place, dx, dy).rg * 2.0 - 1.0;
        normal = ApplySlope(normal, position, dx, dy, slope * strength);
    }

    return Has(HAS_TILE_ORB) ? lerp(1.0, TileOrb.SampleGrad(WrapSampler, place, dx, dy).r, strength) : 1.0;
}

// The nearest pair of rows is enough for the pattern.
float ApplyTiles(float2 uv, float legacyRow, float3 position, inout float3 normal)
{
    int first = clamp((int)round(legacyRow * 15.0), 0, 15);
    int second = first;
    float amount = 0.0;
    if (Has(HAS_INDEX_ROWS))
    {
        uint width, height;
        IndexMap.GetDimensions(width, height);
        int2 size = int2(width, height);
        int2 pixel = (((int2)floor(uv * float2(size)) % size) + size) % size;
        float2 index = IndexMap.Load(int3(pixel, 0)).rg;
        first = clamp((int)round(index.r * 15.0), 0, 15) * 2;
        second = first + 1;
        amount = 1.0 - index.g;
    }

    float2 dx = ddx(uv);
    float2 dy = ddy(uv);
    float light = ApplyTile(Rows[first], 1.0 - amount, uv, dx, dy, position, normal);
    return light * ApplyTile(Rows[second], amount, uv, dx, dy, position, normal);
}

// How much a picture that lies on the face covers. It does not repeat outside of its borders.
float ReadDecal(float4 color, float2 uv, bool isInRed)
{
    bool isInside = all(uv >= 0.0) && all(uv <= 1.0);
    return isInside ? (isInRed ? color.r : color.a) : 0.0;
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

    // Read all of them first, because the size of the picture to use is not known inside of branches.
    float4 normalMap = NormalMap.Sample(WrapSampler, input.Uv);
    float4 mask = MaskMap.Sample(WrapSampler, input.Uv);
    float4 diffuse = DiffuseMap.Sample(WrapSampler, input.Uv);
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
    float3 mapped = ApplyNormalMap(input, normal, normalMap.rg * 2.0 - 1.0);
    if (Has(HAS_NORMAL))
        normal = mapped;
    float tileLight = 1.0;
    if (Has(HAS_ROWS) && (Flags & (HAS_TILE_NORMALS | HAS_TILE_ORB)) != 0)
        tileLight = ApplyTiles(input.Uv, Has(HAS_NORMAL) ? normalMap.a : 0.0, input.WorldPosition, normal);
    result.Normal = isFront ? normal : -normal;
    // Where the surface would be on a ball in front of the camera.
    float3 view = normalize(CameraPosition - input.WorldPosition);
    float3 right = normalize(cross(Up, view) + float3(0.00001, 0.0, 0.0));
    float2 ball = float2(dot(result.Normal, right), -dot(result.Normal, cross(view, right))) * 0.49 + 0.5;
    float4 reflection = SpecularMap.Sample(WrapSampler, ball);
    // The triangles themselves would show as edges in the shadows. Some mods have normals that point the wrong way.
    float3 flat = cross(ddx(input.WorldPosition), ddy(input.WorldPosition));
    flat *= sign(dot(flat, CameraPosition - input.WorldPosition));
    result.Surface = dot(plainNormal, flat) < 0.0 ? -plainNormal : plainNormal;
    result.Occlusion = tileLight;

    // Textures have colors as they look on the screen, but light has to be added up in their squares.
    float3 diffuseColor = diffuse.rgb * diffuse.rgb;
    if (Surface == SURFACE_SKIN || Surface == SURFACE_FACE || Surface == SURFACE_FUR)
    {
        float3 plain = Has(HAS_DIFFUSE) ? diffuseColor : 0.8;
        float influence = Has(HAS_NORMAL) ? normalMap.b : 1.0;
        result.Albedo = plain * lerp(1.0, SkinColor, influence);
        result.Roughness = 0.5;
        if (Has(HAS_MASK))
        {
            result.Specular = mask.r;
            result.Roughness = clamp(mask.g, 0.25, 1.0);
            // The fur of Hrothgar has something else there.
            result.Softness = Surface == SURFACE_FUR ? 0.5 : mask.b;
        }

        if (Surface == SURFACE_FUR && Has(HAS_NORMAL))
        {
            // The skin color wins where both are set.
            float3 fur = lerp(HairColor, HighlightsColor, Has(HAS_MASK) ? mask.a : 0.0);
            result.Albedo = lerp(result.Albedo, plain * fur, normalMap.a * (1.0 - normalMap.b));
        }

        // Only set for skin that has a place for this in the texture.
        if (Has(HAS_NORMAL))
            result.Emissive = Glow.rgb * normalMap.a;
        if (Has(HAS_LEGACY_TATTOO))
            result.Albedo = lerp(result.Albedo, FeaturesColor, tattoo);
        if (Surface == SURFACE_FACE)
        {
            float lips = Has(HAS_NORMAL) ? normalMap.a * LipsColor.a : 0.0;
            result.Albedo = lerp(result.Albedo, LipsColor.rgb, lips);
            if (Has(HAS_FACE_PAINT))
                result.Albedo = lerp(result.Albedo, FacePaintColor.rgb, paint * FacePaintColor.a);
        }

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

        return result;
    }

    if (Surface == SURFACE_EYE)
    {
        float3 color = LeftEyeColor * input.EyeSides.x + RightEyeColor * input.EyeSides.y;
        result.Albedo = (Has(HAS_DIFFUSE) ? diffuseColor : 0.8) * lerp(EyeWhite.rgb, color, Has(HAS_MASK) ? mask.b : 0.0);
        result.Emissive = Has(HAS_MASK) ? Glow.rgb * mask.r : 0.0;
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
            row = ReadIndexedRow(input.Uv);
        else
            row = ReadLegacyRow(Has(HAS_NORMAL) ? normalMap.a : 0.0);
        result.Albedo = row.Diffuse;
        result.Specular = row.Specular;
        result.Roughness = row.Roughness;
        result.Metalness = saturate(row.Metalness);
        result.Emissive = row.Emissive;
        result.Sheen = row.Sheen;
        if (Has(HAS_MASK) && row.MaskRoughness > 0.0)
            result.Roughness *= mask.g;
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
        result.Albedo = lerp(result.Albedo, SkinColor * 0.8, Has(HAS_NORMAL) ? skin : 0.0);
        result.Opacity = 1.0;
    }

    if (Has(HAS_SPECULAR))
        result.Specular *= specular.rgb * specular.rgb;
    if (Has(HAS_MASK))
    {
        result.Specular *= mask.r;
        result.Occlusion *= mask.b;
    }

    return result;
}

bool IsSkin()
{
    return Surface == SURFACE_SKIN || Surface == SURFACE_FACE || Surface == SURFACE_FUR;
}

bool IsHair()
{
    return Surface == SURFACE_HAIR || Surface == SURFACE_FACE_HAIR;
}

// Strands shine in a band across them instead of in a spot.
float3 AddStrandLight(Shading surface, float3 middle)
{
    // The details of the normal map move the band a little, so that it does not look like a ring.
    float3 strand = normalize(surface.Strand + surface.Normal * 0.05);
    float along = dot(strand, middle);
    float across = sqrt(saturate(1.0 - along * along));
    float narrow = pow(across, lerp(120.0, 20.0, surface.Roughness));
    float wide = pow(across, 12.0);
    float strength = surface.Specular.r * (1.0 - 0.6 * surface.Roughness);
    return strength * (narrow * 0.3 * (0.25 + surface.Albedo) + wide * 0.35 * surface.Albedo);
}

// How much of the key light gets to a point, from zero to one.
float ReadShadow(float3 position, float3 surface)
{
    const float softness = 0.006;
    // A small step out of the surface, so that it does not shade itself.
    float texel = 2.0 * ShadowRadius / 2048.0;
    float slant = sqrt(saturate(1.0 - pow(dot(surface, KeyLight), 2.0)));
    float3 place = position + surface * (texel * 1.5 + softness * 0.7 * slant);
    float4 projected = mul(float4(place, 1.0), ShadowProjection);
    float2 uv = projected.xy * float2(0.5, -0.5) + 0.5;
    float radius = max(softness / (2.0 * ShadowRadius), 1.5 / 2048.0);
    float depth = projected.z - texel / (2.0 * ShadowRadius);
    float light = 0.0;
    [unroll]
    for (int i = 0; i < 16; ++i)
    {
        float angle = i * 2.39996;
        float2 offset = float2(cos(angle), sin(angle)) * sqrt((i + 0.5) / 16.0);
        light += ShadowMap.SampleCmpLevelZero(ShadowSampler, uv + offset * radius, depth);
    }

    // Never all of it, so that a face below a hat can still be seen.
    return lerp(0.2, 1.0, light / 16.0);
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
    float3 fresnel = reflectance + (1.0 - reflectance) * pow(1.0 - vh, 5.0) * (1.0 - surface.Roughness);
    float3 matte = surface.Albedo * (1.0 - surface.Metalness);
    float3 shine = fresnel * min(distribution * visibility, 16.0) * nl * shadow;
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
        // Light from behind comes through thin strands.
        float behind = pow(saturate(dot(-view, light) * 0.5 + 0.5), 4.0) * (1.0 - nl);
        shine = AddStrandLight(surface, middle) * nl * shadow + surface.Albedo * behind * surface.Softness * 0.6;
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
float3 Finish(float3 color)
{
    // Very bright colors move toward white slowly instead of all ending up the same.
    const float bright = 0.6;
    float3 rest = max(color - bright, 0.0) / (1.0 - bright);
    color = min(color, bright) + (1.0 - bright) * (1.0 - exp(-rest));
    return pow(saturate(color), 1.0 / 2.2);
}

float4 Shade(Shading surface, float3 position)
{
    surface.Roughness = clamp(surface.Roughness, 0.08, 1.0);
    float3 view = normalize(CameraPosition - position);
    float nv = saturate(dot(surface.Normal, view));
    float3 reflectance = lerp(0.04 * saturate(surface.Specular), surface.Albedo, surface.Metalness);
    float shadow = ReadShadow(position, surface.Surface);
    // Where the key light does not get, a part of the room is usually hidden too.
    float occlusion = surface.Occlusion * lerp(0.78, 1.0, shadow);

    float3 color = surface.Albedo * (1.0 - surface.Metalness) * ReadRoom(surface.Normal) * 0.5 * occlusion;
    color += ReflectRoom(reflectance, surface.Roughness, nv) * ReadReflection(reflect(-view, surface.Normal), surface.Roughness)
             * occlusion;
    surface.Albedo *= lerp(1.0, surface.Occlusion, 0.6);
    color += AddLight(surface, view, KeyLight, float3(1.0, 0.97, 0.93) * 1.05, reflectance, shadow);
    color += AddLight(surface, view, FillLight, float3(0.85, 0.92, 1.0) * 0.3, reflectance, 1.0);
    // A faint light from behind and above keeps dark clothes apart from the background.
    float rim = pow(1.0 - nv, 4.0) * saturate(dot(surface.Normal, Up) * 0.5 + 0.5);
    color += (surface.Albedo + 0.06) * rim * 0.35 * occlusion;
    // Fabric glows at its edges, in the color of the light and partly in its own.
    float edge = saturate(surface.Sheen.x) * pow(1.0 - nv, clamp(surface.Sheen.z, 0.5, 20.0));
    float brightest = max(max(surface.Albedo.r, max(surface.Albedo.g, surface.Albedo.b)), 0.01);
    color += edge * lerp(1.0, surface.Albedo / brightest, saturate(surface.Sheen.y)) * ReadRoom(surface.Normal) * occlusion;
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
    return float4(0.0, 0.0, 0.0, ReadFloorShadow(input.Offset));
}

float4 SolidMain(PixelInput input, bool isFront : SV_IsFrontFace) : SV_Target
{
    Shading surface = ReadMaterial(input, isFront);
    clip(surface.Opacity - SolidOpacity);
    return float4(Shade(surface, input.WorldPosition).rgb, 1.0);
}

float4 TransparentMain(PixelInput input, bool isFront : SV_IsFrontFace) : SV_Target
{
    Shading surface = ReadMaterial(input, isFront);
    // The solid pass has already drawn the rest.
    clip(SolidOpacity - surface.Opacity - 0.0001);
    clip(surface.Opacity - 0.01);
    return Shade(surface, input.WorldPosition);
}
