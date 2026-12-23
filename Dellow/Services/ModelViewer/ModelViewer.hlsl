// Draws one mesh of the 3D viewer. This is a simple stand-in for the shaders of the game, not a copy of them.

cbuffer View : register(b0)
{
    row_major float4x4 ViewProjection;
    float3 CameraPosition;
    float Brightness;
    // Directions to the lights. They move with the camera, so that what is in view is never dark.
    float3 KeyLight;
    float Unused0;
    float3 FillLight;
    float Unused1;
    float3 Up;
    float Unused2;
};

struct ColorRow
{
    float3 Diffuse;
    float Roughness;
    float3 Specular;
    float Metalness;
    float3 Emissive;
    float Unused;
};

#define SURFACE_SKIN 1
#define SURFACE_FACE 2
#define SURFACE_FUR 3
#define SURFACE_HAIR 4
#define SURFACE_FACE_HAIR 5
#define SURFACE_EYE 6
#define SURFACE_TATTOO 7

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
    ColorRow Rows[32];
};

Texture2D NormalMap : register(t0);
Texture2D IndexMap : register(t1);
Texture2D MaskMap : register(t2);
Texture2D DiffuseMap : register(t3);
Texture2D SpecularMap : register(t4);
Texture2D FacePaintMap : register(t5);
Texture2D LegacyTattooMap : register(t6);
SamplerState WrapSampler : register(s0);

struct VertexInput
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float LeftEye : TEXCOORD2;
};

struct PixelInput
{
    float4 Position : SV_Position;
    float3 WorldPosition : TEXCOORD3;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float LeftEye : TEXCOORD2;
};

PixelInput VertexMain(VertexInput input)
{
    PixelInput output;
    output.Position = mul(float4(input.Position, 1.0), ViewProjection);
    output.WorldPosition = input.Position;
    output.Normal = input.Normal;
    output.Uv = input.Uv;
    output.SecondUv = input.SecondUv;
    output.LeftEye = input.LeftEye;
    return output;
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

// Works out the directions of the texture from how it lies on the screen, since tangents in mods are not reliable.
float3 ApplyNormalMap(float3 normal, float3 position, float2 uv, float2 map)
{
    float3 dx = ddx(position);
    float3 dy = ddy(position);
    float2 uvDx = ddx(uv);
    float2 uvDy = ddy(uv);
    float3 crossY = cross(dy, normal);
    float3 crossX = cross(normal, dx);
    float3 tangent = crossY * uvDx.x + crossX * uvDy.x;
    float3 bitangent = crossY * uvDx.y + crossX * uvDy.y;
    float scale = max(dot(tangent, tangent), dot(bitangent, bitangent));
    if (scale <= 0.0)
        return normal;

    // The vertical axis of textures points down, but the green channel points up.
    float inverse = rsqrt(scale) * sign(dot(cross(dx, dy), normal));
    float2 slope = map * 2.0 - 1.0;
    float depth = sqrt(saturate(1.0 - dot(slope, slope)));
    return normalize(tangent * (slope.x * inverse) - bitangent * (slope.y * inverse) + normal * max(depth, 0.05));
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
    float3 mapped = ApplyNormalMap(normal, input.WorldPosition, input.Uv, normalMap.rg);
    if (Has(HAS_NORMAL))
        normal = mapped;
    result.Normal = isFront ? normal : -normal;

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
        }

        if (Surface == SURFACE_FUR && Has(HAS_NORMAL))
        {
            // The skin color wins where both are set.
            float3 fur = lerp(HairColor, HighlightsColor, Has(HAS_MASK) ? mask.a : 0.0);
            result.Albedo = lerp(result.Albedo, plain * fur, normalMap.a * (1.0 - normalMap.b));
        }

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
        }

        return result;
    }

    if (Surface == SURFACE_EYE)
    {
        float3 color = input.LeftEye > 0.5 ? LeftEyeColor : RightEyeColor;
        result.Albedo = (Has(HAS_DIFFUSE) ? diffuseColor : 0.8) * lerp(1.0, color, Has(HAS_MASK) ? mask.b : 0.0);
        result.Roughness = 0.12;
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
        if (Has(HAS_DIFFUSE))
            result.Albedo *= diffuseColor;
    }
    else if (Has(HAS_DIFFUSE))
    {
        result.Albedo = diffuseColor;
    }

    if (Has(HAS_NORMAL))
        result.Opacity = normalMap.b;
    if (Has(HAS_SPECULAR))
        result.Specular *= specular.rgb * specular.rgb;
    if (Has(HAS_MASK))
    {
        result.Specular *= mask.r;
        result.Albedo *= mask.b;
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

// Strands shine in a band across them instead of in a spot. The direction of the strands is not known, but most of them
// hang down.
float3 AddStrandLight(Shading surface, float3 middle)
{
    float3 down = float3(0.0, -1.0, 0.15);
    float3 strand = normalize(down - surface.Normal * dot(down, surface.Normal) + 0.0001);
    float along = dot(strand, middle);
    float across = sqrt(saturate(1.0 - along * along));
    float narrow = pow(across, lerp(120.0, 20.0, surface.Roughness));
    float wide = pow(across, 12.0);
    float strength = surface.Specular.r * (1.0 - 0.6 * surface.Roughness);
    return strength * (narrow * 0.3 * (0.25 + surface.Albedo) + wide * 0.35 * surface.Albedo);
}

float3 AddLight(Shading surface, float3 view, float3 light, float3 color, float3 reflectance)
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
    float3 shine = fresnel * min(distribution * visibility, 16.0) * nl;
    if (IsSkin())
    {
        // Light goes a little way through skin, red the most. That makes the edges of shadows soft and warm.
        float around = saturate((dot(surface.Normal, light) + 0.35) / 1.35);
        return color * (matte * lerp(nl, around, float3(0.75, 0.35, 0.25)) + shine);
    }

    if (IsHair())
        shine = AddStrandLight(surface, middle) * nl;
    return color * (matte * nl + shine);
}

// The room around the model: bright above, darker below.
float3 ReadRoom(float3 direction)
{
    return lerp(float3(0.22, 0.21, 0.20), float3(0.75, 0.78, 0.84), saturate(dot(direction, Up) * 0.5 + 0.5));
}

float4 Shade(Shading surface, float3 position)
{
    surface.Roughness = clamp(surface.Roughness, 0.08, 1.0);
    float3 view = normalize(CameraPosition - position);
    float3 reflectance = lerp(0.04 * saturate(surface.Specular), surface.Albedo, surface.Metalness);

    float3 color = surface.Albedo * (1.0 - surface.Metalness) * ReadRoom(surface.Normal) * 0.55;
    color += reflectance * ReadRoom(reflect(-view, surface.Normal)) * (1.0 - 0.5 * surface.Roughness);
    color += AddLight(surface, view, KeyLight, float3(1.0, 0.97, 0.93) * 0.95, reflectance);
    color += AddLight(surface, view, FillLight, float3(0.85, 0.92, 1.0) * 0.3, reflectance);
    color = color * Brightness + surface.Emissive;
    // Very bright colors move toward white slowly instead of all ending up the same.
    const float bright = 0.6;
    float3 rest = max(color - bright, 0.0) / (1.0 - bright);
    color = min(color, bright) + (1.0 - bright) * (1.0 - exp(-rest));
    return float4(pow(saturate(color), 1.0 / 2.2), surface.Opacity);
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
