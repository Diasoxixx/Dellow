using System.Buffers.Binary;
using System.IO.Compression;

namespace Dellow.Common.Utilities;

public static class ArchiveUtil
{
    private const int CopyBufferSize = 81920;
    private const int MaxJsonLength = 64 * 1024 * 1024;

    // One table for each of the bytes that are read at once.
    private const int ChecksumStep = sizeof(ulong);
    private static readonly uint[][] ChecksumTables = CreateChecksumTables();

    public static ZipArchiveEntry? FindEntry(ZipArchive archive, string entryName)
    {
        var normalizedName = NormalizeArchivePath(entryName);
        return archive.Entries.FirstOrDefault(entry => string.Equals(NormalizeArchivePath(entry.FullName), normalizedName,
            StringComparison.OrdinalIgnoreCase));
    }

    public static string NormalizeArchivePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').Trim().TrimStart('/');

    public static T? ReadJsonEntry<T>(
        ZipArchive archive,
        string entryName,
        Action<string> onError,
        string? missingMessage = null,
        string? parseFailureMessage = null)
    {
        var entry = FindEntry(archive, entryName);
        if (entry == null)
        {
            onError(missingMessage ?? $"Missing archive entry: {entryName}");
            return default;
        }

        try
        {
            // A small archive can claim to contain any size.
            if (entry.Length > MaxJsonLength)
                throw new InvalidDataException($"The entry has {entry.Length} bytes.");

            using var entryStream = entry.Open();
            using var entryReader = new StreamReader(entryStream);
            return JsonConvert.DeserializeObject<T>(entryReader.ReadToEnd()) ?? throw new InvalidDataException("The entry is empty.");
        }
        catch (Exception ex)
        {
            onError(parseFailureMessage ?? $"Failed to parse archive entry: {entryName}");
            PluginLog.Error($"Failed to parse archive entry {entryName}: {ex}");
            return default;
        }
    }

    /// <summary> Writes an entry to a file, and makes sure that it is what was put into the archive. </summary>
    public static void ExtractEntry(ZipArchiveEntry entry, string outputPath)
    {
        using var input = entry.Open();
        using var output = File.Create(outputPath);
        var buffer = new byte[CopyBufferSize];
        var checksum = uint.MaxValue;
        var length = 0L;
        while (input.Read(buffer) is > 0 and var count)
        {
            length += count;
            if (length > entry.Length)
                break;

            output.Write(buffer, 0, count);
            checksum = UpdateChecksum(checksum, buffer.AsSpan(0, count));
        }

        // Reading a damaged entry does not have to fail.
        if (length != entry.Length || ~checksum != entry.Crc32)
            throw new InvalidDataException($"'{entry.Name}' in the archive is damaged. Try to get the file again.");
    }

    /// <summary> Starts with <see cref="uint.MaxValue"/>, and all bits have to be flipped at the end. </summary>
    public static uint UpdateChecksum(uint checksum, ReadOnlySpan<byte> bytes)
    {
        var tables = ChecksumTables;
        while (bytes.Length >= ChecksumStep)
        {
            var next = BinaryPrimitives.ReadUInt64LittleEndian(bytes) ^ checksum;
            checksum = tables[7][(byte)next] ^ tables[6][(byte)(next >> 8)] ^ tables[5][(byte)(next >> 16)] ^ tables[4][(byte)(next >> 24)]
                       ^ tables[3][(byte)(next >> 32)] ^ tables[2][(byte)(next >> 40)] ^ tables[1][(byte)(next >> 48)] ^ tables[0][next >> 56];
            bytes = bytes[ChecksumStep..];
        }

        foreach (var value in bytes)
            checksum = tables[0][(byte)(checksum ^ value)] ^ (checksum >> 8);
        return checksum;
    }

    /// <summary> The CRC-32 that zip archives use. </summary>
    private static uint[][] CreateChecksumTables()
    {
        var tables = Enumerable.Range(0, ChecksumStep).Select(_ => new uint[256]).ToArray();
        var table = tables[0];
        for (var i = 0u; i < table.Length; ++i)
        {
            var value = i;
            for (var bit = 0; bit < 8; ++bit)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        for (var step = 1; step < tables.Length; ++step)
            for (var i = 0; i < table.Length; ++i)
                tables[step][i] = table[(byte)tables[step - 1][i]] ^ (tables[step - 1][i] >> 8);
        return tables;
    }

    public static void WriteJsonEntry(ZipWriter archive, string entryName, object data)
        => archive.AddText(entryName, JsonConvert.SerializeObject(data, Formatting.Indented));
}
