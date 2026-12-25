using System.IO.Compression;

namespace Dellow.Common.Utilities;

public static class ArchiveUtil
{
    private const int CopyBufferSize = 81920;
    private const int MaxJsonLength = 64 * 1024 * 1024;

    private static readonly uint[] ChecksumTable = CreateChecksumTable();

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
            foreach (var value in buffer.AsSpan(0, count))
                checksum = ChecksumTable[(byte)(checksum ^ value)] ^ (checksum >> 8);
        }

        // Reading a damaged entry does not have to fail.
        if (length != entry.Length || ~checksum != entry.Crc32)
            throw new InvalidDataException($"'{entry.Name}' in the archive is damaged. Try to get the file again.");
    }

    /// <summary> The CRC-32 that zip archives use. </summary>
    private static uint[] CreateChecksumTable()
    {
        var table = new uint[256];
        for (var i = 0u; i < table.Length; ++i)
        {
            var value = i;
            for (var bit = 0; bit < 8; ++bit)
                value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }

        return table;
    }

    public static void WriteJsonEntry(ZipArchive archive, string entryName, object data)
    {
        var entry = archive.CreateEntry(entryName);
        using var streamWriter = new StreamWriter(entry.Open());
        var payload = JsonConvert.SerializeObject(data, Formatting.Indented);
        streamWriter.Write(payload);
    }
}
