using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows one look after the other and takes the photo of each, for looks that were imported or saved without one. </summary>
public sealed partial class ModelViewerWindow
{
    // The game loads sharper textures a bit after the character is there, and a pose needs a moment to begin.
    private const long PhotoDelay = 1500;
    // Something is wrong with a look that is not there after this time.
    private const long LongestPhotoWait = 60_000;

    private sealed class PhotoRound(IReadOnlyList<string> paths)
    {
        public IReadOnlyList<string> Paths { get; } = paths;

        /// <summary> The number of the current look, from 0. </summary>
        public int Index { get; set; } = -1;

        public long StartedAt { get; set; }

        /// <summary> When this was drawn the last time. It waits while another page is open. </summary>
        public int LastFrame { get; set; }

        /// <summary> Since when the look can be seen completely. </summary>
        public long? ReadySince { get; set; }

        /// <summary> Whether its photo was taken and is being saved. </summary>
        public bool IsSaving { get; set; }

        public int SavedCount { get; set; }
        public List<string> Problems { get; } = [];
    }

    private PhotoRound? _photoRound;

    /// <summary> Shows the looks and takes their photos. Those that have a photo by then keep it. </summary>
    internal void TakePhotosOf(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;

        _photoRound = null;
        _showsCharacter = true;
        var round = new PhotoRound(paths);
        ShowNextForPhoto(round);
        _photoRound = round;
    }

    private void ShowNextForPhoto(PhotoRound round)
    {
        ++round.Index;
        round.IsSaving = false;
        round.ReadySince = null;
        round.StartedAt = Environment.TickCount64;
        round.LastFrame = ImGui.GetFrameCount();
        if (round.Index < round.Paths.Count)
        {
            Show(round.Paths[round.Index]);
            return;
        }

        StopPhotoRound();
        _opened = null;
        if (!IsOpen)
            _mainWindow.ShowAlbumPage();
    }

    /// <summary> Says what was done so far. Photos that are saved already stay. </summary>
    private void StopPhotoRound()
    {
        if (_photoRound is not { } round)
            return;

        _photoRound = null;
        var text = round.SavedCount == 1 ? "1 new photo is in your album." : $"{round.SavedCount} new photos are in your album.";
        if (round.Problems.Count > 0)
            Notify.Warning($"{text}\nThese did not work:\n{string.Join('\n', round.Problems.Take(MaximumShownProblems))}"
                           + (round.Problems.Count > MaximumShownProblems ? $"\nand {round.Problems.Count - MaximumShownProblems} more" : string.Empty));
        else
            Notify.Success(text);
    }

    /// <summary> Has to come before the picture, so that it can become the photo in the same frame. </summary>
    /// <returns> Whether to take the photo now. </returns>
    private bool UpdatePhotoRound()
    {
        if (_photoRound is not { } round)
            return false;

        ImGui.AlignTextToFramePadding();
        const string stopText = "Stop";
        var stopWidth = AlbumUi.GetButtonWidth(stopText, null) + ImGui.GetStyle().ItemSpacing.X;
        var path = round.Paths[round.Index];
        ImGui.TextUnformatted(AlbumUi.Shorten($"Taking photo {round.Index + 1} of {round.Paths.Count}: {Path.GetFileName(path)}",
            ImGui.GetContentRegionAvail().X - stopWidth));
        ImGui.SameLine();
        // Another look was chosen in the album, so someone wants to do something else.
        if (AlbumUi.Button(stopText, null, "The photos so far stay in your album.") || _opened?.Snapshot.FullName != path || _labCharacter != null)
        {
            StopPhotoRound();
            return false;
        }

        if (round.IsSaving)
            return false;

        var now = Environment.TickCount64;
        if (round.LastFrame < ImGui.GetFrameCount() - 1)
            (round.StartedAt, round.ReadySince) = (now, null);
        round.LastFrame = ImGui.GetFrameCount();
        var hasFailed = _error != null && !_isLoading && _snapshotPath == path;
        if (hasFailed || now - round.StartedAt > LongestPhotoWait)
        {
            round.Problems.Add($"{Path.GetFileName(path)}: {_error ?? "It took too long."}");
            ShowNextForPhoto(round);
            return false;
        }

        if (!IsShownCompletely(path))
        {
            round.ReadySince = null;
            return false;
        }

        round.ReadySince ??= now;
        return now - round.ReadySince >= PhotoDelay;
    }

    private bool IsShownCompletely(string path)
        => _snapshotPath == path && _bounds != null && _renderer != null && !_isLoading && !_partsChanged && !_isUpdatingParts
           && !_isOpeningAnimator && _unfinishedPoses == 0 && _backgroundLoading == null && !IsLoadingGameView && _shownPicture.View != 0;

    /// <summary> Like the photo that someone takes, but without a question. </summary>
    private void TakePhotoOfRound()
    {
        if (_photoRound is not { } round)
            return;

        var path = round.Paths[round.Index];
        round.IsSaving = true;
        Task<IDalamudTextureWrap> picture;
        try
        {
            picture = DrawPhoto();
        }
        catch (Exception ex)
        {
            FinishPhoto(ex, false);
            return;
        }

        _dellow.ExecuteBackgroundTask(async () =>
        {
            Exception? error = null;
            var isNew = !File.Exists(SnapshotPaths.From(path).PreviewFile);
            try
            {
                // Someone can have added one while this look was loading.
                if (isNew)
                    await SnapshotPreviewService.SaveAsync(path, picture).ConfigureAwait(false);
                else
                    SnapshotPreviewService.Discard(picture);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            _dellow.QueueAction(() => FinishPhoto(error, isNew));
        });
        return;

        void FinishPhoto(Exception? error, bool isNew)
        {
            if (error == null)
            {
                round.SavedCount += isNew ? 1 : 0;
                _mainWindow.ShowNewPicture(path);
            }
            else
            {
                PluginLog.Error($"[Viewer] The photo of '{path}' did not work: {error}");
                round.Problems.Add($"{Path.GetFileName(path)}: {error.Message}");
            }

            // It can be over by now.
            if (_photoRound == round)
                ShowNextForPhoto(round);
        }
    }
}
