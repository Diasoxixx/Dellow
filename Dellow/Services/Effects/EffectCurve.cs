using System.Buffers.Binary;

namespace Dellow.Services.Effects;

/// <summary> A number or color that changes over time. The time is in pictures, 30 of them a second. </summary>
internal sealed class EffectCurve
{
    private const int KeySize = 16;

    private enum Outside
    {
        Constant,
        Repeat,
        // Goes on from where it was.
        Add
    }

    private enum Step : short
    {
        Smooth,
        Linear,
        Jump
    }

    private readonly record struct Key(float Time, Step Step, Vector3 Value);

    private readonly Key[] _keys;
    private readonly Outside _before;
    private readonly Outside _after;
    private readonly int _randomKind;

    private EffectCurve(EffectBlocks blocks)
    {
        var data = (blocks.Find("Keys") ?? default).Span;
        _keys = new Key[data.Length / KeySize];
        for (var i = 0; i < _keys.Length; ++i)
        {
            var key = data[(i * KeySize)..];
            var value = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(key[4..]), BinaryPrimitives.ReadSingleLittleEndian(key[8..]),
                BinaryPrimitives.ReadSingleLittleEndian(key[12..]));
            _keys[i] = new Key(BinaryPrimitives.ReadInt16LittleEndian(key), (Step)BinaryPrimitives.ReadInt16LittleEndian(key[2..]),
                float.IsFinite(value.X + value.Y + value.Z) ? value : Vector3.Zero);
        }

        // Damaged files can have them in any order.
        Array.Sort(_keys, static (first, second) => first.Time.CompareTo(second.Time));
        _before = (Outside)blocks.GetNumber("BvPr");
        _after = (Outside)blocks.GetNumber("BvPo");
        _randomKind = blocks.GetNumber("RanT") % 3;
    }

    /// <returns> Null if the file does not have it, or it is empty. </returns>
    public static EffectCurve? Read(EffectBlocks parent, string name)
        => parent.Find(name) is { Length: > 8 } data && new EffectCurve(EffectBlocks.Read(data)) is { _keys.Length: > 0 } curve ? curve : null;

    public float GetNumber(float time)
        => Get(time, false).Z;

    /// <summary> How much a random number between -1 and 1 changes something. </summary>
    public float GetRandom(float time, float random)
        => GetNumber(time) * _randomKind switch
        {
            1 => Math.Abs(random),
            2 => -Math.Abs(random),
            _ => random
        };

    public Vector3 GetColor(float time)
        => Get(time, true);

    private Vector3 Get(float time, bool isColor)
    {
        var (first, last) = (_keys[0], _keys[^1]);
        var length = last.Time - first.Time;
        var added = Vector3.Zero;
        if (length > 0f && (time < first.Time ? _before : time > last.Time ? _after : Outside.Constant) is not Outside.Constant and var outside)
        {
            var rounds = MathF.Floor((time - first.Time) / length);
            time -= rounds * length;
            if (outside == Outside.Add)
                added = (last.Value - first.Value) * rounds;
        }

        if (time <= first.Time)
            return first.Value + added;

        for (var i = 1; i < _keys.Length; ++i)
        {
            var (start, end) = (_keys[i - 1], _keys[i]);
            if (time >= end.Time)
                continue;

            var amount = (time - start.Time) / (end.Time - start.Time);
            amount = start.Step switch
            {
                Step.Jump => 0f,
                // Numbers say how slowly they start and stop with the two values that colors need for red and green.
                Step.Smooth when !isColor => GetSmooth(amount, start.Value.X, start.Value.Y),
                Step.Smooth => amount * amount * (3f - 2f * amount),
                _ => amount
            };
            return Vector3.Lerp(start.Value, end.Value, amount) + added;
        }

        return last.Value + added;
    }

    /// <summary> A curve between 0 and 1 with a flat handle at each end. A length of 1 goes to the middle of the time. </summary>
    private static float GetSmooth(float time, float startLength, float endLength)
    {
        var (first, second) = (Math.Clamp(startLength, 0f, 2f) / 2f, 1f - Math.Clamp(endLength, 0f, 2f) / 2f);
        var (low, high) = (0f, 1f);
        for (var i = 0; i < 14; ++i)
        {
            var middle = (low + high) / 2f;
            var rest = 1f - middle;
            if (3f * rest * rest * middle * first + 3f * rest * middle * middle * second + middle * middle * middle < time)
                low = middle;
            else
                high = middle;
        }

        var place = (low + high) / 2f;
        return place * place * (3f - 2f * place);
    }
}

