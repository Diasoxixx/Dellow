using System.Buffers.Binary;

namespace Dellow.Services.ModelViewer;

/// <summary> What the files that describe a place say about one thing in it. </summary>
/// <param name="Path"> The model or the group of objects, or empty for a marker. </param>
/// <param name="World"> Where it is in the place, for row vectors. </param>
internal readonly record struct SceneryObject(SceneryObjectKind Kind, string Path, Matrix4x4 World);

internal enum SceneryObjectKind
{
    Model,
    Group,
    /// <summary> Where players arrive. </summary>
    Arrival,
    OtherArrival,
    Aetheryte,
    Marker
}

/// <summary> Reads the files that say what is where in a place. Leaves out everything that does not make sense. </summary>
internal static class SceneryLayout
{
    private const int FileHeaderSize = 12;
    private const int InstanceHeaderSize = 48;
    private const int MaximumLayers = 4096;
    private const int MaximumObjects = 100_000;
    private const int MaximumPlates = 4096;
    private const float MaximumPosition = 100_000f;
    private const float MaximumScale = 1000f;

    private const int ModelType = 1;
    private const int MarkerType = 5;
    private const int GroupType = 6;
    private const int AetheryteType = 12;
    private const int ArrivalType = 40;
    private const int PlayerArrival = 1;

    /// <summary> The objects of a .lgb file, which has the layers of a whole place. </summary>
    public static List<SceneryObject> ReadLayers(byte[] data)
    {
        var result = new List<SceneryObject>();
        // The chunk starts with its name, its size, a number and the place of its name.
        if (!TryReadInt(data, FileHeaderSize + 20, out var count))
            return result;

        const int offsets = FileHeaderSize + 24;
        for (var i = 0; i < Math.Min(count, MaximumLayers); ++i)
            if (TryReadInt(data, offsets + i * 4L, out var offset))
                ReadLayer(data, offsets + (long)offset, result);
        return result;
    }

    /// <summary> The objects of a .sgb file, which has a group that can be placed several times. </summary>
    public static List<SceneryObject> ReadGroup(byte[] data)
    {
        const int content = FileHeaderSize + 8;
        var result = new List<SceneryObject>();
        if (!TryReadInt(data, content, out var groupsOffset) || !TryReadInt(data, content + 4, out var groupCount))
            return result;

        for (var i = 0; i < Math.Min(groupCount, MaximumLayers); ++i)
        {
            var group = content + (long)groupsOffset + i * 4L;
            if (!TryReadInt(data, group + 8, out var layersOffset) || !TryReadInt(data, group + 12, out var layerCount))
                continue;

            var layers = group + layersOffset;
            for (var j = 0; j < Math.Min(layerCount, MaximumLayers); ++j)
                if (TryReadInt(data, layers + j * 4L, out var offset))
                    ReadLayer(data, layers + offset, result);
        }

        return result;
    }

    /// <summary> The middle of each piece of the ground, in the order of their models. The height is part of the models. </summary>
    public static List<Vector3> ReadTerrain(byte[] data)
    {
        const int header = 52;
        var result = new List<Vector3>();
        if (!TryReadInt(data, 4, out var count) || !TryReadInt(data, 8, out var size) || size is <= 0 or > 4096)
            return result;

        for (var i = 0; i < Math.Min(count, MaximumPlates) && header + i * 4 + 4 <= data.Length; ++i)
            result.Add(new Vector3((BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(header + i * 4)) + 0.5f) * size, 0f,
                (BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(header + i * 4 + 2)) + 0.5f) * size));
        return result;
    }

    private static void ReadLayer(byte[] data, long start, List<SceneryObject> result)
    {
        if (!TryReadInt(data, start + 8, out var objects) || !TryReadInt(data, start + 12, out var count)
            || !TryReadInt(data, start + 24, out var festival) || !TryReadInt(data, start + 28, out var flags))
            return;

        // Decorations of seasonal events, and things that are only there for a while.
        if ((festival & 0xFFFF) != 0 || (flags & 0xFF) != 0)
            return;

        for (var i = 0; i < count && result.Count < MaximumObjects; ++i)
        {
            if (!TryReadInt(data, start + objects + i * 4L, out var offset))
                return;

            ReadObject(data, start + objects + offset, result);
        }
    }

    private static void ReadObject(byte[] data, long start, List<SceneryObject> result)
    {
        if (start < 0 || start > data.Length - InstanceHeaderSize || !TryReadInt(data, start, out var type)
            || !TryReadTransform(data.AsSpan((int)start + 12), out var world))
            return;

        var content = start + InstanceHeaderSize;
        switch (type)
        {
            case ModelType:
                // A model can be there only for its collision.
                if (content + 24 < data.Length && data[content + 24] != 0
                                               && ReadPath(data, start, content) is { Length: > 0 } model)
                    result.Add(new SceneryObject(SceneryObjectKind.Model, model, world));
                break;
            case GroupType:
                if (ReadPath(data, start, content) is { Length: > 0 } group)
                    result.Add(new SceneryObject(SceneryObjectKind.Group, group, world));
                break;
            case ArrivalType:
                result.Add(new SceneryObject(TryReadInt(data, content, out var arrival) && arrival == PlayerArrival
                    ? SceneryObjectKind.Arrival
                    : SceneryObjectKind.OtherArrival, string.Empty, world));
                break;
            case AetheryteType:
                result.Add(new SceneryObject(SceneryObjectKind.Aetheryte, string.Empty, world));
                break;
            case MarkerType:
                result.Add(new SceneryObject(SceneryObjectKind.Marker, string.Empty, world));
                break;
        }
    }

    private static bool TryReadTransform(ReadOnlySpan<byte> data, out Matrix4x4 result)
    {
        var (position, rotation, scale) = (Read(data, 0), Read(data, 12), Read(data, 24));
        result = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateRotationX(rotation.X) * Matrix4x4.CreateRotationY(rotation.Y)
                 * Matrix4x4.CreateRotationZ(rotation.Z) * Matrix4x4.CreateTranslation(position);
        return IsWithin(position, MaximumPosition) && IsWithin(rotation, 1000f) && IsWithin(scale, MaximumScale);

        static Vector3 Read(ReadOnlySpan<byte> data, int offset)
            => new(BinaryPrimitives.ReadSingleLittleEndian(data[offset..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 4)..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 8)..]));

        // Also wrong for things that are not a number.
        static bool IsWithin(Vector3 value, float limit)
            => Math.Abs(value.X) <= limit && Math.Abs(value.Y) <= limit && Math.Abs(value.Z) <= limit;
    }

    private static string ReadPath(byte[] data, long start, long field)
    {
        const int maximumLength = 512;
        if (!TryReadInt(data, field, out var offset) || offset <= 0 || start + offset >= data.Length)
            return string.Empty;

        var text = data.AsSpan((int)(start + offset));
        var end = text[..Math.Min(text.Length, maximumLength)].IndexOf((byte)0);
        return end <= 0 ? string.Empty : Encoding.UTF8.GetString(text[..end]).ToLowerInvariant();
    }

    private static bool TryReadInt(byte[] data, long offset, out int value)
    {
        value = 0;
        if (offset < 0 || offset > data.Length - sizeof(int))
            return false;

        value = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan((int)offset));
        return true;
    }
}
