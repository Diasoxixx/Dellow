using System.Security.Cryptography;

namespace Dellow.Services.SyncedLooks;

/// <summary>
/// What a synced player wore. Only lists the files, which stay in the folder of the sync plugin and are called after their
/// hash there, so that nobody could tell whose they are without this list.
/// </summary>
public sealed class SyncedLook
{
    public int FormatVersion { get; set; } = 1;
    public string Person { get; set; } = string.Empty;
    public int? WorldId { get; set; }
    public string? WorldName { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public string Glamourer { get; set; } = string.Empty;
    public string Customize { get; set; } = string.Empty;
    public string Manipulation { get; set; } = string.Empty;

    /// <summary> The hash of the file for each path of the game. </summary>
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Swaps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Where each file was, by its hash. </summary>
    public Dictionary<string, string> Places { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The hashes of the compressed copies that the sync plugin downloaded instead, by the hash of the original. </summary>
    public Dictionary<string, string> Substitutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Since when too many of its files are missing, or null. </summary>
    public DateTime? IncompleteSinceUtc { get; set; }

    [JsonIgnore]
    public string FullName
        => GetFullName(Person, WorldName);

    public static string GetFullName(string person, string? worldName)
        => string.IsNullOrWhiteSpace(worldName) ? person : $"{person}@{worldName}";

    /// <summary>
    /// The same for as long as someone wears the same. Sync plugins add the files of an emote or a spell when it is used for
    /// the first time, and that is not another look. Neither are other weapons, a visor that was moved or wet clothes.
    /// </summary>
    public string GetId()
        => Hash(SyncedLookDesign.GetLasting(Glamourer), Files.Where(file => IsWorn(file.Key) && !IsWeapon(file.Key)),
            Swaps.Where(swap => IsWorn(swap.Key) && !IsWeapon(swap.Key)), string.Empty);

    /// <summary> Changes with everything that is in the list. </summary>
    public string GetContentId()
        => Hash(Glamourer, Files, Swaps, Manipulation);

    /// <summary> Takes over what is new. Files that were only sent while they were used are kept. </summary>
    public void Update(SyncedLook newer)
    {
        WorldId = newer.WorldId ?? WorldId;
        WorldName = newer.WorldName ?? WorldName;
        Glamourer = newer.Glamourer;
        Manipulation = newer.Manipulation;
        foreach (var (path, hash) in newer.Files)
        {
            Files[path] = hash;
            Swaps.Remove(path);
        }

        foreach (var (path, target) in newer.Swaps)
        {
            Swaps[path] = target;
            Files.Remove(path);
        }

        foreach (var (hash, place) in newer.Places)
        {
            Places[hash] = place;
            // The original is there by now.
            if (!newer.Substitutes.ContainsKey(hash))
                Substitutes.Remove(hash);
        }

        foreach (var (hash, substitute) in newer.Substitutes)
            Substitutes[hash] = substitute;
        var used = Files.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var hash in Places.Keys.Where(hash => !used.Contains(hash)).ToArray())
            Places.Remove(hash);
        foreach (var hash in Substitutes.Keys.Where(hash => !used.Contains(hash)).ToArray())
            Substitutes.Remove(hash);
    }

    /// <summary> Whether a file is part of what can be seen, unlike sounds, animations and effects. </summary>
    public static bool IsWorn(string gamePath)
        => gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
           || gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)
           || (gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
               && gamePath.StartsWith("chara/", StringComparison.OrdinalIgnoreCase));

    /// <summary> The hashes of the missing files that can be seen. </summary>
    /// <param name="found"> The files that are there, by their hash. </param>
    public IReadOnlyCollection<string> GetMissingWornFiles(IReadOnlyDictionary<string, SyncedFile> found)
        => Files.Where(file => IsWorn(file.Key) && !found.ContainsKey(file.Value)).Select(file => file.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool IsWeapon(string gamePath)
        => gamePath.StartsWith("chara/weapon/", StringComparison.OrdinalIgnoreCase);

    /// <summary> Writes down where the files are, and which of them are compressed copies. </summary>
    /// <returns> Whether something of it was not known before. </returns>
    public bool AddFiles(IReadOnlyDictionary<string, SyncedFile> files)
    {
        var isNew = false;
        foreach (var (hash, file) in files)
        {
            isNew |= !string.Equals(Places.GetValueOrDefault(hash), file.Path, StringComparison.OrdinalIgnoreCase);
            Places[hash] = file.Path;
            if (file.IsReduced || string.Equals(file.Hash, hash, StringComparison.OrdinalIgnoreCase))
                continue;

            isNew |= !string.Equals(Substitutes.GetValueOrDefault(hash), file.Hash, StringComparison.OrdinalIgnoreCase);
            Substitutes[hash] = file.Hash;
        }

        return isNew;
    }

    /// <summary> The same look with other places for its files. </summary>
    public SyncedLook WithFiles(IReadOnlyDictionary<string, string> places, IReadOnlyDictionary<string, string> substitutes)
    {
        var look = (SyncedLook)MemberwiseClone();
        var used = Files.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        look.Places = Select(places);
        look.Substitutes = Select(substitutes);
        return look;

        Dictionary<string, string> Select(IReadOnlyDictionary<string, string> all)
            => all.Where(item => used.Contains(item.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private string Hash(string design, IEnumerable<KeyValuePair<string, string>> files,
        IEnumerable<KeyValuePair<string, string>> swaps, string manipulation)
    {
        var text = new StringBuilder();
        text.Append(design).Append('\n').Append(Customize).Append('\n').Append(manipulation).Append('\n');
        foreach (var list in new[] { files, swaps })
        {
            foreach (var (path, target) in list.OrderBy(file => file.Key, StringComparer.OrdinalIgnoreCase))
                text.Append(path.ToLowerInvariant()).Append('|').Append(target.ToLowerInvariant()).Append('\n');
            text.Append('\n');
        }

        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

/// <summary> A file of a look that is still there. </summary>
/// <param name="Hash"> Its own hash, which is another one than the look has if it is a compressed copy. </param>
/// <param name="IsReduced"> The sync plugin only has a smaller version that it made of the file. </param>
public sealed record SyncedFile(string Path, string Hash, bool IsReduced = false);

/// <param name="Look"> With everything that was already known about it. </param>
/// <param name="IsNew"> Whether it was not remembered before. </param>
public sealed record SavedSyncedLook(SyncedLookEntry Entry, SyncedLook Look, bool IsNew);

/// <summary> What has to be known about a look to show it in a list. </summary>
/// <param name="Folder"> Has the list of files, and the picture if there is one. </param>
public sealed record SyncedLookEntry(string Folder, string FullName, DateTime FirstSeenUtc, DateTime LastSeenUtc,
    int FileCount, string Glamourer, DateTime? IncompleteSinceUtc = null)
{
    /// <summary> The last two folders, which stay the same if the settings of the game are moved. </summary>
    public string Key
        => $"{Path.GetFileName(Path.GetDirectoryName(Folder))}/{Path.GetFileName(Folder)}";
}
