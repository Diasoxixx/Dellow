using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace Dellow.Common.Utilities;

/// <summary>
/// Creates a zip archive like <see cref="ZipArchive"/>, but compresses several files at the same time. Compressing takes most
/// of the time of an export or a backup. Can only be used by one thread, and is not finished without <see cref="Complete"/>.
/// </summary>
public sealed class ZipWriter : IDisposable
{
    // Larger files are compressed straight into the archive, so that they do not have to fit into the memory.
    private const long LargestFileInMemory = 64L << 20;
    private const long LargestPendingSize = 256L << 20;

    // Larger ones need the ZIP64 format. This leaves room for files that get larger when they are compressed.
    private const long LargestSmallFile = 0xF0000000L;
    private const int CopyBufferSize = 1 << 17;
    private const int LargestKeptBuffer = 8 << 20;

    private const ushort UsesUtf8 = 1 << 11;
    private const ushort Deflate = 8;
    private const ushort Version = 45;

    // The game is still running.
    private static readonly int LargestPendingCount = Math.Clamp(Environment.ProcessorCount * 3 / 4, 1, 12);

    private readonly record struct Content(uint Checksum, long Length, long CompressedLength);

    private sealed record Entry(byte[] Name, uint Time, bool IsLarge, long Offset, Content Content);

    private readonly FileStream _output;
    private readonly BinaryWriter _writer;
    private readonly List<Entry> _entries = [];
    // Buffers that grow from nothing for each of thousands of files would leave a lot to clean up.
    private readonly ConcurrentBag<MemoryStream> _buffers = [];
    private readonly Queue<(byte[] Name, uint Time, long Size, Task<(Content Content, MemoryStream Data)> Work)> _pending = [];
    private long _pendingSize;

