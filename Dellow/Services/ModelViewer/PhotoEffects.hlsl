// Finishes a photo: blur around the focus, glow, light, colors and dark corners.

cbuffer PhotoNumbers : register(b0)
{
    // The part of the input that is used, in pixels. The output has the same size.
    float2 Size;
    float2 Offset;
    // From a pixel of the input to a pixel of the depth.
    float2 DepthScale;
    float2 DepthSize;
    float DepthNear;
    float DepthFar;
    // 0 is near = 1 and never ends, 1 is near = 1 and far = 0, 2 is near = 0 and far = 1, 3 is the distance itself.
    uint DepthKind;
    uint DepthSamples;
    // The largest one, in pixels of the output.
    float BlurRadius;
    float SharpArea;
    float FocusDistance;
    uint HasFocusPoint;
    float2 FocusPoint;
    uint Flags;
    float Exposure;
    float3 WhiteBalance;
    float Contrast;
    float3 FilterShadows;
    float Saturation;
    float3 FilterLights;
    float FilterStrength;
    float FilterSaturation;
    float FilterContrast;
    float FilterFade;
    float Vignette;
    float GlowStrength;
    float3 Unused;
};

// The size of what a pass reads from and writes to.
cbuffer PassSizes : register(b1)
{
    float2 TargetSize;
    float2 SourceSize;
};

#define FLAG_LINEAR_INPUT 1
#define FLAG_BLUR 2
#define FLAG_GLOW 4
#define FLAG_LIGHT 8
#define FLAG_COLORS 16
#define FLAG_VIGNETTE 32
#define FLAG_FILTER 64

Texture2D Input : register(t0);
Texture2D Depth : register(t1);
Texture2DMS<float4> DepthMany : register(t2);
Texture2D<float> Focus : register(t3);
Texture2D<float> Circles : register(t4);
Texture2D FarColor : register(t5);
Texture2D NearColor : register(t6);
Texture2D<float2> HalfCircles : register(t7);
Texture2D<float> Tiles : register(t8);
Texture2D Source : register(t9);
Texture2D Wider : register(t10);
SamplerState Smooth : register(s0);

static const float Pi = 3.14159265f;
static const int BlurSamples = 72;
static const float Endless = 1e6f;
// Bright spots count more in the blur, like in a camera. Even areas stay as they are.
static const float SpotLimit = 1.15f;

float4 FullMain(uint id : SV_VertexID) : SV_Position
{
    return float4(id == 1 ? 3.0f : -1.0f, id == 2 ? -3.0f : 1.0f, 0.0f, 1.0f);
}

float3 ToLinear(float3 color)
{
    return lerp(color / 12.92f, pow((max(color, 0.04045f) + 0.055f) / 1.055f, 2.4f), step(0.04045f, color));
}

float3 ToScreen(float3 color)
{
    return lerp(color * 12.92f, 1.055f * pow(max(color, 0.0031308f), 1.0f / 2.4f) - 0.055f, step(0.0031308f, color));
}

float GetLargest(float3 color)
{
    return max(color.r, max(color.g, color.b));
}

float GetGray(float3 color)
{
    return dot(color, float3(0.2126f, 0.7152f, 0.0722f));
}

// The input as it looks on the screen. saturate also turns numbers that are none into zero.
float4 ReadInput(int2 pixel)
{
    float4 color = saturate(Input.Load(int3(clamp(pixel, 0, int2(Size) - 1) + int2(Offset), 0)));
    if (Flags & FLAG_LINEAR_INPUT)
        color.rgb = ToScreen(color.rgb);
    return color;
}

// How far away the pixel is, in meters.
float ReadDistance(int2 pixel)
{
    pixel = clamp(pixel, 0, int2(Size) - 1) + int2(Offset);
    int2 place = clamp(int2((float2(pixel) + 0.5f) * DepthScale), 0, int2(DepthSize) - 1);
    float depth;
    if (DepthSamples > 1)
    {
        // The edge of what is in front belongs to it.
        depth = DepthMany.Load(place, 0).r;
        for (uint i = 1; i < DepthSamples; ++i)
        {
            float other = DepthMany.Load(place, i).r;
            depth = DepthKind >= 2 ? min(depth, other) : max(depth, other);
        }
    }
    else
    {
        depth = Depth.Load(int3(place, 0)).r;
    }

    if (DepthKind == 3)
        return clamp(depth, 1e-4f, Endless);

    depth = saturate(depth);
    float result;
    if (DepthKind == 0)
        result = DepthNear / max(depth, 1e-9f);
    else if (DepthKind == 1)
        result = DepthNear * DepthFar / max(depth * (DepthFar - DepthNear) + DepthNear, 1e-9f);
    else
        result = DepthNear * DepthFar / max(DepthFar - depth * (DepthFar - DepthNear), 1e-9f);
    return clamp(result, 1e-4f, Endless);
}

