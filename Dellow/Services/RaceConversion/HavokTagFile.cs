using System.Buffers.Binary;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Reads the kind of Havok data that skeletons are saved as. Unlike the Havok of the game, this can be used from any thread,
/// but it only returns the plain values.
/// </summary>
/// <remarks>
/// The data is a list of types and objects. Most numbers take as many bytes as they need, texts that were there before are
/// only named by their number, and each object starts with one bit for every member that it has.
/// </remarks>
internal sealed class HavokTagFile
{
    private const ulong Magic = 0xD011FACECAB00D1E;
    private const int MaximumCount = 1 << 20;
    private const int MaximumDepth = 32;

    private enum Tag
    {
        FileInfo = 1,
        Type = 2,
        Object = 3,
        KnownObject = 4,
        End = 7
    }

    private const int Kind = 0x0F;
    private const int IsArray = 0x10;
    private const int IsTuple = 0x20;

    private const int Byte = 1;
    private const int Number = 2;
    private const int Real = 3;
    private const int FirstVector = 4;
    private const int LastVector = 7;
    private const int Reference = 8;
    private const int Structure = 9;
    private const int Text = 10;

    /// <param name="Kind"> The kind of the values, and whether there are many of them. </param>
    /// <param name="Length"> How many values a tuple has. </param>
    /// <param name="Type"> The name of the type of a reference or a structure. </param>
    private readonly record struct Member(string Name, int Kind, int Length, string? Type);

    private sealed record HavokType(string Name, int Parent, Member[] Members);

    /// <summary> Another object of the same file. </summary>
    public readonly record struct ObjectReference(int Number);

    /// <summary> An object or a structure. Members that are not set are left out. </summary>
    public sealed class HavokObject(string type) : Dictionary<string, object>(StringComparer.Ordinal)
    {
        public string Type
            => type;
    }

    private readonly byte[] _data;
    private int _position;
    private readonly List<string> _texts = ["int", string.Empty];
    private readonly List<HavokType> _types = [new(string.Empty, 0, [])];
    private readonly List<HavokObject> _objects = [];

    /// <exception cref="InvalidDataException"> This is another kind of data, or it is damaged. </exception>
    public HavokTagFile(byte[] data)
    {
        _data = data;
        if (data.Length < sizeof(ulong) || BinaryPrimitives.ReadUInt64LittleEndian(data) != Magic)
            throw new InvalidDataException("This is not a Havok tag file.");

        _position = sizeof(ulong);
        while (_position < data.Length)
        {
            var tag = (Tag)ReadNumber();
            if (tag == Tag.End)
                break;

            switch (tag)
            {
                case Tag.FileInfo: ReadFileInfo(); break;
                case Tag.Type: ReadType(); break;
                case Tag.Object or Tag.KnownObject: _objects.Add(ReadObject(GetType(ReadNumber()), 0)); break;
                default: throw new InvalidDataException($"The Havok data has the unknown part {tag}.");
            }
        }
    }

    public IReadOnlyList<HavokObject> Objects
        => _objects;

    /// <summary>
    /// Finds the object of a reference. The first one has the number one, because zero stands for none. Skeletons are often
    /// next to each other, so the wrong number would find the one of another race.
    /// </summary>
    public HavokObject? Find(object? reference, string type)
    {
        if (reference is not ObjectReference { Number: var number })
            return null;

        foreach (var index in new[] { number - 1, number })
            if (index >= 0 && index < _objects.Count && _objects[index].Type == type)
                return _objects[index];
        return null;
    }

    private void ReadFileInfo()
    {
        const int versionWithFlags = 5, flagSize = 6;
        var version = ReadNumber();
        ReadText();
        if (version >= versionWithFlags)
            Skip(flagSize);
    }

    private void ReadType()
    {
        var name = ReadText();
        ReadNumber();
        var parent = ReadNumber();
        if (parent < 0 || parent >= _types.Count)
            throw new InvalidDataException("The Havok data has a type without its parent.");

        // Members are looked up through the parents, so a long line of them would not fit on the stack.
        var ancestors = 0;
        for (var i = parent; i > 0; i = _types[i].Parent)
            if (++ancestors > MaximumDepth)
                throw new InvalidDataException("The Havok data has too many levels.");

        var members = new Member[ReadCount()];
        for (var i = 0; i < members.Length; ++i)
        {
            var memberName = ReadText();
            var kind = ReadNumber();
            var length = (kind & IsTuple) != 0 ? ReadCount() : 0;
            members[i] = new Member(memberName, kind, length, (kind & Kind) is Reference or Structure ? ReadText() : null);
        }

        _types.Add(new HavokType(name, parent, members));
    }

    private HavokType GetType(int index)
        => index > 0 && index < _types.Count ? _types[index] : throw new InvalidDataException("The Havok data has an unknown type.");

