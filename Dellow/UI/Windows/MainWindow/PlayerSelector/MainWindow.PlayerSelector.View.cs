using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private bool _isReadingPerson;
    // Only has lists of files, and is removed when the plugin closes.
    private string? _unsavedLookFolder;
    private string? _unsavedLookPhotoFolder;

    /// <summary> Shows the selected person in 3D without saving them. </summary>
    private void DrawViewPersonButton()
    {
        var problem = GetViewPersonProblem();
        var topLeft = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight());
        if (AlbumUi.Button("See in 3D##Person", _isReadingPerson ? null : FontAwesomeIcon.Cube,
                problem ?? "Shows how they look right now, without saving anything to your album.", size, disabled: problem != null)
            && TryGetSelectedActor(out var actor))
            ViewPerson(actor);
        if (_isReadingPerson)
            UiHelpers.DrawLoadingCircle(topLeft + new Vector2(size.Y - ImGui.GetTextLineHeight()) / 2f, ImGui.GetTextLineHeight(), null);
    }

    private string? GetViewPersonProblem()
        => _isReadingPerson ? "The look is being read..."
            : !TryGetSelectedActor(out _) ? "Choose who to look at first."
            : PluginUtil.IsInGpose() ? "This does not work in GPose. Leave it first."
            : !_isActorSnapshottable ? GetSnapshotButtonState().Tooltip
            : null;

    private void ViewPerson(ICharacter actor)
    {
        var name = GetActorDisplayName(actor);
        var isLocalPlayer = Player.Object?.Address == actor.Address;
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        _isReadingPerson = true;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            string? path = null;
            try
            {
                path = await _snapshotFileService.ReadUnsavedLookAsync(actor, isLocalPlayer, folder).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not read the look of '{name}': {ex}");
                Notify.Error($"Could not show {name} in 3D.\n{ex.Message}");
            }

            _dellow.QueueAction(() =>
            {
                _isReadingPerson = false;
                ShowUnsavedLook(path, folder);
            });
        });
    }

    /// <param name="path"> The look, or null if it could not be read. </param>
    /// <param name="folder"> The temporary folder that the look is in. </param>
    /// <param name="photoFolder"> The remembered look on the Friends page that it was read from. New photos of it go there. </param>
    private void ShowUnsavedLook(string? path, string folder, string? photoFolder = null)
    {
        if (path == null)
        {
            DeleteUnsavedLook(folder);
            return;
        }

        // An export of the look before can still need its list of files, or start after the window for the file.
        if (_unsavedLookFolder != null)
            lock (_friendExportFolders)
                _friendExportFolders.Add(_unsavedLookFolder);
        _unsavedLookFolder = folder;
        _unsavedLookPhotoFolder = photoFolder;
        _dellow.ModelViewerWindow.Show(path);
    }

    /// <summary> Where the photo of a look belongs, or null if it is only shown and has no place for one. </summary>
    internal string? GetPhotoFolder(Snapshot look)
        => !UnsavedLookFiles.Contains(look.FullName)
                // The copy keeps the photos of what was changed for itself.
                ? FindFriendCopy(look.FullName) is { IsChanged: false } copy && _glamourerHistory.Entries.Count < 2 && !_dellow.ModelViewerWindow.HasUnsavedChanges
                    ? copy.Entry.Folder
                    : look.FullName
            : _unsavedLookFolder != null && string.Equals(Path.GetDirectoryName(look.FullName), _unsavedLookFolder, StringComparison.OrdinalIgnoreCase)
                ? _unsavedLookPhotoFolder
                : null;

    internal void ForgetUnsavedLook()
    {
        DeleteUnsavedLook(_unsavedLookFolder);
        _unsavedLookFolder = null;
        _unsavedLookPhotoFolder = null;
        lock (_friendExportFolders)
        {
            foreach (var folder in _friendExportFolders)
                DeleteUnsavedLook(folder);
            _friendExportFolders.Clear();
        }
    }

    private static void DeleteUnsavedLook(string? folder)
    {
        if (folder == null || !Directory.Exists(folder))
            return;

        try
        {
            foreach (var path in Directory.EnumerateDirectories(folder))
                UnsavedLookFiles.Remove(path);
            Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not remove '{folder}': {ex.Message}");
        }
    }
}
