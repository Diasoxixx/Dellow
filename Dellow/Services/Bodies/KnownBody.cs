using System.IO.Compression;
using Penumbra.GameData.Enums;

namespace Dellow.Services.Bodies;

/// <summary> One size of a part of a body mod. </summary>
/// <param name="Name"> The body mod, such as Rue+. </param>
/// <param name="Size"> The size or version of it, or nothing if there is only one. </param>
/// <param name="Family"> Bodies of the same family are made from each other, so their parts nearly meet. </param>
/// <param name="Kind"> The end of the name of its skin material, such as "bibo". It says which textures fit. </param>
/// <param name="Slot"> The part of the body that it is. </param>
/// <param name="Race"> The race that the points are for. Nearly all bodies are made for Midlanders, and the game stretches them for the others. </param>
/// <param name="Points"> See <see cref="BodyPoints"/>. </param>
internal sealed record KnownBody(string Name, string Size, string Family, string Kind, EquipSlot Slot, GenderRace Race,
    IReadOnlyDictionary<uint, Vector3> Points)
{
    private const int FileVersion = 2;
    private const float Precision = 10000f;
    private const string ResourceName = "Bodies.bin";

    // An installed body can have the name of a known one.
    private bool _hasDetails;

    private static readonly Lazy<IReadOnlyList<KnownBody>> KnownBodies = new(ReadKnown);

    /// <summary> The bodies that Dellow comes with. </summary>
    public static IReadOnlyList<KnownBody> Known
        => KnownBodies.Value;

    /// <summary> All points of the body, if Dellow comes with them, and otherwise the same as <see cref="Points"/>. </summary>
    public IReadOnlyDictionary<uint, Vector3> Details
        => _hasDetails && BodyDetails.Find(this) is { } details ? details : Points;

    /// <summary> How a smooth surface over the chest moves from this body to another one, or nothing if Dellow does not have it. </summary>
    public IReadOnlyList<(Vector3 Position, Vector3 Move)> FindChestMoves(KnownBody to)
        => _hasDetails && to._hasDetails ? BodyDetails.FindChestMoves(this, to) : [];

    /// <summary> Whether <see cref="Details"/> has more than <see cref="Points"/>. </summary>
    public bool HasDetails
        => _hasDetails && BodyDetails.Has(this);

    public bool IsFemale
        => Race.Split().Item1 == Gender.Female;

    public string FullName
        => Size.Length == 0 ? Name : $"{Name} ({Size})";

    private static KnownBody[] ReadKnown()
    {
        using var stream = typeof(KnownBody).Assembly.GetManifestResourceStream(ResourceName)
                           ?? throw new FileNotFoundException("The list of bodies is missing.");
        var result = Read(stream);
        foreach (var body in result)
            body._hasDetails = true;
        return result;
    }

    public static KnownBody[] Read(Stream stream)
    {
        using var reader = new BinaryReader(new BrotliStream(stream, CompressionMode.Decompress));
        if (reader.ReadInt32() != FileVersion)
            throw new InvalidDataException("The list of bodies has another version.");

        var result = new KnownBody[reader.ReadInt32()];
        var keys = Array.Empty<uint>();
        for (var i = 0; i < result.Length; ++i)
        {
            var (name, size, family, kind) = (reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());
            var (slot, race) = ((EquipSlot)reader.ReadByte(), (GenderRace)reader.ReadUInt16());
            // Sizes of the same body are next to each other and have the same places on the texture.
            if (reader.ReadBoolean())
            {
                keys = new uint[reader.ReadInt32()];
                var last = 0u;
                for (var j = 0; j < keys.Length; ++j)
                    keys[j] = last += reader.ReadUInt32();
            }

            var values = new Vector3[keys.Length];
            for (var axis = 0; axis < 3; ++axis)
                for (var j = 0; j < values.Length; ++j)
                    values[j][axis] = reader.ReadInt16() / Precision;
            result[i] = new KnownBody(name, size, family, kind, slot, race,
                keys.Zip(values).ToDictionary(item => item.First, item => item.Second));
        }

        return result;
    }

    /// <summary> Makes the file with the bodies that Dellow comes with. </summary>
    public static void Write(Stream stream, IReadOnlyList<KnownBody> shapes)
    {
        using var writer = new BinaryWriter(new BrotliStream(stream, CompressionLevel.SmallestSize));
        writer.Write(FileVersion);
        writer.Write(shapes.Count);
        var known = Array.Empty<uint>();
        foreach (var shape in shapes)
        {
            writer.Write(shape.Name);
            writer.Write(shape.Size);
            writer.Write(shape.Family);
            writer.Write(shape.Kind);
            writer.Write((byte)shape.Slot);
            writer.Write((ushort)shape.Race);
            var keys = shape.Points.Keys.Order().ToArray();
            var isNew = !keys.AsSpan().SequenceEqual(known);
            writer.Write(isNew);
            if (isNew)
            {
                known = keys;
                writer.Write(keys.Length);
                var last = 0u;
                foreach (var key in keys)
                {
                    writer.Write(key - last);
                    last = key;
                }
            }

            for (var axis = 0; axis < 3; ++axis)
                foreach (var key in keys)
                    writer.Write(checked((short)MathF.Round(shape.Points[key][axis] * Precision)));
        }
    }
}