// Finds the distance at the focus point. Thin things there are enough, since the closest one counts.
float FocusMain(float4 position : SV_Position) : SV_Target
{
    if (HasFocusPoint == 0)
        return clamp(FocusDistance, 1e-4f, Endless);

    int2 center = int2(FocusPoint * Size);
    float space = max(1.0f, Size.y * 0.003f);
    float closest = Endless;
    int x, y;
    [loop] for (y = -2; y <= 2; ++y)
        [loop] for (x = -2; x <= 2; ++x)
            closest = min(closest, ReadDistance(center + int2(float2(x, y) * space)));
    float2 sum = 0.0f;
    [loop] for (y = -2; y <= 2; ++y)
        [loop] for (x = -2; x <= 2; ++x)
        {
            float distance = ReadDistance(center + int2(float2(x, y) * space));
            if (distance <= closest * 1.05f)
                sum += float2(distance, 1.0f);
        }

    return sum.y > 0.0f ? sum.x / sum.y : closest;
}

// The radius of the blur of each pixel. Negative in front of the focus.
float CircleMain(float4 position : SV_Position) : SV_Target
{
    float amount = 1.0f - Focus.Load(int3(0, 0, 0)) / ReadDistance(int2(position.xy));
    amount = sign(amount) * max(abs(amount) - SharpArea, 0.0f) / (1.0f - SharpArea);
    return clamp(amount, -1.0f, 1.0f) * BlurRadius;
}

float3 Expand(float3 color)
{
    return color / (SpotLimit - GetLargest(color));
}

float3 Compress(float3 color)
{
    return color * SpotLimit / (1.0f + GetLargest(color));
}

struct Layers
{
    float4 Far : SV_Target0;
    float4 Near : SV_Target1;
    // How far each of them spreads, in pixels of this half as large picture.
    float2 Circles : SV_Target2;
};

// Splits the picture into what is behind and in front of the focus. What is sharp is in none of them, so it does not smear.
Layers SplitMain(float4 position : SV_Position)
{
    Layers result = (Layers)0;
    int2 first = int2(position.xy) * 2;
    for (int i = 0; i < 4; ++i)
    {
        int2 pixel = min(first + int2(i & 1, i >> 1), int2(Size) - 1);
        float4 color = ReadInput(pixel);
        float circle = Circles.Load(int3(pixel, 0));
        float3 light = Expand(ToLinear(color.rgb));
        float behind = saturate(circle - 0.5f) * color.a;
        float before = saturate(-circle - 0.5f) * color.a;
        result.Far += float4(light, 1.0f) * behind / 4.0f;
        result.Near += float4(light, 1.0f) * before / 4.0f;
        result.Circles = max(result.Circles, float2(circle, -circle) / 2.0f);
    }

    return result;
}

// The largest blur in front of the focus that can reach each tile.
float TileMain(float4 position : SV_Position) : SV_Target
{
    float2 tile = SourceSize / TargetSize;
    int2 first = int2((floor(position.xy) - 1.0f) * tile);
    int2 last = int2(ceil((floor(position.xy) + 2.0f) * tile));
    float result = 0.0f;
    [loop] for (int y = first.y; y < last.y; y += 2)
        [loop] for (int x = first.x; x < last.x; x += 2)
            result = max(result, HalfCircles.Load(int3(clamp(int2(x, y), 0, int2(SourceSize) - 1), 0)).y);
    return result;
}

float2 GetBlurPlace(int index)
{
    float angle = index * 2.39996323f;
    return float2(cos(angle), sin(angle)) * sqrt((index + 0.5f) / BlurSamples);
}

// Smaller versions of the picture fill the gaps between the samples.
float GetBlurLevel(float radius)
{
    return max(0.0f, log2(max(radius, 1.0f) * sqrt(Pi / BlurSamples)));
}

float4 FarMain(float4 position : SV_Position) : SV_Target
{
    float radius = HalfCircles.Load(int3(position.xy, 0)).x;
    if (radius <= 0.0f)
        return 0.0f;

    float level = GetBlurLevel(radius);
    float4 sum = 0.0f;
    [loop] for (int i = 0; i < BlurSamples; ++i)
    {
        float2 move = GetBlurPlace(i) * radius;
        float2 uv = (position.xy + move) / TargetSize;
        // Something closer only spreads as far as its own blur.
        float reach = saturate(HalfCircles.SampleLevel(Smooth, uv, 0).x - length(move) + 1.5f);
        sum += FarColor.SampleLevel(Smooth, uv, level) * reach;
    }

    return sum.a > 1e-4f ? float4(sum.rgb / sum.a, 1.0f) : 0.0f;
}

float4 NearMain(float4 position : SV_Position) : SV_Target
{
    float radius = Tiles.SampleLevel(Smooth, position.xy / TargetSize, 0);
    if (radius <= 0.25f)
        return 0.0f;

    float level = GetBlurLevel(radius);
    float4 sum = 0.0f;
    float cover = 0.0f;
    [loop] for (int i = 0; i < BlurSamples; ++i)
    {
        float2 move = GetBlurPlace(i) * radius;
        float2 uv = (position.xy + move) / TargetSize;
        float circle = HalfCircles.SampleLevel(Smooth, uv, 0).y;
        float4 color = NearColor.SampleLevel(Smooth, uv, level) * saturate(circle - length(move) + 1.0f);
        sum += color;
        // Small circles are as bright as large ones, but fewer samples find them.
        float share = radius / clamp(circle, 0.5f, radius);
        cover += color.a * share * share;
    }

    if (sum.a <= 1e-4f)
        return 0.0f;

    float alpha = saturate(cover / BlurSamples * 1.5f);
    return float4(sum.rgb / sum.a * alpha, alpha);
}

