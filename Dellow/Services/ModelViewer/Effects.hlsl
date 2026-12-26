// Draws the effects of animations. This comes after ModelViewer.hlsl, which has the view and what the shaders write.

#define LAYER_COUNT 4
#define MIX_MULTIPLY 0
#define MIX_ADD 1
#define MIX_SUBTRACT 2
#define MIX_MAXIMUM 3
#define MIX_MINIMUM 4

#define LAYER_OPACITY_FROM_COLOR 1u
#define LAYER_ONLY_OPACITY 2u
#define LAYER_ONE_CHANNEL 4u

#define BLEND_NORMAL 0
#define BLEND_MULTIPLY 1
#define BLEND_ADD 2
#define BLEND_SUBTRACT 3
#define BLEND_SCREEN 4

cbuffer Effect : register(b1)
{
    row_major float4x4 EffectWorld;
    float4 EffectColor;
    // Two rows for each of the four ways that pictures can move.
    float4 EffectUv[8];
    // Which way each picture moves, or less than zero without a picture. Then how its color and its opacity are used, and flags.
    int4 EffectLayers[LAYER_COUNT + 1];
    // The color of the middle and of the edges. The last number of the settings is how sharp the edge is, or zero without one.
    float4 EffectMiddle;
    float4 EffectEdge;
    float EffectLight;
    float EffectDistortion;
    int EffectBlend;
    float EffectEdgeStrength;
    // Which pictures move with the distortion.
    float4 EffectIsDistorted;
}

Texture2D EffectPictures[LAYER_COUNT + 1] : register(t0);
SamplerState EffectSamplers[LAYER_COUNT + 1] : register(s0);

struct EffectInput
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float4 Color : COLOR;
    float2 Uv0 : TEXCOORD0;
    float2 Uv1 : TEXCOORD1;
    float2 Uv2 : TEXCOORD2;
    float2 Uv3 : TEXCOORD3;
};

struct EffectPixel
{
    float4 Position : SV_Position;
    float3 WorldPosition : TEXCOORD0;
    float3 Normal : TEXCOORD1;
    float4 Color : COLOR;
    float4 Uv01 : TEXCOORD2;
    float4 Uv23 : TEXCOORD3;
};

float2 MoveUv(float2 uv, int set)
{
    float3 position = float3(uv, 1.0);
    return float2(dot(EffectUv[set * 2].xyz, position), dot(EffectUv[set * 2 + 1].xyz, position));
}

EffectPixel EffectVertexMain(EffectInput input)
{
    EffectPixel output;
    float4 position = mul(float4(input.Position, 1.0), EffectWorld);
    output.Position = mul(position, ViewProjection);
    output.WorldPosition = position.xyz;
    output.Normal = mul(input.Normal, (float3x3)EffectWorld);
    output.Color = input.Color;
    output.Uv01 = float4(MoveUv(input.Uv0, 0), MoveUv(input.Uv1, 1));
    output.Uv23 = float4(MoveUv(input.Uv2, 2), MoveUv(input.Uv3, 3));
    return output;
}

float2 GetUv(EffectPixel input, int set)
{
    return set == 0 ? input.Uv01.xy : set == 1 ? input.Uv01.zw : set == 2 ? input.Uv23.xy : input.Uv23.zw;
}

// How each kind of picture is read does not depend on the graphics card.
float4 ReadLayer(float4 color, uint flags)
{
    if ((flags & LAYER_ONLY_OPACITY) != 0)
        color = float4(1.0, 1.0, 1.0, color.a);
    if ((flags & LAYER_ONE_CHANNEL) != 0)
        color = color.rrrr;
    if ((flags & LAYER_OPACITY_FROM_COLOR) != 0)
        color.a = max(color.r, max(color.g, color.b));
    return color;
}

float3 Mix(float3 first, float3 second, int kind)
{
    if (kind == MIX_MULTIPLY)
        return first * second;
    if (kind == MIX_ADD)
        return first + second;
    if (kind == MIX_SUBTRACT)
        return max(first - second, 0.0);
    if (kind == MIX_MAXIMUM)
        return max(first, second);
    return kind == MIX_MINIMUM ? min(first, second) : first;
}

// Colors above one are brighter than the screen can be.
float3 ToLight(float3 color)
{
    float bright = max(1.0, max(color.r, max(color.g, color.b)));
    return FinishScreenColor(color / bright) * min(bright, 8.0);
}

ModelOutput EffectMain(EffectPixel input)
{
    float2 shift = 0.0;
    if (EffectLayers[LAYER_COUNT].x >= 0)
        shift = (EffectPictures[LAYER_COUNT].Sample(EffectSamplers[LAYER_COUNT], GetUv(input, EffectLayers[LAYER_COUNT].x)).rg * 2.0 - 1.0)
            * EffectDistortion;

    float4 color = 1.0;
    [unroll]
    for (int i = 0; i < LAYER_COUNT; ++i)
    {
        int4 layer = EffectLayers[i];
        float2 uv = GetUv(input, layer.x) + shift * EffectIsDistorted[i];
        float4 read = ReadLayer(EffectPictures[i].Sample(EffectSamplers[i], uv), (uint)layer.w);
        if (layer.x < 0)
            continue;

        color.rgb = Mix(color.rgb, read.rgb, layer.y);
        color.a = Mix(color.aaa, read.aaa, layer.z).r;
    }

    color *= input.Color * EffectColor;
    float3 view = normalize(CameraPosition - input.WorldPosition);
    // A direction of zero has no length to divide by.
    float3 normal = input.Normal / max(length(input.Normal), 0.0001);
    normal = dot(normal, view) < 0.0 ? -normal : normal;
    if (EffectEdgeStrength > 0.0)
        color *= lerp(EffectMiddle, EffectEdge, pow(max(1.0 - saturate(dot(normal, view)), 0.0001), EffectEdgeStrength));
    color.a = saturate(color.a);
    clip(color.a - 0.004);

    ModelOutput output;
    output.Details = float4(0.0, 0.0, 0.0, 0.0);
    if (EffectBlend == BLEND_MULTIPLY)
    {
        output.Color = float4(ToLight(lerp(1.0, color.rgb, color.a)) / ToLight(1.0), 0.0);
        return output;
    }

    if (EffectBlend != BLEND_NORMAL)
    {
        // Light that is added. The opacity is for pictures without a background.
        float3 light = ToLight(color.rgb * color.a);
        float bright = saturate(max(color.r, max(color.g, color.b)) * color.a);
        output.Color = float4(light, EffectBlend == BLEND_SUBTRACT ? 0.0 : bright);
        output.Details.g = EffectBlend == BLEND_SUBTRACT ? 0.0 : bright * 0.5;
        return output;
    }

    float3 light = ToLight(color.rgb);
    float shade = 0.45 + 0.4 * saturate(dot(normal, KeyLight)) + 0.25 * saturate(dot(normal, FillLight));
    light *= lerp(1.0, shade * Brightness, EffectLight);
    float opacity = color.a >= 0.999 ? 1.0 : FinishOpacity(light, color.a);
    output.Color = float4(light * opacity, opacity);
    output.Details.a = opacity;
    return output;
}

// For effects over a finished picture: puts that picture on the canvas.
float4 EffectCopyVertexMain(uint number : SV_VertexID) : SV_Position
{
    float2 corner = float2((number << 1) & 2, number & 2);
    return float4(corner * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float4 EffectCopyMain(float4 position : SV_Position) : SV_Target
{
    return EffectPictures[0].Load(int3(position.xy, 0));
}
