using ECommons.Configuration;

namespace Dellow;

public class Configuration
{
    public string WorkingDirectory { get; set; } = string.Empty;
    public bool DisableAutomaticRevert { get; set; }
    public bool AllowOutsideGpose { get; set; }
    public bool UseLiveSnapshotData { get; set; }
    public bool UsePenumbraIpcResourcePaths { get; set; }
    public bool IncludeVisibleTempCollectionActors { get; set; }
    public bool DeleteUniqueFilesWithGlamourerHistoryEntry { get; set; }
    public bool TakePictureWhenSaving { get; set; } = true;
    public bool ReplacePictureWhenSaving { get; set; }
    public bool RebuildTogglesInPmp { get; set; } = true;
    public bool UseInstalledModsInPmp { get; set; } = true;
    public bool UseOtherSavesInPmp { get; set; } = true;
    public bool ShowHiddenPartsInPmp { get; set; }
    public bool SplitPiecesInPmp { get; set; }
    public bool AutomaticBackups { get; set; }
    public int AutomaticBackupCopies { get; set; } = 3;
    public string AutomaticBackupDirectory { get; set; } = string.Empty;
    public SnapshotSortMode SnapshotSortMode { get; set; } = SnapshotSortMode.NameAscending;
    public List<GroupScene> GroupScenes { get; set; } = new();
    public bool SpawnMissingSceneActors { get; set; } = true;
    public bool SpreadOutSceneActors { get; set; } = true;

    public bool IsValid()
    {
        return !string.IsNullOrEmpty(WorkingDirectory) && Directory.Exists(WorkingDirectory);
    }

    public void Save()
    {
        EzConfig.Save();
    }
}
