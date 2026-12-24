// Draws what is behind the model of the 3D viewer. This is added to the end of ModelViewer.hlsl.

cbuffer Behind : register(b2)
{
    // How the place is turned around the model.
    row_major float4x4 PlaceTurn;
    row_major float4x4 InverseViewProjection;
    // From the place to the map of what the sun reaches there.
    row_major float4x4 PlaceShadowProjection;
    // The colors of a place, or of the top and the bottom of the picture. As they look on the screen.
    float3 SkyColor;
    float FogDistance;
    float3 HorizonColor;
    // Not zero if the model stands on something.
    float HasFloor;
    // The point that the camera looks at, and how far around it nothing may be in the way.
    float3 Target;
    float TargetRadius;
    // The part of the picture that is in the window.
    float2 PictureScale;
    float PictureBlur;
    // The size of a pixel of the window, as a part of its height.
    float PixelSize;
};

cbuffer PlaceMaterial : register(b3)
{
    uint PlaceFlags;
    float3 Unused10;
};

#define PLACE_DIFFUSE 1
#define PLACE_SECOND_DIFFUSE 2
#define PLACE_NORMAL 4
#define PLACE_SECOND_NORMAL 8
#define PLACE_CUT_OUT 16
#define PLACE_TRANSPARENT 32

Texture2D PlaceDiffuse : register(t11);
Texture2D PlaceSecondDiffuse : register(t12);
Texture2D PlaceNormal : register(t13);
Texture2D PlaceSecondNormal : register(t14);
Texture2D<float> PlaceShadowMap : register(t15);
Texture2D BehindPicture : register(t11);
SamplerState PictureSampler : register(s3);

struct ScreenInput
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

// One triangle that covers the whole window.
ScreenInput ScreenVertexMain(uint number : SV_VertexID)
{
    ScreenInput output;
    output.Uv = float2(number == 1 ? 2.0 : 0.0, number == 2 ? 2.0 : 0.0);
    output.Position = float4(output.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return output;
}

// Evenly spread numbers from zero to one. They hide the steps between colors, and make edges fade.
float ReadNoise(float2 pixel)
{
    return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
}

float4 AddNoise(float3 color, float2 pixel)
{
#ifdef HDR
    // The finished picture gets it instead.
    return float4(FinishScreenColor(color), 1.0);
#else
    return float4(color + (ReadNoise(pixel) - 0.5) / 255.0, 1.0);
#endif
}

float4 ColorsMain(ScreenInput input) : SV_Target
{
    return AddNoise(lerp(SkyColor, HorizonColor, smoothstep(0.0, 1.0, input.Uv.y)), input.Position.xy);
}

float4 PictureMain(ScreenInput input) : SV_Target
{
    float2 uv = (input.Uv - 0.5) * PictureScale + 0.5;
    float3 color = 0.0;
    if (PictureBlur <= 0.0)
    {
        // Pictures mostly have no smaller versions, so a few points keep them calm when they are shrunk.
        float2 dx = ddx(uv) * 0.25;
        float2 dy = ddy(uv) * 0.25;
        color += BehindPicture.Sample(PictureSampler, uv + dx * 0.5 + dy * 1.5).rgb;
        color += BehindPicture.Sample(PictureSampler, uv - dx * 1.5 + dy * 0.5).rgb;
        color += BehindPicture.Sample(PictureSampler, uv + dx * 1.5 - dy * 0.5).rgb;
        color += BehindPicture.Sample(PictureSampler, uv - dx * 0.5 - dy * 1.5).rgb;
        return float4(FinishScreenColor(color / 4.0), 1.0);
    }

    float2 reach = ddx(uv).x / PixelSize * PictureBlur * 0.05 * float2(1.0, ddy(uv).y / max(ddx(uv).x, 0.000001));
    float turn = ReadNoise(input.Position.xy) * 6.28319;
    const int count = 24;
    [unroll]
    for (int i = 0; i < count; ++i)
    {
        float angle = i * 2.39996 + turn;
        float2 offset = float2(cos(angle), sin(angle)) * sqrt((i + 0.5) / count);
        color += BehindPicture.SampleLevel(PictureSampler, uv + offset * reach, PictureBlur * 3.5).rgb;
    }

    return AddNoise(color / count, input.Position.xy);
}

float4 CopyMain(ScreenInput input) : SV_Target
{
    return float4(BehindPicture.Sample(PictureSampler, input.Uv).rgb, 1.0);
}

float4 SkyMain(ScreenInput input) : SV_Target
{
    float4 place = mul(float4(input.Uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 1.0, 1.0), InverseViewProjection);
    float3 direction = normalize(place.xyz / place.w - CameraPosition);
    return AddNoise(lerp(HorizonColor, SkyColor, sqrt(saturate(direction.y))), input.Position.xy);
}

struct PlaceVertexInput
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float4 Color : COLOR;
    float4 Place0 : PLACE0;
    float4 Place1 : PLACE1;
    float4 Place2 : PLACE2;
    float4 Place3 : PLACE3;
};

