namespace Dellow.Services.SyncedLooks;

/// <summary>
/// How sync plugins name the files in their folders. All of them call a file after its hash. Lightless Sync also makes smaller
/// versions of textures and models, which keep the hash of the original in their name but are in folders of their own.
/// </summary>
internal static class SyncedFileName
{
    public const int Sha1Length = 40;
    public const int OriginalRank = 0;
    // Lightless Sync uses a longer hash, but still knows the ones of before.
    private const int LongHashLength = 64;

    // From the best quality to the worst.
    private static readonly string[] ReducedFolders = ["xubc7", "downscaled", "decimated"];

    // The folders also have files that are being downloaded or are packed for sending.
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"
    };

    /// <summary> The hash of the file that was sent, or null if this is not a file for the game that is called after a hash. </summary>
    public static string? GetHash(string path)
    {
        var name = Path.GetFileName(path);
        // Smaller versions can have their size after the hash, as in "<hash>.mip-v2-1024.tex".
        // Files of old versions have no extension.
        var end = name.IndexOf('.');
        var hash = end < 0 ? name : name[..end];
        return hash.Length is Sha1Length or LongHashLength && hash.All(char.IsAsciiHexDigit)
               && (end < 0 || Extensions.Contains(Path.GetExtension(name)))
            ? hash
            : null;
    }

    /// <summary> Lower is better. Everything above <see cref="OriginalRank"/> is not the file that was sent, but a smaller version. </summary>
    public static int GetRank(string path)
    {
        if (GetHash(path) is not { } hash)
            return OriginalRank;

        var folder = Array.FindIndex(ReducedFolders,
            name => string.Equals(name, Path.GetFileName(Path.GetDirectoryName(path)), StringComparison.OrdinalIgnoreCase));
        var hasSize = Path.GetFileNameWithoutExtension(path).Length > hash.Length;
        return folder < 0 && !hasSize ? OriginalRank : 1 + 2 * Math.Max(folder, 0) + (hasSize ? 1 : 0);
    }
}
