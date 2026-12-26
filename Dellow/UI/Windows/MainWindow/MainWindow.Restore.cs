using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Brings deleted looks back. </summary>
public partial class MainWindow
{
    private static readonly TimeSpan OfferRestoreTime = TimeSpan.FromMinutes(2);

    // What was deleted together last, for a button above the album.
    private RecycledSnapshot[] _lastDeleted = [];
    private long _offerRestoreUntilTick;

    private void OfferRestore(RecycledSnapshot[] deleted)
    {
        _lastDeleted = deleted;
        _offerRestoreUntilTick = Environment.TickCount64 + (long)OfferRestoreTime.TotalMilliseconds;
    }

    /// <summary> Right after a look was deleted, it is one click away. Later, it is still in the recycle bin. </summary>
    private void DrawRestoreButton()
    {
        if (_lastDeleted.Length == 0)
            return;

        if (Environment.TickCount64 > _offerRestoreUntilTick)
        {
            _lastDeleted = [];
            return;
        }

        var closeWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        var width = ImGui.GetContentRegionAvail().X - closeWidth;
        var text = _lastDeleted.Length == 1 ? $"Bring back {_lastDeleted[0].Name}" : $"Bring back the {_lastDeleted.Length} deleted looks";
        // Room for the icon and the edges of the button.
        var shownText = AlbumUi.Shorten(text, width - AlbumUi.GetButtonWidth(string.Empty, FontAwesomeIcon.Undo) - ImGui.GetStyle().ItemSpacing.X);
        var restores = AlbumUi.Button(shownText, FontAwesomeIcon.Undo,
            $"{(shownText == text ? string.Empty : $"{text}\n")}Takes back that you deleted this. Later, you can still do it in Settings > Storage.", new Vector2(width, 0f));
        ImGui.SameLine();
        var closes = AlbumUi.IconButton(FontAwesomeIcon.Times, "Hide this button");
        if (restores)
            RestoreLooks(_lastDeleted);
        if (restores || closes)
            _lastDeleted = [];
    }

    /// <summary> Brings looks back from the recycle bin, with their hearts. Only for the main thread. </summary>
    internal void RestoreLooks(IReadOnlyList<RecycledSnapshot> looks)
    {
        var configuration = _dellow.Configuration;
        var restored = new List<(string OldName, string Path)>();
        var problems = new List<string>();
        foreach (var look in looks)
        {
            try
            {
                var isFavorite = SnapshotRecycleBin.IsFavorite(look);
                var path = SnapshotRecycleBin.Restore(configuration.WorkingDirectory, look);
                restored.Add((look.Name, path));
                if (isFavorite)
                    configuration.FavoriteSnapshots.Add(Path.GetFileName(path));
                _activeSnapshotManager.OnSnapshotMoved(look.SnapshotPath, path);
            }
            catch (Exception ex)
            {
                problems.Add($"{look.Name}: {ex.Message}");
                PluginLog.Error($"Could not restore the look '{look.SnapshotPath}': {ex}");
            }
        }

        if (problems.Count > 0)
            Notify.Error($"Could not bring back {problems.Count} look(s).\n{string.Join('\n', problems.Take(3))}");
        if (restored.Count == 0)
            return;

        configuration.Save();
        // Jobs and scenes go by the name, and that one belongs to the other look now.
        var renamed = restored.Where(look => look.OldName != Path.GetFileName(look.Path)).Select(look => Path.GetFileName(look.Path)).ToArray();
        Notify.Success((restored.Count == 1 ? $"Restored '{Path.GetFileName(restored[0].Path)}'." : $"Restored {restored.Count} looks.")
                       + (renamed.Length > 0 && restored.Count > 1 ? $"\nThese got a new name, because theirs was taken: {string.Join(", ", renamed)}"
                           : renamed.Length > 0 ? "\nIt got a new name, because another look has its old one."
                           : string.Empty));
        _lastDeleted = [.. _lastDeleted.Where(look => Directory.Exists(look.SnapshotPath))];
        if (restored.Count == 1 && _selectedSnapshot == null)
            _pathToSelect = restored[0].Path;
        _dellow.InvokeSnapshotsUpdated();
    }
}
