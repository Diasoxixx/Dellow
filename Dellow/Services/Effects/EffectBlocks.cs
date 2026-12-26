using System.Buffers.Binary;

namespace Dellow.Services.Effects;

/// <summary> The parts of an effect file (.avfx). Each has a short name, and some have others inside. </summary>
internal readonly struct EffectBlocks
{
    private const int HeaderSize = 8;

    private readonly List<(uint Name, ReadOnlyMemory<byte> Data)> _blocks;

    private EffectBlocks(List<(uint, ReadOnlyMemory<byte>)> blocks)
        => _blocks = blocks;

    public static readonly EffectBlocks Empty = new([]);

    public IReadOnlyList<(uint Name, ReadOnlyMemory<byte> Data)> All
        => _blocks;

    /// <summary> Names are stored as a number. </summary>
    public static uint GetName(string name)
        => name.Aggregate(0u, (number, letter) => (number << 8) | letter);

    public static EffectBlocks Read(ReadOnlyMemory<byte> data)
    {
        var result = new List<(uint, ReadOnlyMemory<byte>)>();
        for (var offset = 0; offset + HeaderSize <= data.Length;)
        {
            var name = BinaryPrimitives.ReadUInt32LittleEndian(data.Span[offset..]);
            var size = BinaryPrimitives.ReadInt32LittleEndian(data.Span[(offset + 4)..]);
            offset += HeaderSize;
            if (size < 0 || size > data.Length - offset)
                throw new InvalidDataException("The effect is damaged.");

            result.Add((name, data.Slice(offset, size)));
            // They start at numbers that can be divided by four.
            offset += (size + 3) & ~3;
        }

        return new EffectBlocks(result);
    }

    public ReadOnlyMemory<byte>? Find(string name)
    {
        var number = GetName(name);
        foreach (var (other, data) in _blocks)
            if (other == number)
                return data;
        return null;
    }

    public EffectBlocks GetPart(string name)
        => Find(name) is { } data ? Read(data) : Empty;

    public IEnumerable<ReadOnlyMemory<byte>> FindAll(string name)
    {
        var number = GetName(name);
        return _blocks.Where(block => block.Name == number).Select(block => block.Data);
    }

    public int GetNumber(string name, int missing = 0)
        => Find(name) is { Length: >= 4 } data ? BinaryPrimitives.ReadInt32LittleEndian(data.Span) : missing;

    public float GetDecimal(string name, float missing = 0f)
        => Find(name) is { Length: >= 4 } data && BinaryPrimitives.ReadSingleLittleEndian(data.Span) is var value && float.IsFinite(value)
            ? value
            : missing;

    public bool IsOn(string name)
        => Find(name) is { Length: > 0 } data && data.Span[0] == 1;

    /// <summary> The entries of a list. Files repeat such a list after each new entry, so only the last one has all of them. </summary>
    /// <param name="first"> The name of the first part of each entry. </param>
    public IReadOnlyList<EffectBlocks> GetEntries(string list, string first)
    {
        if (FindAll(list).Select(data => (ReadOnlyMemory<byte>?)data).LastOrDefault() is not { } data)
            return [];

        var number = GetName(first);
        var result = new List<EffectBlocks>();
        foreach (var block in Read(data)._blocks)
        {
            if (block.Name == number || result.Count == 0)
                result.Add(new EffectBlocks([]));
            result[^1]._blocks.Add(block);
        }

        return result;
    }
}