    /// <param name="path"> Must not exist yet. </param>
    public ZipWriter(string path)
    {
        _output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize);
        _writer = new BinaryWriter(_output);
    }

    /// <summary> The file may only be changed or deleted after <see cref="Flush"/>. </summary>
    public void AddFile(string path, string entryName, CompressionLevel level = CompressionLevel.Optimal)
    {
        var file = new FileInfo(path);
        var (name, time, size) = (GetName(entryName), GetTime(file.LastWriteTime), file.Length);
        if (size > LargestFileInMemory)
        {
            Flush();
            using var input = File.OpenRead(path);
            AddLarge(name, time, input, size > LargestSmallFile, level);
            return;
        }

        Add(name, time, size, () => File.OpenRead(path), level);
    }

    public void AddText(string entryName, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Add(GetName(entryName), GetTime(DateTime.Now), bytes.Length, () => new MemoryStream(bytes), CompressionLevel.Optimal);
    }

    /// <summary> Waits until everything that was added is in the archive. </summary>
    public void Flush()
    {
        while (_pending.Count > 0)
            WriteNext();
    }

    public void Complete()
    {
        Flush();
        var start = _output.Position;
        foreach (var entry in _entries)
            WriteDirectoryEntry(entry);
        WriteEnd(start);
        _output.Flush();
    }

    public void Dispose()
    {
        // Files must not stay open after an error, since they may be deleted next.
        foreach (var item in _pending)
            ((IAsyncResult)item.Work).AsyncWaitHandle.WaitOne();
        _pending.Clear();
        _writer.Dispose();
    }

    private void Add(byte[] name, uint time, long size, Func<Stream> open, CompressionLevel level)
    {
        while (_pending.Count > 0 && (_pending.Count >= LargestPendingCount || _pendingSize + size > LargestPendingSize))
            WriteNext();

        _pendingSize += size;
        _pending.Enqueue((name, time, size, Task.Run(() =>
        {
            using var input = open();
            if (!_buffers.TryTake(out var data))
                data = new MemoryStream();
            return (Compress(input, data, level), data);
        })));
    }

    private void WriteNext()
    {
        var (name, time, size, work) = _pending.Peek();
        var (content, data) = work.GetAwaiter().GetResult();
        _pending.Dequeue();
        _pendingSize -= size;

        var entry = new Entry(name, time, false, _output.Position, content);
        WriteHeader(entry);
        data.WriteTo(_output);
        if (data.Capacity <= LargestKeptBuffer)
        {
            data.SetLength(0);
            _buffers.Add(data);
        }

        _entries.Add(entry);
    }

    private void AddLarge(byte[] name, uint time, Stream input, bool isLarge, CompressionLevel level)
    {
        // The sizes are only known afterwards.
        var entry = new Entry(name, time, isLarge, _output.Position, default);
        WriteHeader(entry);
        entry = entry with { Content = Compress(input, _output, level) };
        if (!isLarge && Math.Max(entry.Content.Length, entry.Content.CompressedLength) >= uint.MaxValue)
            throw new IOException($"'{Encoding.UTF8.GetString(name)}' was changed while it was read.");

        var end = _output.Position;
        _output.Position = entry.Offset;
        WriteHeader(entry);
        _output.Position = end;
        _entries.Add(entry);
    }

    private static Content Compress(Stream input, Stream output, CompressionLevel level)
    {
        var start = output.Position;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        var checksum = uint.MaxValue;
        var length = 0L;
        using (var compressor = new DeflateStream(output, level, true))
        {
            while (input.Read(buffer, 0, CopyBufferSize) is > 0 and var count)
            {
                checksum = ArchiveUtil.UpdateChecksum(checksum, buffer.AsSpan(0, count));
                compressor.Write(buffer, 0, count);
                length += count;
            }
        }

        ArrayPool<byte>.Shared.Return(buffer);
        // Nothing at all would not be valid.
        if (output.Position == start)
            output.Write([3, 0]);

        return new Content(~checksum, length, output.Position - start);
    }

    private void WriteHeader(Entry entry)
    {
        _writer.Write(0x04034B50u);
        WriteCommon(entry, entry.IsLarge);
        _writer.Write((ushort)entry.Name.Length);
        _writer.Write((ushort)(entry.IsLarge ? 20 : 0));
        _writer.Write(entry.Name);
        if (!entry.IsLarge)
            return;

        _writer.Write((ushort)1);
        _writer.Write((ushort)16);
        _writer.Write(entry.Content.Length);
        _writer.Write(entry.Content.CompressedLength);
    }

    private void WriteDirectoryEntry(Entry entry)
    {
        var isLarge = entry.IsLarge || entry.Offset >= uint.MaxValue;
        _writer.Write(0x02014B50u);
        _writer.Write(Version);
        WriteCommon(entry, isLarge);
        _writer.Write((ushort)entry.Name.Length);
        _writer.Write((ushort)(isLarge ? 28 : 0));
        // No comment, first disk, and no attributes.
        _writer.Write((ushort)0);
        _writer.Write((ushort)0);
        _writer.Write((ushort)0);
        _writer.Write(0u);
        _writer.Write(isLarge ? uint.MaxValue : (uint)entry.Offset);
        _writer.Write(entry.Name);
        if (!isLarge)
            return;

        _writer.Write((ushort)1);
        _writer.Write((ushort)24);
        _writer.Write(entry.Content.Length);
        _writer.Write(entry.Content.CompressedLength);
        _writer.Write(entry.Offset);
    }

    private void WriteCommon(Entry entry, bool isLarge)
    {
        _writer.Write(isLarge ? Version : (ushort)20);
        _writer.Write(UsesUtf8);
        _writer.Write(Deflate);
        _writer.Write(entry.Time);
        _writer.Write(entry.Content.Checksum);
        _writer.Write(isLarge ? uint.MaxValue : (uint)entry.Content.CompressedLength);
        _writer.Write(isLarge ? uint.MaxValue : (uint)entry.Content.Length);
    }

    private void WriteEnd(long start)
    {
        var end = _output.Position;
        var size = end - start;
        var isLarge = _entries.Count >= ushort.MaxValue || end >= uint.MaxValue;
        if (isLarge)
        {
            _writer.Write(0x06064B50u);
            _writer.Write(44L);
            _writer.Write(Version);
            _writer.Write(Version);
            _writer.Write(0u);
            _writer.Write(0u);
            _writer.Write((long)_entries.Count);
            _writer.Write((long)_entries.Count);
            _writer.Write(size);
            _writer.Write(start);

            _writer.Write(0x07064B50u);
            _writer.Write(0u);
            _writer.Write(end);
            _writer.Write(1u);
        }

        var count = isLarge ? ushort.MaxValue : (ushort)_entries.Count;
        _writer.Write(0x06054B50u);
        _writer.Write(0u);
        _writer.Write(count);
        _writer.Write(count);
        _writer.Write(isLarge ? uint.MaxValue : (uint)size);
        _writer.Write(isLarge ? uint.MaxValue : (uint)start);
        _writer.Write((ushort)0);
    }

    private static byte[] GetName(string entryName)
        => Encoding.UTF8.GetBytes(entryName.Replace('\\', '/'));

    /// <summary> The time in the format of MS-DOS, which starts in 1980. </summary>
    private static uint GetTime(DateTime time)
        => time.Year is < 1980 or > 2107
            ? (1u << 21) | (1u << 16)
            : ((uint)(time.Year - 1980) << 25) | ((uint)time.Month << 21) | ((uint)time.Day << 16)
              | ((uint)time.Hour << 11) | ((uint)time.Minute << 5) | ((uint)time.Second / 2);
}
