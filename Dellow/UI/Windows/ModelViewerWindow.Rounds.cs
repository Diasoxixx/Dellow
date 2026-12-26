using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows one look after the other to do something with each of them, such as taking its photo. </summary>
public sealed partial class ModelViewerWindow
{
    // The game loads sharper textures a bit after the character is there, and a pose needs a moment to begin.
    private const long PhotoDelay = 1500;
    // Something is wrong with a look that is not there after this time.
    private const long LongestPhotoWait = 60_000;

    /// <param name="Version"> The version to take the photo of, or null for the photo of the look, which shows the newest one. </param>
    private sealed record RoundTarget(string Path, GlamourerHistoryEntry? Version)
    {
        /// <summary> Where the photo belongs. </summary>
        public string Folder { get; } = Version == null ? Path : LookVersionPhotos.GetFolder(Path, Version);

        public string Name { get; } = Version == null ? System.IO.Path.GetFileName(Path) : GetName(Version);
    }

    private enum RoundWork
    {
        TakePhoto,

        /// <summary> Also for looks that have a photo. </summary>
        ReplacePhoto,

        FixClipping
    }

    private sealed class LookRound(IReadOnlyList<RoundTarget> targets)
    {
        public IReadOnlyList<RoundTarget> Targets { get; } = targets;

        public RoundWork Work { get; init; }

        /// <summary> The number of the current look, from 0. </summary>
        public int Index { get; set; } = -1;

        public long StartedAt { get; set; }

        /// <summary> When this was drawn the last time. It waits while another page is open. </summary>
        public int LastFrame { get; set; }

        /// <summary> Since when the look can be seen completely. </summary>
        public long? ReadySince { get; set; }

        /// <summary> Whether the work on it has begun. </summary>
        public bool IsBusy { get; set; }

        /// <summary> Whether the photo or the new version is being saved. </summary>
        public bool IsSaving { get; set; }

        public int SavedCount { get; set; }

        /// <summary> How many looks did not need anything. </summary>
        public int UnchangedCount { get; set; }

        public List<string> Problems { get; } = [];
    }

    private LookRound? _round;

    /// <summary> Shows the looks and takes their photos. </summary>
    /// <param name="replaces"> Whether they get a new one if they have one by then. </param>
    internal void TakePhotosOf(IReadOnlyList<string> paths, bool replaces = false)
        => StartRound(new LookRound(paths.Select(path => new RoundTarget(path, null)).ToArray())
        {
            Work = replaces ? RoundWork.ReplacePhoto : RoundWork.TakePhoto
        });

    /// <summary> The same for single versions of a look. </summary>
    internal void TakePhotosOf(string path, IReadOnlyList<GlamourerHistoryEntry> versions)
        => StartRound(new LookRound(versions.Select(version => new RoundTarget(path, version)).ToArray()));

    private void StartRound(LookRound round)
    {
        if (round.Targets.Count == 0)
            return;

        StopRound();
        _showsCharacter = true;
        ShowNextOfRound(round);
        _round = round;
    }

    private void ShowNextOfRound(LookRound round)
    {
        ++round.Index;
        round.IsBusy = false;
        round.IsSaving = false;
        round.ReadySince = null;
        round.StartedAt = Environment.TickCount64;
        round.LastFrame = ImGui.GetFrameCount();
        if (round.Index < round.Targets.Count)
        {
            var target = round.Targets[round.Index];
            if (target.Version != null)
                ShowVersion(target.Path, target.Version);
            else
                Show(target.Path);
            return;
        }

        StopRound();
        _opened = null;
        if (!IsOpen)
            _mainWindow.ShowAlbumPage();
    }

    /// <summary> Says what was done so far. What is saved already stays. </summary>
    private void StopRound()
    {
        if (_round is not { } round)
            return;

        _round = null;
        var isClipping = round.Work == RoundWork.FixClipping;
        if (isClipping)
            StopClipping();
        var text = isClipping ? DescribeClippingRound(round)
            : round.SavedCount == 1 ? "1 new photo is in your album." : $"{round.SavedCount} new photos are in your album.";
        if (round.Problems.Count > 0)
            Notify.Warning($"{text}\nThese did not work:\n{string.Join('\n', round.Problems.Take(MaximumShownProblems))}"
                           + (round.Problems.Count > MaximumShownProblems ? $"\nand {round.Problems.Count - MaximumShownProblems} more" : string.Empty));
        else if (round.SavedCount == 0)
            Notify.Info(text);
        else
            Notify.Success(text);
    }

