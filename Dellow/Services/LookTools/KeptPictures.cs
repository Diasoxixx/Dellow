using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Dellow.Common.Utilities;
using Newtonsoft.Json;

namespace Dellow.Services.LookTools;

/// <summary> A picture that the user keeps for other looks, with the place that it had. </summary>
public sealed record KeptPicture
{
    public string Name { get; init; } = string.Empty;
    public DateTime KeptAt { get; init; }
    public Vector3 Position { get; init; }
    public Vector3 Normal { get; init; }
    public Vector3 Up { get; init; }
    public float Size { get; init; }
    public float Turn { get; init; }
    public float Strength { get; init; } = 1f;
    public bool IsMirrored { get; init; }
    public string? GearPath { get; init; }
    public bool IsOnBothSides { get; init; }
    public bool HasNoBackground { get; init; }
    public Vector3? Color { get; init; }

    /// <summary> Where it is stored. </summary>
    [JsonIgnore]
    public string Folder { get; init; } = string.Empty;

    [JsonIgnore]
    public StampPictureEdit Edit
        => new(HasNoBackground, Color);
}

/// <summary> The pictures for skin and gear that the user keeps, one folder for each. </summary>
public sealed class KeptPictures(string rootPath)
{
    // The list of them shows this one, with the changes of the user.
    private const string ShownFileName = "preview.png";
    private const string OriginalFileName = "original.png";
    private const string PlaceFileName = "place.json";
    private const string UnfinishedEnding = ".new";
    private const int FolderNameLength = 20;
    private const float SmallestSize = 0.001f;
    // Next to the folders of the looks in a backup. No look can be there without its snapshot file.
    private const string BackupFolder = ".dellow-pictures";
    private static readonly string[] FileNames = [ShownFileName, OriginalFileName, PlaceFileName];

    private readonly object _lock = new();
    private volatile KeptPicture[]? _entries;

    /// <summary> The newest ones come first. Null until they are read. </summary>
    public IReadOnlyList<KeptPicture>? Entries
        => _entries;

    public void Load()
    {
        lock (_lock)
        {
            var entries = new List<KeptPicture>();
            if (Directory.Exists(rootPath))
                foreach (var folder in Directory.EnumerateDirectories(rootPath).Where(folder => !folder.EndsWith(UnfinishedEnding, StringComparison.Ordinal)))
                    try
                    {
                        if (JsonConvert.DeserializeObject<KeptPicture>(File.ReadAllText(Path.Combine(folder, PlaceFileName))) is { } entry)
                            entries.Add(entry with { Folder = folder });
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Warning($"[Stamp] The kept picture in '{folder}' could not be read: {ex.Message}");
                    }

            _entries = [.. entries.OrderByDescending(entry => entry.KeptAt)];
        }
    }

