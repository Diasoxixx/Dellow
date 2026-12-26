namespace Dellow.Services.SyncedLooks;

/// <summary>
/// Sync plugins can download a compressed copy of a texture instead of the one that a player sent. It has another hash, which
/// is only known from what the character wears.
/// </summary>
internal static class SyncedSubstitutes
{
    /// <summary> Finds the files that are used instead of the ones that are not there. Reads them for their hashes. </summary>
    /// <param name="look"> The places of the files that are there have to be in it. </param>
    /// <param name="worn"> The file that the character has now for each path of the game. </param>
    /// <param name="earlier"> What the same person wore before. </param>
    /// <returns> The place and the hash of each one, by the hash of the file that was sent. </returns>
    public static Dictionary<string, SyncedFile> Find(SyncedLook look, IReadOnlyDictionary<string, string> worn,
        IReadOnlyList<SyncedLook> earlier)
    {
        var result = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
        if (worn.Count == 0 || !IsWearing(look, worn))
            return result;

        foreach (var (gamePath, hash) in look.Files)
        {
            if (look.Places.ContainsKey(hash) || result.ContainsKey(hash) || !IsTexture(gamePath)
                || !worn.TryGetValue(gamePath, out var place) || !Path.IsPathRooted(place) || !File.Exists(place))
                continue;

            var actual = PluginUtil.GetFileHash(place);
            if (string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase) 
                || !earlier.Any(other => IsOf(other, gamePath, hash, actual)))
                result[hash] = new SyncedFile(place, actual);
        }

        return result;
    }

    /// <summary>
    /// Whether the character has the clothes of a look on for sure. False if that cannot be told, for example without mods.
    /// </summary>
    public static bool IsSurelyWearing(SyncedLook look, IReadOnlyDictionary<string, string> worn)
        => IsWearing(look, worn)
           && look.Files.Any(file => IsShape(file.Key) && look.Places.TryGetValue(file.Value, out var place)
                                     && worn.TryGetValue(file.Key, out var current) && IsSamePlace(current, place));

    /// <summary> The sync plugin knows a new look before the character wears it. Then these are still the files of the last one. </summary>
    private static bool IsWearing(SyncedLook look, IReadOnlyDictionary<string, string> worn)
    {
        foreach (var (gamePath, hash) in look.Files)
        {
            // Sounds, animations and effects can be paused, and textures can be copies.
            if (!IsShape(gamePath) || !look.Places.TryGetValue(hash, out var place))
                continue;
            if (!worn.TryGetValue(gamePath, out var current))
                return false;
            // The same file can also be in an installed mod, so only names that are hashes can tell a difference.
            if (!IsSamePlace(current, place)
                && Path.GetFileNameWithoutExtension(current) is { } name && name.Length == hash.Length
                && name.All(char.IsAsciiHexDigit) && !string.Equals(name, hash, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool IsOf(SyncedLook last, string gamePath, string hash, string actual)
        => last.Files.TryGetValue(gamePath, out var lastHash)
           && !string.Equals(lastHash, hash, StringComparison.OrdinalIgnoreCase)
           && (string.Equals(lastHash, actual, StringComparison.OrdinalIgnoreCase)
               || string.Equals(last.Substitutes.GetValueOrDefault(lastHash), actual, StringComparison.OrdinalIgnoreCase));

    private static bool IsSamePlace(string path, string other)
        => string.Equals(Path.GetFullPath(path), Path.GetFullPath(other), StringComparison.OrdinalIgnoreCase);

    private static bool IsShape(string gamePath)
        => gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    private static bool IsTexture(string gamePath)
        => gamePath.EndsWith("tex", StringComparison.OrdinalIgnoreCase);
}