    /// <summary> Has to come before the picture, so that it can become the photo in the same frame. </summary>
    /// <returns> Whether to take the photo now. </returns>
    private bool UpdateRound()
    {
        if (_round is not { } round)
            return false;

        ImGui.AlignTextToFramePadding();
        var isClipping = round.Work == RoundWork.FixClipping;
        const string stopText = "Stop";
        var stopWidth = AlbumUi.GetButtonWidth(stopText, null) + ImGui.GetStyle().ItemSpacing.X;
        var target = round.Targets[round.Index];
        var path = target.Path;
        ImGui.TextUnformatted(AlbumUi.Shorten($"{(isClipping ? "Fixing look" : "Taking photo")} {round.Index + 1} of {round.Targets.Count}: {target.Name}",
            ImGui.GetContentRegionAvail().X - stopWidth));
        ImGui.SameLine();
        // Another look was chosen in the album, so someone wants to do something else.
        if (AlbumUi.Button(stopText, null, isClipping ? "The looks that are fixed already stay fixed." : "The photos so far stay in your album.") || _opened?.Snapshot.FullName != path || _labCharacter != null)
        {
            StopRound();
            return false;
        }

        if (round.IsBusy && isClipping)
            UpdateClippingRound(round);
        if (round.IsBusy || round.IsSaving)
            return false;

        var now = Environment.TickCount64;
        if (round.LastFrame < ImGui.GetFrameCount() - 1)
            (round.StartedAt, round.ReadySince) = (now, null);
        round.LastFrame = ImGui.GetFrameCount();
        var hasFailed = _error != null && !_isLoading && _snapshotPath == path;
        if (hasFailed || now - round.StartedAt > LongestPhotoWait)
        {
            round.Problems.Add($"{target.Name}: {_error ?? "It took too long."}");
            ShowNextOfRound(round);
            return false;
        }

        if (!IsShownCompletely(path) || (target.Version != null && (_chosenLook ?? _looks.LastOrDefault())?.Timestamp != target.Version.Timestamp))
        {
            round.ReadySince = null;
            return false;
        }

        if (isClipping)
        {
            UpdateClippingRound(round);
            return false;
        }

        if (round.ReadySince == null)
        {
            round.ReadySince = now;
            ShowAutomaticView();
        }

        return now - round.ReadySince >= PhotoDelay;
    }

    private bool IsShownCompletely(string path)
        => _snapshotPath == path && _bounds != null && _renderer != null && !_isLoading && !_partsChanged && !_isUpdatingParts
           && !_isOpeningAnimator && _unfinishedPoses == 0 && _backgroundLoading == null && !IsLoadingGameView && _shownPicture.View != 0;

    /// <summary> Like the photo that someone takes, but without a question. </summary>
    private void TakePhotoOfRound()
    {
        if (_round is not { } round)
            return;

        var target = round.Targets[round.Index];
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
            var isNew = round.Work == RoundWork.ReplacePhoto || !File.Exists(SnapshotPaths.From(target.Folder).PreviewFile);
            try
            {
                // Someone can have added one while this look was loading.
                if (isNew && target.Version != null)
                    await LookVersionPhotos.SaveAsync(target.Path, target.Version, picture).ConfigureAwait(false);
                else if (isNew)
                    await SnapshotPreviewService.SaveAsync(target.Path, picture).ConfigureAwait(false);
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
                _mainWindow.ShowNewPicture(target.Folder);
            }
            else
            {
                PluginLog.Error($"[Viewer] The photo of '{target.Name}' did not work: {error}");
                round.Problems.Add($"{target.Name}: {error.Message}");
            }

            // It can be over by now.
            if (_round != round)
                return;

            var sideCount = _dellow.Configuration.Photo.View.GetValid().SideCount;
            if (error == null && isNew && target.Version == null && sideCount > 1 && _snapshotPath == target.Path)
                StartSides(SidesUse.ForLook, sideCount, null, target.Name, target.Folder, round);
            else
                ShowNextOfRound(round);
        }
    }
}
