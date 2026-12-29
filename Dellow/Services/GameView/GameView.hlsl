// Puts the picture of the character that the game drew in front of the background of the 3D viewer. The character is cut out
// into a picture of its own first.

cbuffer Composition : register(b0)
{
    // Turn a point of the view into one of the picture of the game, which can show only a part of the view. Both go from
    // -1 to 1. The last row is what the others are divided by.
    float4 ToPictureX;
    float4 ToPictureY;
    float4 ToPictureW;
    // The part of the texture of the game that is used.
    float2 PictureEnd;
    float Brightness;
    // Where the character is: 0 everywhere, 1 by the opacity of the picture, 2 where the other pictures are not empty.
    float Cutout;
    // Where nothing is, all numbers of a picture are from the low to the high ones.
    float4 SolidLow;
    float4 SolidHigh;
    float4 SoftLow;
    float4 SoftHigh;
    // The same as the first three, for the part before the last change. The game needs a few frames to show another part.
    float4 LastToPictureX;
    float4 LastToPictureY;
    float4 LastToPictureW;
    // How wide and high these two parts are at a distance of one.
    float4 Slopes;
    // The used parts of these pictures. Zero for one that is not there.
    float2 SolidEnd;
    float2 SoftEnd;
    // Whether the picture can be one of the part before.
    float ChoosesPart;
    // Whether to keep what was cut out last if the picture shows neither of these parts, because another window drew it.
    float KeepsLast;
    float2 Unused;
};

Texture2D Background : register(t0);
Texture2D Character : register(t1);
Texture2D Solid : register(t2);
Texture2D Soft : register(t3);
// How wide and high the part is that was cut out.
Texture2D CutSlope : register(t4);
SamplerState Smooth : register(s0);

struct ScreenPoint
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

