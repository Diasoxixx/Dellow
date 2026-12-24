// Turns the light that the 3D viewer collected into a picture. This is added to the end of ModelViewer.hlsl and
// Scenery.hlsl. Every pass covers the whole target with ScreenVertexMain.

cbuffer PostView : register(b4)
{
    // The size of what is written to, and of one pixel of what is read, as a part of it.
    float2 PostSize;
    float2 PostTexel;
    // From the middle of the picture to its right and top edge, one meter in front of the camera.
    float2 PostEdge;
    // The depth buffer has this divided by the distance.
    float PostNear;
    // How many pixels of the scene are in one of the picture, to one side.
    float PostScale;
    float2 PostTileStart;
    float2 PostUnused;
    // The directions of the camera.
    float4 PostRight;
    float4 PostUp;
    float4 PostBackward;
};

// Different for every pass.
cbuffer PostSettings : register(b5)
{
    float4 PostValues[4];
};

// The scene so far. Linear light with the opacity multiplied into it, or colors of the screen after ToneMapMain.
Texture2D PostColor : register(t16);
// In meters, straight away from the camera. PostFar where nothing is.
Texture2D<float> PostDepth : register(t17);
// How much ambient occlusion shows, how much it glows, and the direction of the surface.
Texture2D PostDetails : register(t18);
Texture2D PostFirst : register(t19);
Texture2D PostSecond : register(t20);
Texture2DMS<float4> PostCanvas : register(t16);
Texture2DMS<float> PostCanvasDepth : register(t17);
Texture2DMS<float4> PostCanvasDetails : register(t18);

static const float PostFar = 10000.0;

struct ResolvedScene
{
    float4 Color : SV_Target0;
    float Depth : SV_Target1;
    float4 Details : SV_Target2;
};

// Joins the samples of each pixel. Very bright ones count less, since edges next to them would be jagged otherwise.
ResolvedScene ResolveMain(ScreenInput input)
{
    int2 pixel = int2(input.Position.xy - PostTileStart);
    ResolvedScene output;
    output.Color = 0.0;
    output.Details = float4(1.0, 0.0, 0.0, 0.0);
    float total = 0.0;
    float nearest = 0.0;
    float2 effects = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        float4 color = PostCanvas.Load(pixel, i);
        float weight = 1.0 / (1.0 + max(color.r, max(color.g, color.b)));
        output.Color += float4(color.rgb * weight, 0.0);
        output.Color.a += color.a / 4.0;
        total += weight;
        float4 details = PostCanvasDetails.Load(pixel, i);
        effects += details.rg / 4.0;
        float depth = PostCanvasDepth.Load(pixel, i);
        if (depth > nearest)
        {
            nearest = depth;
            output.Details = details;
        }
    }

    output.Color.rgb /= total;
    output.Details.rg = effects;
    output.Depth = nearest > 0.0 ? min(PostNear / nearest, PostFar) : PostFar;
    return output;
}

// From the camera: to the right, up, and toward it.
float3 ReadViewPosition(int2 pixel)
{
    pixel = clamp(pixel, 0, int2(PostSize) - 1);
    float distance = PostDepth.Load(int3(pixel, 0));
    float2 screen = (float2(pixel) + 0.5) * PostTexel * float2(2.0, -2.0) + float2(-1.0, 1.0);
    return float3(screen * PostEdge, -1.0) * distance;
}

float3 ReadViewNormal(int2 pixel, float3 position)
{
    float2 packed = PostDetails.Load(int3(pixel, 0)).ba;
    if (any(packed > 0.0))
    {
        float3 normal = UnpackDirection(packed);
        return float3(dot(normal, PostRight.xyz), dot(normal, PostUp.xyz), dot(normal, PostBackward.xyz));
    }

    // Places do not write their directions. The closer neighbor is on the same surface.
    float3 right = ReadViewPosition(pixel + int2(1, 0)) - position;
    float3 left = position - ReadViewPosition(pixel - int2(1, 0));
    float3 below = ReadViewPosition(pixel + int2(0, 1)) - position;
    float3 above = position - ReadViewPosition(pixel - int2(0, 1));
    float3 dx = abs(right.z) < abs(left.z) ? right : left;
    float3 dy = abs(below.z) < abs(above.z) ? below : above;
    float3 result = cross(dy, dx);
    return result * rsqrt(max(dot(result, result), 1e-20));
}

// How much of the surroundings is covered by what is within the reach, after "Scalable Ambient Obscurance" by McGuire,
// Mara and Luebke.
float ReadCover(int2 pixel, float3 position, float3 normal, float reach, float turn)
{
    const int count = 10;
    float pixels = min(reach / (-position.z * PostEdge.y) * PostSize.y * 0.5, PostSize.y * 0.12);
    // Too small to see.
    if (pixels < 1.5)
        return 0.0;

    // Less is known about the surface when it is seen from the side.
    float margin = 0.0015 - position.z * 0.0006;
    float cover = 0.0;
    [loop]
    for (int i = 0; i < count; ++i)
    {
        float angle = i * 2.39996 + turn;
        float2 offset = float2(cos(angle), sin(angle)) * (pixels * sqrt((i + 0.5) / count));
        int2 place = clamp(pixel + int2(round(offset)), 0, int2(PostSize) - 1);
        float3 between = ReadViewPosition(place) - position;
        float squared = dot(between, between);
        float near = max(reach * reach - squared, 0.0);
        cover += near * near * near * max(dot(between, normal) - margin, 0.0) / (squared + 0.0001);
    }

    return cover * 5.0 / (pow(reach, 6.0) * count) * reach;
}

