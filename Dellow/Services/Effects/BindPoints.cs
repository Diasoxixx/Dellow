using System.Buffers.Binary;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.Services.Effects;

/// <summary> The points on a character that effects stay with. They have numbers. The game has a file for each race with them. </summary>
internal sealed class BindPoints
{
    private const int HeaderSize = 16;
    private const int NameSize = 32;
    // Name, number, place and turn.
    private const int EntrySize = NameSize + 4 + 6 * sizeof(float);
    // The file is not as expected with more than this, in meters.
    private const float MaximumDistance = 3f;

    private readonly record struct Point(string Bone, Vector3 Place, Vector3 Turn);

    // The most common ones, for characters without a readable file.
    private static readonly Dictionary<int, Point> Usual = new()
    {
        [1] = At("j_kao"), [3] = At("n_buki_l"), [4] = At("n_buki_r"), [5] = At("n_buki_r"), [25] = At("j_kao"), [26] = At("j_kao"), [27] = At("j_kao"),
        [28] = At("j_sebo_c"), [29] = At("j_kosi"), [30] = At("j_sebo_b"), [31] = At("j_kosi"), [32] = At("j_sebo_a"), [33] = At("j_te_r"),
        [34] = At("j_te_l"), [42] = new Point("j_kao", new Vector3(0f, 0.4f, 0f), Vector3.Zero), [43] = At("j_f_eye_l"), [44] = At("j_f_eye_r"),
        [45] = At("j_kao"), [71] = At("n_hara"), [77] = At("n_buki_r"), [78] = At("n_buki_l"), [107] = At("n_throw")
    };

    private readonly Dictionary<int, Point> _points;

    private BindPoints(Dictionary<int, Point> points)
        => _points = points;

    private static Point At(string bone)
        => new(bone, Vector3.Zero, Vector3.Zero);

    public static BindPoints Read(LookFiles files, GenderRace race)
    {
        var path = $"chara/human/c{race.ToRaceCode()}/skeleton/base/b0001/eid_c{race.ToRaceCode()}b0001.eid";
        try
        {
            if (files.Read(path) is { } data && Parse(data) is { Count: > 0 } points)
            {
                PluginLog.Debug($"[Effects] '{path}' has {points.Count} points. The right hand is {(points.TryGetValue(77, out var hand) ? hand : "missing")}.");
                return new BindPoints(points);
            }

            PluginLog.Information($"[Effects] '{path}' could not be used, so the usual points are.");
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Effects] '{path}' could not be read: {ex.Message}");
        }

        return new BindPoints(Usual);
    }

    private static Dictionary<int, Point> Parse(ReadOnlySpan<byte> data)
    {
        var result = new Dictionary<int, Point>();
        if (data.Length < HeaderSize)
            return result;

        var count = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        // Older files have shorter entries without names.
        if (count <= 0 || (data.Length - HeaderSize) / count < EntrySize)
            return result;

        var size = (data.Length - HeaderSize) / count;
        for (var i = 0; i < count; ++i)
        {
            var entry = data.Slice(HeaderSize + i * size, size);
            var end = entry[..NameSize].IndexOf((byte)0);
            if (end <= 0 || !IsBone(entry[..end]))
                return [];

            var place = ReadVector(entry[(NameSize + 4)..]);
            var turn = ReadVector(entry[(NameSize + 4 + 3 * sizeof(float))..]);
            // Damaged, or in another form.
            if (!(place.Length() < MaximumDistance && turn.Length() < MathF.Tau * 4f))
                return [];

            result.TryAdd(BinaryPrimitives.ReadInt32LittleEndian(entry[NameSize..]), new Point(Encoding.ASCII.GetString(entry[..end]), place, turn));
        }

        return result;
    }

    private static bool IsBone(ReadOnlySpan<byte> name)
    {
        foreach (var letter in name)
            if (!char.IsAsciiLetterOrDigit((char)letter) && letter != (byte)'_')
                return false;
        return true;
    }

    private static Vector3 ReadVector(ReadOnlySpan<byte> data)
        => new(BinaryPrimitives.ReadSingleLittleEndian(data), BinaryPrimitives.ReadSingleLittleEndian(data[4..]),
            BinaryPrimitives.ReadSingleLittleEndian(data[8..]));

    /// <summary> Where a point is on the character, without the size of the bone. </summary>
    public Matrix4x4 Get(ViewerPose pose, int number, string? bone)
    {
        if (!_points.TryGetValue(number, out var point) && !Usual.TryGetValue(number, out point))
            point = bone != null ? At(bone) : default;
        if (bone != null)
            point = point with { Bone = bone };
        if (point.Bone == null)
            return Matrix4x4.Identity;

        var matrix = pose.GetModelMatrix(point.Bone);
        var place = Matrix4x4.CreateRotationX(point.Turn.X) * Matrix4x4.CreateRotationY(point.Turn.Y) * Matrix4x4.CreateRotationZ(point.Turn.Z)
                    * Matrix4x4.CreateTranslation(point.Place);
        return EffectMath.RemoveScale(place * matrix);
    }
}