/// <summary> Three numbers that change over time, such as a place. </summary>
internal sealed class EffectVector
{
    // Which axis each one takes its number from, by the number in the file.
    private static readonly (int X, int Y, int Z)[] Connections =
    [
        (0, 1, 2), (0, 0, 0), (0, 0, 2), (0, 1, 0), (1, 1, 1), (1, 1, 2), (0, 1, 1), (2, 2, 2), (2, 1, 2), (0, 2, 2)
    ];

    private readonly EffectCurve?[] _curves;
    private readonly EffectCurve?[] _randoms;
    private readonly float _missing;
    private readonly bool _isEmpty;

    public EffectVector(EffectBlocks blocks, float missing)
    {
        _missing = missing;
        _curves = Connect([EffectCurve.Read(blocks, "X"), EffectCurve.Read(blocks, "Y"), EffectCurve.Read(blocks, "Z")], blocks.GetNumber("ACT"));
        _randoms = Connect([EffectCurve.Read(blocks, "XR"), EffectCurve.Read(blocks, "YR"), EffectCurve.Read(blocks, "ZR")],
            blocks.GetNumber("ACTR"));
        _isEmpty = _curves.Concat(_randoms).All(curve => curve == null);
    }

    private static EffectCurve?[] Connect(EffectCurve?[] curves, int kind)
    {
        var (x, y, z) = kind >= 0 && kind < Connections.Length ? Connections[kind] : Connections[0];
        return [curves[x], curves[y], curves[z]];
    }

    /// <param name="random"> Numbers between -1 and 1 that stay the same for one particle. </param>
    public Vector3 Get(float time, Vector3 random)
    {
        if (_isEmpty)
            return new Vector3(_missing);

        return new Vector3(Get(0, random.X), Get(1, random.Y), Get(2, random.Z));

        float Get(int axis, float number)
            => (_curves[axis]?.GetNumber(time) ?? _missing) + (_randoms[axis]?.GetRandom(time, number) ?? 0f);
    }
}

/// <summary> A color that changes over time. </summary>
internal sealed class EffectColor(EffectBlocks blocks)
{
    private readonly EffectCurve? _color = EffectCurve.Read(blocks, "RGB");
    private readonly EffectCurve? _opacity = EffectCurve.Read(blocks, "A");
    private readonly EffectCurve?[] _scales = [.. new[] { "SclR", "SclG", "SclB", "SclA" }.Select(name => EffectCurve.Read(blocks, name))];
    private readonly EffectCurve?[] _randoms = [.. new[] { "RanR", "RanG", "RanB", "RanA" }.Select(name => EffectCurve.Read(blocks, name))];
    private readonly EffectCurve? _brightness = EffectCurve.Read(blocks, "Bri");
    private readonly EffectCurve? _randomBrightness = EffectCurve.Read(blocks, "RBri");

    public Vector4 Get(float time, Vector4 random)
    {
        var result = new Vector4(_color?.GetColor(time) ?? Vector3.One, _opacity?.GetNumber(time) ?? 1f);
        for (var i = 0; i < 4; ++i)
            result[i] = (result[i] + (_randoms[i]?.GetRandom(time, random[i]) ?? 0f)) * (_scales[i]?.GetNumber(time) ?? 1f);
        var brightness = (_brightness?.GetNumber(time) ?? 1f) + (_randomBrightness?.GetRandom(time, random.X) ?? 0f);
        return Vector4.Max(new Vector4(result.AsVector3() * brightness, result.W), Vector4.Zero);
    }
}