struct PlaceInput
{
    float4 Position : SV_Position;
    float3 WorldPosition : TEXCOORD3;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float2 SecondUv : TEXCOORD1;
    float Blend : TEXCOORD2;
};

PlaceInput PlaceVertexMain(PlaceVertexInput input)
{
    PlaceInput output;
    float4x4 place = mul(float4x4(input.Place0, input.Place1, input.Place2, input.Place3), PlaceTurn);
    output.WorldPosition = mul(float4(input.Position, 1.0), place).xyz;
    // Mirrored places turn the sign around.
    float3x3 turn = float3x3(cross(place[1].xyz, place[2].xyz), cross(place[2].xyz, place[0].xyz),
        cross(place[0].xyz, place[1].xyz));
    output.Normal = mul(input.Normal, turn) * (dot(place[0].xyz, turn[0]) < 0.0 ? -1.0 : 1.0);
    output.Position = mul(float4(output.WorldPosition, 1.0), ViewProjection);
    output.Uv = input.Uv;
    output.SecondUv = input.SecondUv;
    output.Blend = input.Color.a;
    return output;
}

ShadowInput PlaceShadowVertexMain(PlaceVertexInput input)
{
    ShadowInput output;
    float4x4 place = mul(float4x4(input.Place0, input.Place1, input.Place2, input.Place3), PlaceTurn);
    output.Position = mul(mul(float4(input.Position, 1.0), place), PlaceShadowProjection);
    // What is above the map still keeps the light out.
    output.Position.z = max(output.Position.z, 0.0);
    output.Uv = input.Uv;
    return output;
}

void PlaceShadowMain(ShadowInput input)
{
    clip(PlaceDiffuse.Sample(WrapSampler, input.Uv).a - 0.5);
}

float ReadMap(Texture2D<float> map, float4 projected, float radius, float turn)
{
    float2 uv = projected.xy * float2(0.5, -0.5) + 0.5;
    // Points behind the reach of the map are still in the shadow of what is in it.
    float depth = min(projected.z, 0.9999);
    float light = 0.0;
    [unroll]
    for (int i = 0; i < 12; ++i)
    {
        float angle = i * 2.39996 + turn;
        light += map.SampleCmpLevelZero(ShadowSampler, uv + float2(cos(angle), sin(angle)) * sqrt((i + 0.5) / 12.0) * radius,
            depth);
    }

    return light / 12.0;
}

// The same shadow as on a floor without a place, but on whatever the ground looks like.
float ReadContact(float3 position, float3 normal)
{
    float2 offset = (position.xz - Floor.xz) / FloorRadius;
    float height = abs(position.y - Floor.y);
    if (HasFloor == 0.0 || dot(offset, offset) >= 1.0 || height > 0.3)
        return 0.0;

    return ReadFloorShadow(offset) * saturate(1.0 - height / 0.3) * saturate(normal.y * 2.0);
}

