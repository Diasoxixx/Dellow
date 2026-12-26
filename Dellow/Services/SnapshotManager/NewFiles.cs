using Dellow.Services.BodySwap;

namespace Dellow.Services.SnapshotManager;

/// <summary> Files that were changed for a new snapshot, by their content hash. </summary>
internal sealed class NewFiles() : Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
{
    private readonly Dictionary<string, string> _originals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<BodyTarget>> _bodies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> The hash of the file in the snapshot that each changed one was made from. </summary>
    public IReadOnlyDictionary<string, string> Originals
        => _originals;

    /// <summary> The models that were reshaped for other bodies. </summary>
    public IEnumerable<KeyValuePair<string, IReadOnlyList<BodyTarget>>> Bodies
        => _bodies;

    /// <summary> The bodies that a new or saved model was reshaped for, or null. </summary>
    public IReadOnlyList<BodyTarget>? FindBodies(string hash)
        => _bodies.GetValueOrDefault(hash) ?? ReshapedGear.Find(hash);

    public void SetBodies(string hash, IReadOnlyList<BodyTarget> bodies)
        => _bodies[hash] = bodies;

    public NewFiles Clone()
    {
        var result = new NewFiles();
        foreach (var (hash, content) in this)
            result[hash] = content;
        foreach (var (hash, original) in _originals)
            result._originals[hash] = original;
        foreach (var (hash, bodies) in _bodies)
            result._bodies[hash] = bodies;
        return result;
    }

    /// <param name="content"> The new content. </param>
    /// <param name="originalHash"> The file that was changed, or null if it is one of the game. </param>
    /// <returns> The hash of the new content. </returns>
    public string Add(byte[] content, string? originalHash)
    {
        var hash = PluginUtil.GetFileHash(content);
        this[hash] = content;
        // Some files are changed more than once.
        if (originalHash != null && originalHash != hash)
        {
            _originals.TryAdd(hash, _originals.GetValueOrDefault(originalHash, originalHash));
            // Other changes, such as less clipping, do not change the body.
            if (FindBodies(originalHash) is { } bodies)
                _bodies.TryAdd(hash, bodies);
        }

        return hash;
    }
}