float4 BrightMain(float4 position : SV_Position) : SV_Target
{
    int2 first = int2(position.xy) * 2;
    float3 sum = 0.0f;
    for (int i = 0; i < 4; ++i)
    {
        float4 color = ReadInput(min(first + int2(i & 1, i >> 1), int2(Size) - 1));
        color.rgb = ToLinear(color.rgb);
        sum += color.rgb * color.a * smoothstep(0.25f, 0.95f, GetLargest(color.rgb)) / 4.0f;
    }

    return float4(sum, 1.0f);
}

float4 SmallerMain(float4 position : SV_Position) : SV_Target
{
    float2 uv = position.xy / TargetSize;
    float2 texel = 1.0f / SourceSize;
    float4 sum = 0.0f;
    for (int i = 0; i < 4; ++i)
        sum += Source.SampleLevel(Smooth, uv + (float2(i & 1, i >> 1) * 2.0f - 1.0f) * texel, 0);
    return sum / 4.0f;
}

float4 LargerMain(float4 position : SV_Position) : SV_Target
{
    float2 uv = position.xy / TargetSize;
    float2 texel = 1.0f / SourceSize;
    float4 sum = 0.0f;
    for (int y = -1; y <= 1; ++y)
        for (int x = -1; x <= 1; ++x)
            sum += Wider.SampleLevel(Smooth, uv + float2(x, y) * texel, 0) * (2 - abs(x)) * (2 - abs(y));
    return lerp(Source.Load(int3(position.xy, 0)), sum / 16.0f, 0.68f);
}

float3 ChangeContrast(float3 color, float amount)
{
    return amount >= 0.0f
        ? lerp(color, color * color * (3.0f - 2.0f * color), amount)
        : lerp(color, 0.5f, -amount * 0.6f);
}

float3 ApplyFilter(float3 color)
{
    float3 result = max(lerp(GetGray(color).xxx, color, FilterSaturation), 0.0f);
    result = ChangeContrast(saturate(result), FilterContrast);
    float gray = GetGray(result);
    result += FilterShadows * (1.0f - gray) * (1.0f - gray) + FilterLights * gray;
    result = lerp(result, 0.35f, FilterFade * (1.0f - gray));
    return lerp(color, saturate(result), FilterStrength);
}

float GetNoise(float2 pixel)
{
    return frac(52.9829189f * frac(dot(pixel, float2(0.06711056f, 0.00583715f))));
}

float4 FinishMain(float4 position : SV_Position) : SV_Target
{
    int2 pixel = int2(position.xy);
    float2 uv = position.xy / Size;
    float4 input = ReadInput(pixel);
    if ((Flags & ~FLAG_LINEAR_INPUT) == 0)
        return input;

    float3 color = input.rgb;
    if (Flags & (FLAG_BLUR | FLAG_GLOW | FLAG_LIGHT | FLAG_VIGNETTE))
    {
        color = ToLinear(color);
        if (Flags & FLAG_BLUR)
        {
            float4 behind = FarColor.SampleLevel(Smooth, uv, 0);
            if (behind.a > 1e-3f)
                color = lerp(color, Compress(behind.rgb / behind.a), smoothstep(0.5f, 2.0f, Circles.Load(int3(pixel, 0))));
            float4 before = NearColor.SampleLevel(Smooth, uv, 0);
            if (before.a > 1e-3f)
                color = lerp(color, Compress(before.rgb / before.a), before.a);
        }

        if (Flags & FLAG_LIGHT)
        {
            color *= WhiteBalance;
            // More light does not burn out what is bright already.
            color = Exposure > 1.0f ? color * Exposure / (1.0f + color * (Exposure - 1.0f)) : color * Exposure;
        }

        if (Flags & FLAG_GLOW)
        {
            float3 glow = saturate(Wider.SampleLevel(Smooth, uv, 0).rgb * GlowStrength);
            color = 1.0f - (1.0f - saturate(color)) * (1.0f - glow);
        }

        if (Flags & FLAG_VIGNETTE)
        {
            // Reaches the same corners in every shape of picture.
            float distance = length(uv * 2.0f - 1.0f) / sqrt(2.0f);
            color *= 1.0f - Vignette * 0.85f * smoothstep(0.35f, 1.05f, distance);
        }

        color = ToScreen(saturate(color));
    }

    if (Flags & FLAG_COLORS)
    {
        color = ChangeContrast(color, Contrast);
        color = saturate(lerp(GetGray(color).xxx, color, Saturation));
    }

    if (Flags & FLAG_FILTER)
        color = ApplyFilter(color);

    // Smooth areas would otherwise show steps.
    color += (GetNoise(position.xy) - 0.5f) / 255.0f;
    return float4(saturate(color), input.a);
}