float4 ShadePlace(PlaceInput input, bool isFront)
{
    float4 first = PlaceDiffuse.Sample(WrapSampler, input.Uv);
    float4 second = PlaceSecondDiffuse.Sample(WrapSampler, input.SecondUv);
    float2 slope = PlaceNormal.Sample(WrapSampler, input.Uv).rg * 2.0 - 1.0;
    float2 secondSlope = PlaceSecondNormal.Sample(WrapSampler, input.SecondUv).rg * 2.0 - 1.0;
    float opacity = 1.0;
    if ((PlaceFlags & PLACE_CUT_OUT) != 0)
    {
        // As sharp as the pixels are, no matter how far away it is.
        opacity = saturate((first.a - 0.5) / max(fwidth(first.a), 0.001) + 0.5);
        clip(opacity - 0.05);
    }
    else if ((PlaceFlags & PLACE_TRANSPARENT) != 0)
    {
        opacity = first.a;
    }

    // Nothing may hide the model. The ground is not in the way.
    float3 toTarget = Target - CameraPosition;
    float reach = length(toTarget);
    float3 offset = input.WorldPosition - CameraPosition;
    float along = dot(offset, toTarget) / reach;
    float noise = ReadNoise(input.Position.xy);
    float away = length(offset - toTarget / reach * along) / max(TargetRadius * saturate(along / reach), 0.001);
    float isBetween = saturate((reach - TargetRadius * 0.35 - along) * 4.0) * saturate((input.WorldPosition.y - Floor.y - 0.15) * 8.0);
    clip(1.0 - isBetween * saturate((1.35 - away) * 4.0) - noise - 0.001 + (isBetween <= 0.0 ? 1.0 : 0.0));

    float blend = (PlaceFlags & PLACE_SECOND_DIFFUSE) != 0 ? saturate(input.Blend) : 0.0;
    float3 color = (PlaceFlags & PLACE_DIFFUSE) != 0 ? first.rgb : 0.6;
    color = lerp(color * color, second.rgb * second.rgb, blend);

    float3 normal = input.Normal;
    if (dot(normal, normal) < 0.000001)
        normal = cross(ddx(input.WorldPosition), ddy(input.WorldPosition)) * (isFront ? 1.0 : -1.0);
    normal = normalize(normal);
    float3 smooth = normal;
    if ((PlaceFlags & (PLACE_NORMAL | PLACE_SECOND_NORMAL)) != 0)
    {
        float3 mapped = ApplySlope(smooth, input.WorldPosition, ddx(input.Uv), ddy(input.Uv), slope);
        float3 secondMapped = ApplySlope(smooth, input.WorldPosition, ddx(input.SecondUv), ddy(input.SecondUv), secondSlope);
        normal = normalize(lerp((PlaceFlags & PLACE_NORMAL) != 0 ? mapped : smooth,
            (PlaceFlags & PLACE_SECOND_NORMAL) != 0 ? secondMapped : smooth, blend));
    }

    if (!isFront)
        normal = -normal;

    float turn = noise * 6.28319;
    float4 modelPlace = mul(float4(input.WorldPosition + normal * 0.01, 1.0), ShadowProjection);
    float4 sunPlace = mul(float4(input.WorldPosition + normal * 0.08, 1.0), PlaceShadowProjection);
    sunPlace.z -= 0.0004;
    float sun = ReadMap(ShadowMap, modelPlace, 0.012 / ShadowRadius, turn) * ReadMap(PlaceShadowMap, sunPlace, 0.0012, turn);
    float lit = saturate(dot(normal, KeyLight));
    // Light also goes through leaves.
    if ((PlaceFlags & PLACE_CUT_OUT) != 0)
        lit = lit * 0.6 + 0.3;

    float3 sky = SkyColor * SkyColor;
    float3 horizon = HorizonColor * HorizonColor;
    // At night, the place still has to be recognizable.
    float3 room = 0.12 + lerp(horizon * 0.45, lerp(horizon, sky, 0.5), normal.y * 0.5 + 0.5) * 0.85;
    color *= room + float3(1.0, 0.95, 0.86) * lit * sun * 1.15;
    color *= 1.0 - ReadContact(input.WorldPosition, smooth);
    color = ToneMap(color * Brightness);

    float distance = length(offset) / FogDistance;
    color = lerp(color, HorizonColor, 1.0 - exp(-distance * distance));
    return float4(FinishScreenColor(color), opacity);
}

float4 PlaceMain(PlaceInput input, bool isFront : SV_IsFrontFace) : SV_Target
{
    return ShadePlace(input, isFront);
}
