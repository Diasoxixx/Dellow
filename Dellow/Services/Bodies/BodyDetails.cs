using System.IO.Compression;
using Penumbra.GameData.Enums;

namespace Dellow.Services.Bodies;

/// <summary>
/// All points of the bodies that belong to the same devkit. <see cref="KnownBody"/> only has some of them, which is enough to
/// recognize a body, but not to see every curve of it. Each body is one shared shape and the changes that make it another one.
/// The devkit also has a smooth chest in every size, which creators use to move their clothes from one size to another one.
/// </summary>
internal static class BodyDetails
{
    private const int FileVersion = 2;
    private const float Precision = 20000f;
    private const string ResourceName = "BodyDetails.bin";

    /// <param name="Keys"> The places on the texture, like in <see cref="BodyPoints"/>. </param>
    private sealed record Part(uint[] Keys, Vector3[] Basis, Vector3[][] Changes);

    /// <param name="Chest"> The number of the smooth chest that belongs to it, or <see cref="NoChest"/>. </param>
    private sealed record Shape(Part Part, IReadOnlyList<(int Change, float Weight)> Changes, int Chest);

    /// <param name="Chests"> The same points in every size, only for the side where the first axis is positive. </param>
    private sealed record Content(IReadOnlyDictionary<(string, string, EquipSlot), Shape> Shapes, Vector3[][] Chests);

    private const int NoChest = byte.MaxValue;

    private static readonly Lazy<Content> All = new(Read);

    public static bool Has(KnownBody body)
        => All.Value.Shapes.ContainsKey((body.Name, body.Size, body.Slot));

    /// <summary> All points of a body that Dellow comes with, or null if only some of them are known. </summary>
    public static IReadOnlyDictionary<uint, Vector3>? Find(KnownBody body)
    {
        if (!All.Value.Shapes.TryGetValue((body.Name, body.Size, body.Slot), out var shape))
            return null;

        var positions = (Vector3[])shape.Part.Basis.Clone();
        foreach (var (change, weight) in shape.Changes)
            for (var i = 0; i < positions.Length; ++i)
                positions[i] += shape.Part.Changes[change][i] * weight;
        return shape.Part.Keys.Zip(positions).ToDictionary(item => item.First, item => item.Second with { X = MathF.Abs(item.Second.X) });
    }

    /// <summary> How a smooth surface over the chest moves between two sizes. </summary>
    /// <returns> Nothing if the bodies have none, or the same one. </returns>
    public static IReadOnlyList<(Vector3 Position, Vector3 Move)> FindChestMoves(KnownBody from, KnownBody to)
    {
        var (shapes, chests) = All.Value;
        if (shapes.GetValueOrDefault((from.Name, from.Size, from.Slot)) is not { Chest: not NoChest } before
            || shapes.GetValueOrDefault((to.Name, to.Size, to.Slot)) is not { Chest: not NoChest } after || before.Chest == after.Chest)
            return [];

        return chests[before.Chest].Zip(chests[after.Chest], (position, other) => (position, other - position)).ToArray();
    }

    private static Content Read()
    {
        using var stream = typeof(BodyDetails).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new FileNotFoundException("The points of the bodies are missing.");
        using var reader = new BinaryReader(new BrotliStream(stream, CompressionMode.Decompress));
        if (reader.ReadInt32() != FileVersion)
            throw new InvalidDataException("The points of the bodies have another version.");

        var result = new Dictionary<(string, string, EquipSlot), Shape>();
        foreach (var slot in new[] { EquipSlot.Body, EquipSlot.Legs })
        {
            var keys = new uint[reader.ReadInt32()];
            for (var i = 0; i < keys.Length; ++i)
                keys[i] = reader.ReadUInt32();
            var basis = ReadPositions(reader, keys.Length);
            var changes = new Vector3[reader.ReadInt32()][];
            for (var i = 0; i < changes.Length; ++i)
                changes[i] = ReadPositions(reader, keys.Length);

            var part = new Part(keys, basis, changes);
            for (var i = reader.ReadInt32(); i > 0; --i)
            {
                var (name, size) = (reader.ReadString(), reader.ReadString());
                var chest = reader.ReadByte();
                var own = new (int, float)[reader.ReadByte()];
                for (var j = 0; j < own.Length; ++j)
                    own[j] = (reader.ReadByte(), reader.ReadSingle());
                result[(name, size, slot)] = new Shape(part, own, chest);
            }
        }

        var chests = new Vector3[reader.ReadInt32()][];
        var count = reader.ReadInt32();
        for (var i = 0; i < chests.Length; ++i)
            chests[i] = ReadPositions(reader, count);
        return new Content(result, chests);
    }

    private static Vector3[] ReadPositions(BinaryReader reader, int count)
    {
        var result = new Vector3[count];
        for (var axis = 0; axis < 3; ++axis)
            for (var i = 0; i < count; ++i)
                result[i][axis] = reader.ReadInt16() / Precision;
        return result;
    }
}
