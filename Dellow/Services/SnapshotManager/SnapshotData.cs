namespace Dellow.Services.SnapshotManager;

public record SnapshotLiveState(
    string CharacterName,
    string Glamourer,
    string Customize,
    string Manipulation);

/// <param name="CollectionFileList"> The files of the collection, which are only listed when they are needed. Null if there are none. </param>
public record PenumbraPathState(
    Dictionary<string, HashSet<string>> ResourcePaths,
    Lazy<Dictionary<string, string>>? CollectionFileList)
{
    public PenumbraPathState(Dictionary<string, HashSet<string>> resourcePaths, Dictionary<string, string> collectionFiles)
        : this(resourcePaths, collectionFiles.Count > 0 ? new Lazy<Dictionary<string, string>>(collectionFiles) : null)
    {
    }

    /// <summary> Not for the main thread, because it can take a while. </summary>
    public Dictionary<string, string> CollectionFiles
        => CollectionFileList?.Value ?? [];
}

public record SnapshotData(
    string Glamourer,
    string Customize,
    string Manipulation,
    Dictionary<string, string> FileReplacements,
    Dictionary<string, string> FileSwaps,
    Dictionary<string, string> ResolvedPaths);
