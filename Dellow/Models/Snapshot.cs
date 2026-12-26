using Luna;

namespace Dellow.Models;

public sealed record Snapshot(string FullName) : IFileSystemValue<Snapshot>
{
    public string Name => System.IO.Path.GetFileName(FullName);
    public string DisplayName => Name;
    public DateTime CreatedUtc { get; init; }
    public DateTime ModifiedUtc { get; init; }
    /// <summary> When its picture was changed, or null if it has none. </summary>
    public DateTime? PreviewChangedUtc { get; init; }
    /// <summary> When it was put on, as of the last time that the album was read. </summary>
    public DateTime WornUtc { get; init; }
    public string Note { get; init; } = string.Empty;
    public DataPath Path { get; } = new();
    public string Identifier => FullName;
    public IFileSystemData<Snapshot>? Node { get; set; }
}
