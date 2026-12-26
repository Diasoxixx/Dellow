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
            Strength = stamp.Strength, IsMirrored = stamp.IsMirrored, GearPath = stamp.GearPath, HasNoBackground = picture.Edit.HasNoBackground,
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

    /// <summary> Reads the picture, with the place that it had. </summary>
    public static async Task<SkinStamp> ReadAsync(KeptPicture entry, CancellationToken token = default)
    {
        var file = Path.Combine(entry.Folder, OriginalFileName);
        if (!File.Exists(file))
            file = Path.Combine(entry.Folder, ShownFileName);
        var picture = entry.Edit.Apply(await StampPictureReader.ReadAsync(file, entry.Name, token).ConfigureAwait(false));
        return new SkinStamp(picture, entry.Position, entry.Normal, entry.Up, Math.Max(entry.Size, SmallestSize), entry.Turn,
            Math.Clamp(entry.Strength, 0f, 1f), entry.IsMirrored) { GearPath = entry.GearPath };
    }
}
