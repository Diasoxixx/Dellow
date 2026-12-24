namespace Dellow.Services.SnapshotManager;

/// <summary> Files that were changed for a new snapshot, by their content hash. </summary>
internal sealed class NewFiles() : Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
{
    private readonly Dictionary<string, string> _originals = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The hash of the file in the snapshot that each changed one was made from. </summary>
    public IReadOnlyDictionary<string, string> Originals
        => _originals;

    /// <param name="content"> The new content. </param>
    /// <param name="originalHash"> The file that was changed, or null if it is one of the game. </param>
    /// <returns> The hash of the new content. </returns>
    public string Add(byte[] content, string? originalHash)
    {
        var hash = PluginUtil.GetFileHash(content);
        this[hash] = content;
        // Some files are changed more than once.
        if (originalHash != null && originalHash != hash)
            _originals.TryAdd(hash, _originals.GetValueOrDefault(originalHash, originalHash));
        return hash;
    }
}