    private HavokType GetType(string? name)
        => _types.Skip(1).FirstOrDefault(type => type.Name == name)
           ?? throw new InvalidDataException($"The Havok data has no type '{name}'.");

    private Member[] GetMembers(HavokType type)
        => type.Parent > 0 ? [.. GetMembers(_types[type.Parent]), .. type.Members] : type.Members;

    private HavokObject ReadObject(HavokType type, int depth)
    {
        var members = GetMembers(type);
        var isSet = ReadBits(members.Length);
        var result = new HavokObject(type.Name);
        for (var i = 0; i < members.Length; ++i)
            if (isSet[i])
                result[members[i].Name] = ReadValue(members[i], depth);
        return result;
    }

    private object ReadValue(Member member, int depth)
    {
        CheckDepth(depth);
        if ((member.Kind & IsArray) != 0)
            return ReadArray(member with { Kind = member.Kind & ~IsArray }, ReadCount(), depth);
        if ((member.Kind & IsTuple) != 0)
            return ReadArray(member with { Kind = member.Kind & ~IsTuple }, member.Length, depth);

        return member.Kind switch
        {
            Byte => (int)ReadByte(),
            Number => ReadNumber(),
            Real => ReadReals(1)[0],
            >= FirstVector and <= LastVector => ReadReals(GetVectorSize(member.Kind)),
            Reference => new ObjectReference(ReadNumber()),
            Structure => ReadObject(GetType(member.Type), depth + 1),
            Text => ReadText(),
            _ => throw new InvalidDataException($"The Havok data has the unknown kind {member.Kind}.")
        };
    }

    private static void CheckDepth(int depth)
    {
        if (depth > MaximumDepth)
            throw new InvalidDataException("The Havok data has too many levels.");
    }

    private static int GetVectorSize(int kind)
        => (kind - Real) * 4;

    private object[] ReadArray(Member member, int count, int depth)
    {
        // Structures of structures come here directly, and too many of them would take down the game.
        CheckDepth(depth);
        var result = new object[count];
        if (member.Kind == Number)
        {
            // The size of the numbers, which does not matter as they are saved with as many bytes as they need.
            ReadNumber();
        }
        else if (member.Kind == Structure)
        {
            // All of them have the same members, and the values are ordered by member.
            var type = GetType(member.Type);
            var members = GetMembers(type);
            var isSet = ReadBits(members.Length);
            for (var i = 0; i < count; ++i)
                result[i] = new HavokObject(type.Name);
            foreach (var (item, _) in members.Zip(isSet).Where(item => item.Second))
            {
                var values = (item.Kind & (IsArray | IsTuple)) != 0
                    ? Enumerable.Range(0, count).Select(_ => ReadValue(item, depth + 1)).ToArray()
                    : ReadArray(item, count, depth + 1);
                for (var i = 0; i < count; ++i)
                    ((HavokObject)result[i])[item.Name] = values[i];
            }

            return result;
        }

        for (var i = 0; i < count; ++i)
            result[i] = ReadValue(member, depth + 1);
        return result;
    }

    private bool[] ReadBits(int count)
    {
        var result = new bool[count];
        var bytes = Read((count + 7) / 8);
        for (var i = 0; i < count; ++i)
            result[i] = (bytes[i / 8] >> (i % 8) & 1) != 0;
        return result;
    }

    private int ReadCount()
        => ReadNumber() is >= 0 and <= MaximumCount and var count ? count : throw new InvalidDataException("The Havok data has an impossible size.");

    private string ReadText()
    {
        var length = ReadNumber();
        if (length <= 0)
            return -length < _texts.Count ? _texts[-length] : throw new InvalidDataException("The Havok data has an unknown text.");

        var result = Encoding.UTF8.GetString(Read(length));
        _texts.Add(result);
        return result;
    }

    private float[] ReadReals(int count)
    {
        var bytes = Read(count * sizeof(float));
        var result = new float[count];
        for (var i = 0; i < count; ++i)
            result[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
        return result;
    }

    /// <summary> The lowest bit is the sign, and the highest one of each byte says whether there are more. </summary>
    private int ReadNumber()
    {
        var part = ReadByte();
        var isNegative = (part & 1) != 0;
        long value = part >> 1 & 0x3F;
        for (var shift = 6; (part & 0x80) != 0; shift += 7)
        {
            part = ReadByte();
            if (shift < 34)
                value |= (long)(part & 0x7F) << shift;
        }

        return unchecked((int)(isNegative ? -value : value));
    }

    private byte ReadByte()
        => Read(1)[0];

    private void Skip(int count)
        => Read(count);

    private ReadOnlySpan<byte> Read(int count)
    {
        if (count < 0 || count > _data.Length - _position)
            throw new InvalidDataException("The Havok data ends too early.");

        var result = _data.AsSpan(_position, count);
        _position += count;
        return result;
    }
}