    /// <returns> False if it is kept already, with the same place and changes. </returns>
    public bool Keep(SkinStamp stamp)
    {
        var picture = stamp.Picture;
        var original = picture.Original ?? picture;
        var entry = new KeptPicture
        {
            Name = picture.Name, Position = stamp.Position, Normal = stamp.Normal, Up = stamp.Up, Size = stamp.Size, Turn = stamp.Turn,
            Strength = stamp.Strength, IsMirrored = stamp.IsMirrored, GearPath = stamp.GearPath, IsOnBothSides = stamp.IsOnBothSides, HasNoBackground = picture.Edit.HasNoBackground,
            Color = picture.Edit.Color
        };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        // Without the time, so that the same one is found again.
        hash.AppendData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(entry)));
        hash.AppendData(original.Pixels);
        var folder = Path.Combine(rootPath, Convert.ToHexString(hash.GetHashAndReset())[..FolderNameLength]);

        lock (_lock)
        {
            if (_entries == null)
                Load();
            if (_entries!.Any(known => known.Folder == folder))
                return false;

            // A folder with only some of the files would be shown without its picture.
            var unfinished = folder + UnfinishedEnding;
            if (Directory.Exists(unfinished))
                Directory.Delete(unfinished, true);
            Directory.CreateDirectory(unfinished);
            entry = entry with { KeptAt = DateTime.UtcNow, Folder = folder };
            File.WriteAllBytes(Path.Combine(unfinished, ShownFileName), PngWriter.Write(picture.Width, picture.Height, picture.Pixels));
            if (!ReferenceEquals(original, picture))
                File.WriteAllBytes(Path.Combine(unfinished, OriginalFileName), PngWriter.Write(original.Width, original.Height, original.Pixels));
            File.WriteAllText(Path.Combine(unfinished, PlaceFileName), JsonConvert.SerializeObject(entry, Formatting.Indented));
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.Move(unfinished, folder);
            _entries = [entry, .. _entries!];
            return true;
        }
    }

    public void Delete(KeptPicture entry)
    {
        lock (_lock)
        {
            if (Directory.Exists(entry.Folder))
                Directory.Delete(entry.Folder, true);
            _entries = _entries?.Where(known => known.Folder != entry.Folder).ToArray();
        }
    }

    /// <summary> Gives it another name. Its place and the looks that have it stay the same. </summary>
    public void Rename(KeptPicture entry, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name == entry.Name)
            return;

        lock (_lock)
        {
            // It can be deleted meanwhile.
            var file = Path.Combine(entry.Folder, PlaceFileName);
            if (_entries == null || !File.Exists(file))
                return;

            var renamed = entry with { Name = name };
            var temporary = AtomicFileUtil.CreateTemporaryOutputPath(file);
            try
            {
                File.WriteAllText(temporary, JsonConvert.SerializeObject(renamed, Formatting.Indented));
                AtomicFileUtil.Complete(temporary, file);
            }
            finally
            {
                AtomicFileUtil.TryDelete(temporary);
            }

            _entries = Array.ConvertAll(_entries, known => known.Folder == entry.Folder ? renamed : known);
        }
    }

    /// <summary> Adds all pictures to a backup of the looks. </summary>
    public void WriteTo(ZipWriter archive)
    {
        lock (_lock)
        {
            if (!Directory.Exists(rootPath))
                return;

            foreach (var folder in Directory.EnumerateDirectories(rootPath).Where(folder => IsFolderName(Path.GetFileName(folder))))
            foreach (var name in FileNames)
                if (Path.Combine(folder, name) is var file && File.Exists(file))
                    archive.AddFile(file, $"{BackupFolder}/{Path.GetFileName(folder)}/{name}", CompressionLevel.Fastest);
            // They are read later otherwise, when they can be gone.
            archive.Flush();
        }
    }

    /// <summary> How many pictures of a backup are not here. </summary>
    public int CountMissing(string backupPath)
    {
        using var archive = ZipFile.OpenRead(backupPath);
        return FindMissing(archive).Length;
    }

    /// <summary> Adds the pictures of a backup that are not here. </summary>
    /// <returns> How many there were. </returns>
    public int Restore(string backupPath)
    {
        using var archive = ZipFile.OpenRead(backupPath);
        lock (_lock)
        {
            var missing = FindMissing(archive);
            var count = 0;
            foreach (var group in missing)
            {
                var folder = Path.Combine(rootPath, group.Key);
                var unfinished = folder + UnfinishedEnding;
                try
                {
                    if (Directory.Exists(unfinished))
                        Directory.Delete(unfinished, true);
                    Directory.CreateDirectory(unfinished);
                    foreach (var entry in group)
                        ArchiveUtil.ExtractEntry(entry, Path.Combine(unfinished, entry.Name));
                    Directory.Move(unfinished, folder);
                    ++count;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    // The others can still be fine. What is left of this one is replaced the next time.
                    PluginLog.Warning($"[Stamp] A kept picture of the backup could not be restored: {ex.Message}");
                }
            }

            if (count > 0)
                Load();
            return count;
        }
    }

    private IGrouping<string, ZipArchiveEntry>[] FindMissing(ZipArchive archive)
        => archive.Entries.Select(entry => (Entry: entry, Parts: entry.FullName.Split('/')))
            // Nothing else can be written with the names in the file.
            .Where(item => item.Parts is [BackupFolder, var folder, var name] && IsFolderName(folder) && FileNames.Contains(name))
            .GroupBy(item => item.Parts[1], item => item.Entry)
            .Where(group => group.Any(entry => entry.Name == PlaceFileName) && group.Any(entry => entry.Name == ShownFileName)
                && !Directory.Exists(Path.Combine(rootPath, group.Key))).ToArray();

    private static bool IsFolderName(string name)
        => name.Length == FolderNameLength && name.All(char.IsAsciiHexDigitUpper);

    /// <summary> Reads the picture, with the place that it had. </summary>
    public static async Task<SkinStamp> ReadAsync(KeptPicture entry, CancellationToken token = default)
    {
        var file = Path.Combine(entry.Folder, OriginalFileName);
        if (!File.Exists(file))
            file = Path.Combine(entry.Folder, ShownFileName);
        var picture = entry.Edit.Apply(await StampPictureReader.ReadAsync(file, entry.Name, token).ConfigureAwait(false));
        return new SkinStamp(picture, entry.Position, entry.Normal, entry.Up, Math.Max(entry.Size, SmallestSize), entry.Turn,
            Math.Clamp(entry.Strength, 0f, 1f), entry.IsMirrored) { GearPath = entry.GearPath, IsOnBothSides = entry.IsOnBothSides };
    }
}