// One large triangle that covers the whole picture.
ScreenPoint ScreenMain(uint id : SV_VertexID)
{
    ScreenPoint result;
    result.Uv = float2((id << 1) & 2, id & 2);
    result.Position = float4(result.Uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return result;
}

// The first picture has the place of each point as seen by the camera, which tells how wide and high its view is.
float2 ReadSlope()
{
    uint width, height;
    Solid.GetDimensions(width, height);
    float2 used = float2(width, height) * SolidEnd;
    float3 place = Solid.Load(int3(0, 0, 0)).xyz;
    return abs(place.xy / place.z) / (1 - 1 / used);
}

float GetDifference(float2 slope, float2 known)
{
    float2 difference = abs(slope / known - 1);
    return max(difference.x, difference.y);
}

bool IsOfOtherWindow()
{
    // The same as in GameViewLensProbe.
    const float tolerance = 0.012;
    if (KeepsLast < 0.5)
        return false;
    float2 slope = ReadSlope();
    // Also if it is not a number at all.
    return !(GetDifference(slope, Slopes.xy) < tolerance) && !(GetDifference(slope, Slopes.zw) < tolerance);
}

float2 ToPicture(float2 uv)
{
    float3 position = float3(uv.x * 2 - 1, 1 - uv.y * 2, 1);
    float2 slope = CutSlope.Load(int3(0, 0, 0)).xy;
    bool isLast = ChoosesPart > 0.5 && GetDifference(slope, Slopes.zw) < GetDifference(slope, Slopes.xy);
    float3 x = isLast ? LastToPictureX.xyz : ToPictureX.xyz;
    float3 y = isLast ? LastToPictureY.xyz : ToPictureY.xyz;
    float3 w = isLast ? LastToPictureW.xyz : ToPictureW.xyz;
    float2 result = float2(dot(x, position), dot(y, position)) / dot(w, position);
    return float2(result.x * 0.5 + 0.5, 0.5 - result.y * 0.5);
}

bool IsFilled(float4 value, float4 low, float4 high)
{
    // The same as in GameViewCutout.
    return any(value < low) || any(value > high);
}

bool ReadFilled(Texture2D buffer, float2 end, float4 low, float4 high, float2 uv)
{
    uint width, height;
    buffer.GetDimensions(width, height);
    return IsFilled(buffer.Load(int3((int2)(uv * float2(width, height) * end), 0)), low, high);
}

bool IsCharacter(int2 texel, float2 used)
{
    if (any(texel < 0) || any(texel >= (int2)used))
        return false;
    float2 uv = (texel + 0.5) / used;
    if (SolidEnd.x > 0 && ReadFilled(Solid, SolidEnd, SolidLow, SolidHigh, uv))
        return true;
    return SoftEnd.x > 0 && ReadFilled(Soft, SoftEnd, SoftLow, SoftHigh, uv);
}

float GetLight(float3 color)
{
    return dot(color, float3(0.3, 0.59, 0.11));
}

// The game has already mixed the edges of the character with the black wall. This finds out how much of such a point is the
// character, from the colors a bit further inside.
float4 CutEdge(int2 texel, float2 used, float3 color)
{
    const int width = 5;
    bool isFilled[25];
    int near = 0;
    int i;
    [unroll]
    for (i = 0; i < width * width; ++i)
        isFilled[i] = false;
    [unroll]
    for (i = 0; i < 9; ++i)
    {
        int2 offset = int2(i % 3, i / 3) - 1;
        bool isNear = IsCharacter(texel + offset, used);
        isFilled[12 + offset.x + offset.y * width] = isNear;
        near += isNear ? 1 : 0;
    }

    // Most of the picture.
    if (near == 9)
        return float4(color, 1);
    if (near == 0)
        return 0;

    [unroll]
    for (i = 0; i < width * width; ++i)
    {
        int2 offset = int2(i % width, i / width) - 2;
        if (any(abs(offset) > 1))
            isFilled[i] = IsCharacter(texel + offset, used);
    }

    int count = 0;
    bool isInside = isFilled[12];
    float3 inner = 0;
    [unroll]
    for (i = 0; i < 9; ++i)
    {
        int2 offset = int2(i % 3, i / 3) - 1;
        int middle = 12 + offset.x + offset.y * width;
        // Nothing of the wall is in a point that has the character on all sides.
        bool isInner = isFilled[middle] && isFilled[middle - 1] && isFilled[middle + 1] && isFilled[middle - width] && isFilled[middle + width];
        if (!isInner)
            continue;
        inner += Character.Load(int3(texel + offset, 0)).rgb;
        ++count;
    }

    // Too thin to know its real color, such as a strand of hair.
    if (count == 0)
        return isInside ? float4(color, 1) : 0;

    const float dark = 0.02;
    float innerLight = GetLight(inner / count);
    float light = GetLight(color);
    // The middle of the point is what the other pictures are made from, so it tells which half is right.
    if (isInside)
        return float4(color, clamp((light + dark) / (innerLight + dark), 0.5, 1));
    float amount = light / (innerLight + dark);
    return float4(color, amount) * min(1, 0.5 / max(amount, 0.0001));
}

// The character alone. The color is already multiplied with how much of the point it is.
float4 CutMain(ScreenPoint input) : SV_Target
{
    if (IsOfOtherWindow())
        discard;
    int2 texel = (int2)input.Position.xy;
    float4 color = Character.Load(int3(texel, 0));
    if (Cutout < 0.5)
        return float4(color.rgb, 1);
    // The game starts with a black picture, so soft edges have been darkened by their opacity already.
    if (Cutout < 1.5)
        return color;

    uint width, height;
    Character.GetDimensions(width, height);
    return CutEdge(texel, round(float2(width, height) * PictureEnd), color.rgb);
}

// Remembers which part of the view was cut out. This is kept together with the picture.
float4 CutSlopeMain(ScreenPoint input) : SV_Target
{
    if (IsOfOtherWindow())
        discard;
    return float4(ReadSlope(), 0, 0);
}

// The same for whatever the game shows now, to compare it with what it was asked for.
float4 ProbeMain(ScreenPoint input) : SV_Target
{
    return float4(ReadSlope(), 0, 0);
}

float4 Read(float2 uv)
{
    return Character.SampleLevel(Smooth, uv, 0);
}

// Keeps edges sharper than the graphics card does by itself when a picture is enlarged. Catmull-Rom in five reads.
float4 ReadSharp(float2 uv, float2 size)
{
    float2 position = uv * size;
    float2 center = floor(position - 0.5) + 0.5;
    float2 f = position - center;
    float2 w0 = f * (-0.5 + f * (1 - 0.5 * f));
    float2 w1 = 1 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 p0 = (center - 1) / size;
    float2 p12 = (center + w2 / w12) / size;
    float2 p3 = (center + 2) / size;
    float4 middle = Read(p12);
    float4 sum = middle * w12.x * w12.y + Read(float2(p12.x, p0.y)) * w12.x * w0.y
        + Read(float2(p0.x, p12.y)) * w0.x * w12.y + Read(float2(p3.x, p12.y)) * w3.x * w12.y
        + Read(float2(p12.x, p3.y)) * w12.x * w3.y;
    float weight = w12.x * w12.y + w12.x * w0.y + w0.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    // More than all of a point would give the character a bright line.
    float4 result = max(sum / weight, 0);
    return result / max(result.a, 1);
}

float4 ReadCharacter(float2 uv, float2 size)
{
    float2 right = ddx(uv);
    float2 down = ddy(uv);
    // How many pixels of the game end up in one, in each direction. All of them count, or thin hair would flicker.
    float2 count = float2(length(right * size), length(down * size));
    float4 result = 0;
    if (all(count <= 1.05))
    {
        result = ReadSharp(uv, size);
    }
    else
    {
        int2 steps = clamp((int2)ceil(count), 1, 6);
        for (int y = 0; y < steps.y; ++y)
            for (int x = 0; x < steps.x; ++x)
                result += Read(uv + right * ((x + 0.5) / steps.x - 0.5) + down * ((y + 0.5) / steps.y - 0.5));
        result /= steps.x * steps.y;
    }

    // Nothing is known about what is outside, and there should be nothing.
    float2 border = 0.5 / size;
    return all(uv >= -border) && all(uv <= 1 + border) ? result : 0;
}

float4 ComposeMain(ScreenPoint input) : SV_Target
{
    uint width, height;
    Character.GetDimensions(width, height);
    float4 character = ReadCharacter(ToPicture(input.Uv), float2(width, height));
    float3 color = character.rgb * Brightness;
    if (Cutout != 0)
        color += Background.SampleLevel(Smooth, input.Uv, 0).rgb * (1 - saturate(character.a));
    return float4(saturate(color), 1);
}

// A tiny copy that only tells where something is. Each of its pixels has the highest opacity of the part that it stands for.
float4 MeasureMain(ScreenPoint input) : SV_Target
{
    const int steps = 8;
    float2 right = ddx(input.Uv);
    float2 down = ddy(input.Uv);
    float highest = 0;
    for (int y = 0; y < steps; ++y)
        for (int x = 0; x < steps; ++x)
            highest = max(highest, Read(input.Uv + right * ((x + 0.5) / steps - 0.5) + down * ((y + 0.5) / steps - 0.5)).a);
    return highest;
}

// One exact point for each pixel, to compare the pictures of the game with each other.
float4 SampleMain(ScreenPoint input) : SV_Target
{
    uint width, height;
    Character.GetDimensions(width, height);
    return Character.Load(int3((int2)(input.Uv * PictureEnd * float2(width, height)), 0));
}