float4 OcclusionMain(ScreenInput input) : SV_Target
{
    int2 pixel = int2(input.Position.xy);
    float3 position = ReadViewPosition(pixel);
    if (-position.z > 60.0 || PostDetails.Load(int3(pixel, 0)).r <= 0.0)
        return 1.0;

    float3 normal = ReadViewNormal(pixel, position);
    float turn = ReadNoise(input.Position.xy) * 6.28319;
    // Folds and seams, and then the space between an arm and the body.
    float cover = ReadCover(pixel, position, normal, 0.05, turn) * PostValues[0].x
                  + ReadCover(pixel, position, normal, 0.22, turn + 1.7) * PostValues[0].y;
    return 1.0 / (1.0 + cover);
}

// Smooths the noise, but not over the edges of things.
float4 SmoothOcclusionMain(ScreenInput input) : SV_Target
{
    int2 pixel = int2(input.Position.xy);
    int2 direction = int2(PostValues[0].xy);
    float middle = PostDepth.Load(int3(pixel, 0));
    float total = 0.0;
    float result = 0.0;
    [unroll]
    for (int i = -4; i <= 4; ++i)
    {
        int2 place = clamp(pixel + direction * i, 0, int2(PostSize) - 1);
        float distance = abs(PostDepth.Load(int3(place, 0)) - middle);
        float weight = exp(-i * i / 10.0) * saturate(1.0 - distance / (0.012 + middle * 0.002));
        result += PostFirst.Load(int3(place, 0)).r * weight;
        total += weight;
    }

    return result / max(total, 0.0001);
}

// Only what glows by itself, in a small picture.
float4 GlowMain(ScreenInput input) : SV_Target
{
    int2 start = int2(input.Position.xy) * 4;
    int2 last = int2(1.0 / PostTexel + 0.5) - 1;
    float3 result = 0.0;
    [unroll]
    for (int i = 0; i < 16; ++i)
    {
        int3 place = int3(min(start + int2(i % 4, i / 4), last), 0);
        float3 color = PostColor.Load(place).rgb * PostDetails.Load(place).g;
        // A single bright pixel would flicker.
        result += color / (1.0 + 0.25 * max(color.r, max(color.g, color.b)));
    }

    return float4(result / 16.0, 1.0);
}

float4 ShrinkMain(ScreenInput input) : SV_Target
{
    float3 result = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
        result += PostFirst.SampleLevel(PictureSampler, input.Uv + (float2(i % 2, i / 2) * 2.0 - 1.0) * PostTexel, 0).rgb;
    return float4(result / 4.0, 1.0);
}

float4 SpreadMain(ScreenInput input) : SV_Target
{
    float2 step = PostValues[0].xy;
    float3 result = 0.0;
    float total = 0.0;
    [unroll]
    for (int i = -7; i <= 7; ++i)
    {
        float weight = exp(-i * i / 18.0);
        result += PostFirst.SampleLevel(PictureSampler, input.Uv + step * i, 0).rgb * weight;
        total += weight;
    }

    return float4(result / total, 1.0);
}

// Puts the ambient occlusion and the glow into the scene.
float4 CombineMain(ScreenInput input) : SV_Target
{
    int3 pixel = int3(input.Position.xy, 0);
    float4 color = PostColor.Load(pixel);
    float light = lerp(1.0, PostFirst.Load(pixel).r, saturate(PostDetails.Load(pixel).r * PostValues[0].x));
    // Bright colors give light to each other in folds, so they are not covered as much.
    float3 albedo = saturate(color.rgb);
    color.rgb *= lerp(light, saturate(light * (1.0 + 0.6 * albedo * (1.0 - light))), PostValues[0].x);
    if (PostValues[0].y > 0.0)
    {
        float3 glow = PostSecond.SampleLevel(PictureSampler, input.Uv, 0).rgb * PostValues[0].y;
        color.rgb += glow;
        color.a = max(color.a, saturate(max(glow.r, max(glow.g, glow.b))));
    }

    return color;
}

// Adds the wide glow to the narrow one.
float4 JoinGlowMain(ScreenInput input) : SV_Target
{
    return float4(PostFirst.SampleLevel(PictureSampler, input.Uv, 0).rgb * 0.6
                  + PostSecond.SampleLevel(PictureSampler, input.Uv, 0).rgb * 0.4, 1.0);
}

// From light to the colors of the screen. The opacity is still multiplied into them.
float4 ToneMapMain(ScreenInput input) : SV_Target
{
    float4 color = PostColor.Load(int3(input.Position.xy, 0));
    float opacity = saturate(color.a);
    return float4(ToneMap(color.rgb / max(opacity, 0.001)) * opacity, opacity);
}

float4 PictureOutMain(ScreenInput input) : SV_Target
{
    // The scene has at most two pixels for each one here, to each side.
    float2 offset = PostScale > 1.0 ? 0.25 / PostSize : 0.0;
    float4 color = 0.0;
    [unroll]
    for (int i = 0; i < 4; ++i)
        color += PostColor.SampleLevel(PictureSampler, input.Uv + (float2(i % 2, i / 2) * 2.0 - 1.0) * offset, 0) / 4.0;
    color.rgb /= max(color.a, 0.001);
    // Hides the steps between colors.
    return float4(color.rgb + (ReadNoise(input.Position.xy) - 0.5) / 255.0, color.a);
}
