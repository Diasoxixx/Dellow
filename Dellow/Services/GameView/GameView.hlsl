// Puts the picture of the character that the game drew in front of the background of the 3D viewer.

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
    // How wide and high these two parts are at a distance of one. Zero if there is only the first.
    float4 Slopes;
    // The used parts of these pictures. Zero for one that is not there.
    float2 SolidEnd;
    float2 SoftEnd;
};

Texture2D Background : register(t0);
Texture2D Character : register(t1);
Texture2D Solid : register(t2);
Texture2D Soft : register(t3);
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
bool IsLastPicture()
{
    if (Slopes.x <= 0)
        return false;
    uint width, height;
    Solid.GetDimensions(width, height);
    float2 used = float2(width, height) * SolidEnd;
    float3 place = Solid.Load(int3(0, 0, 0)).xyz;
    float2 slope = abs(place.xy / place.z) / (1 - 1 / used);
    return dot(abs(slope / Slopes.zw - 1), 1) < dot(abs(slope / Slopes.xy - 1), 1);
}

float2 ToPicture(float2 uv)
{
    float3 position = float3(uv.x * 2 - 1, 1 - uv.y * 2, 1);
    bool isLast = IsLastPicture();
    float3 x = isLast ? LastToPictureX.xyz : ToPictureX.xyz;
    float3 y = isLast ? LastToPictureY.xyz : ToPictureY.xyz;
    float3 w = isLast ? LastToPictureW.xyz : ToPictureW.xyz;
    float2 result = float2(dot(x, position), dot(y, position)) / dot(w, position);
    return float2(result.x * 0.5 + 0.5, 0.5 - result.y * 0.5);
}

float IsFilled(float4 value, float4 low, float4 high)
{
    // The same as in GameViewCutout.
    return any(value < low) || any(value > high) ? 1 : 0;
}

float ReadFilled(Texture2D buffer, float2 end, float4 low, float4 high, float2 uv)
{
    uint width, height;
    buffer.GetDimensions(width, height);
    float2 used = float2(width, height) * end;
    float2 position = clamp(uv * used, 0.5, used - 0.5) - 0.5;
    int2 first = (int2)floor(position);
    int2 last = min(first + 1, (int2)used - 1);
    float2 f = position - first;
    // Numbers cannot be mixed before they are compared.
    return lerp(
        lerp(IsFilled(buffer.Load(int3(first, 0)), low, high), IsFilled(buffer.Load(int3(last.x, first.y, 0)), low, high), f.x),
        lerp(IsFilled(buffer.Load(int3(first.x, last.y, 0)), low, high), IsFilled(buffer.Load(int3(last, 0)), low, high), f.x), f.y);
}

// The color is already multiplied with how much of the point is the character.
float4 Read(float2 uv, float2 size)
{
    // Outside of the used part, the texture can have anything in it.
    float4 result = Character.SampleLevel(Smooth, clamp(uv * PictureEnd, 0.5 / size, PictureEnd - 0.5 / size), 0);
    if (Cutout < 0.5)
        return float4(result.rgb, 1);
    if (Cutout < 1.5)
        return result;

    float amount = SolidEnd.x > 0 ? ReadFilled(Solid, SolidEnd, SolidLow, SolidHigh, uv) : 0;
    if (SoftEnd.x > 0)
        amount = max(amount, ReadFilled(Soft, SoftEnd, SoftLow, SoftHigh, uv));
    return float4(result.rgb * amount, amount);
}

// Keeps edges sharper than the graphics card does by itself when a picture is enlarged. Catmull-Rom in five reads.
float4 ReadSharp(float2 uv, float2 size)
{
    float2 used = size * PictureEnd;
    float2 position = uv * used;
    float2 center = floor(position - 0.5) + 0.5;
    float2 f = position - center;
    float2 w0 = f * (-0.5 + f * (1 - 0.5 * f));
    float2 w1 = 1 + f * f * (-2.5 + 1.5 * f);
    float2 w2 = f * (0.5 + f * (2 - 1.5 * f));
    float2 w3 = f * f * (-0.5 + 0.5 * f);
    float2 w12 = w1 + w2;
    float2 p0 = (center - 1) / used;
    float2 p12 = (center + w2 / w12) / used;
    float2 p3 = (center + 2) / used;
    float4 middle = Read(p12, size);
    float4 sum = middle * w12.x * w12.y + Read(float2(p12.x, p0.y), size) * w12.x * w0.y
        + Read(float2(p0.x, p12.y), size) * w0.x * w12.y + Read(float2(p3.x, p12.y), size) * w3.x * w12.y
        + Read(float2(p12.x, p3.y), size) * w12.x * w3.y;
    float weight = w12.x * w12.y + w12.x * w0.y + w0.x * w12.y + w3.x * w12.y + w12.x * w3.y;
    return saturate(sum / weight);
}

float4 ReadCharacter(float2 uv, float2 size)
{
    float2 right = ddx(uv);
    float2 down = ddy(uv);
    float2 used = size * PictureEnd;
    // How many pixels of the game end up in one, in each direction. All of them count, or thin hair would flicker.
    float2 count = float2(length(right * used), length(down * used));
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
                result += Read(uv + right * ((x + 0.5) / steps.x - 0.5) + down * ((y + 0.5) / steps.y - 0.5), size);
        result /= steps.x * steps.y;
    }

    // Nothing is known about what is outside, and there should be nothing.
    float2 border = 0.5 / used;
    return all(uv >= -border) && all(uv <= 1 + border) ? result : 0;
}

float4 ComposeMain(ScreenPoint input) : SV_Target
{
    uint width, height;
    Character.GetDimensions(width, height);
    float4 character = ReadCharacter(ToPicture(input.Uv), float2(width, height));
    float3 color = character.rgb * Brightness;
    if (Cutout != 0)
        // The game starts with a black picture, so soft edges have been darkened by their opacity already.
        color += Background.SampleLevel(Smooth, input.Uv, 0).rgb * (1 - saturate(character.a));
    return float4(saturate(color), 1);
}

// A tiny copy that only tells where something is. Each of its pixels has the highest opacity of the part that it stands for.
float4 MeasureMain(ScreenPoint input) : SV_Target
{
    const int steps = 8;
    uint width, height;
    Character.GetDimensions(width, height);
    float2 right = ddx(input.Uv);
    float2 down = ddy(input.Uv);
    float highest = 0;
    for (int y = 0; y < steps; ++y)
        for (int x = 0; x < steps; ++x)
            highest = max(highest, Read(input.Uv + right * ((x + 0.5) / steps - 0.5) + down * ((y + 0.5) / steps - 0.5),
                float2(width, height)).a);
    return highest;
}

// One exact point for each pixel, to compare the pictures of the game with each other.
float4 SampleMain(ScreenPoint input) : SV_Target
{
    uint width, height;
    Character.GetDimensions(width, height);
    return Character.Load(int3((int2)(input.Uv * PictureEnd * float2(width, height)), 0));
}
