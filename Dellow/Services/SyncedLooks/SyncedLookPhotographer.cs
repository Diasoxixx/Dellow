using System.Threading;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Common.Utilities;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;

namespace Dellow.Services.SyncedLooks;

/// <summary>
/// Takes the photos of remembered looks like the 3D viewer does, but without showing it. The person does not have to be near
/// anymore. One look at a time.
/// </summary>
internal sealed partial class SyncedLookPhotographer(Dellow dellow, SyncedLookStore store, SyncedFileFinder finder) : IDisposable
{
    // Large enough for the details of a look, and small enough for a list with hundreds of them.
    private const int PictureSize = 1024;
    // The whole character is on most photos, and no piece of it is larger than this there. A quarter of the memory is enough then.
    private const int WholeBodyTextureSize = 1024;
    private const float LongestWholeBodyZoom = 1.25f;
    // The game has the graphics card for itself in between.
    private const int PauseMs = 300;
    private const int PeaceCheckMs = 1_000;
    // Each photo keeps the graphics card busy for a moment. Right after each other, all sides of a look stop the game for seconds.
    private const int SidePauseMs = 400;

    /// <param name="Replaces"> Whether the player asked for it, also if there is a photo already. </param>
    /// <param name="NeedsAllFiles"> Leaves out looks that would have holes. </param>
    /// <param name="AddsSides"> Whether the photos from around the look are taken if only those are missing. </param>
    private sealed record Request(string Folder, bool Replaces, bool NeedsAllFiles, bool AddsSides = false)
    {
        /// <summary> The folder of the look in the album, or null for the ones of friends. </summary>
        public string? AlbumPath { get; init; }

        /// <summary> The version of that look whose photos belong into the folder, or null for the newest one. </summary>
        public string? Version { get; init; }

        /// <summary> Whether many looks get theirs, so that the player can stop that. </summary>
        public bool IsOneOfMany { get; init; }

        /// <summary> Whether the look was just saved. </summary>
        public bool IsSaved { get; init; }

        /// <summary> Whether a photo that someone chose is replaced as well. </summary>
        public bool ReplacesOwnPhoto { get; init; }

        public bool IsInAlbum
            => AlbumPath != null;

        /// <summary> Whether there is nothing to do. </summary>
        public bool IsDone
            => !IsInAlbum && !Replaces && File.Exists(SnapshotPaths.From(Folder).PreviewFile) && (!AddsSides || LookSidePhotos.Find(Folder).Length > 0);
    }

    // Someone who just looks at the 3D page or the preview needs the bones for a moment.
    private const int PoseTries = 20;
    private const int PoseTryMs = 250;

    private readonly object _lock = new();
    // The preview of the settings reads looks too. Both would take the bones away from each other.
    private readonly SemaphoreSlim _reading = new(1, 1);
    // The one that is being worked on stays the first.
    private readonly List<Request> _requests = [];
    private bool _isWorking;
    private volatile bool _isDisposed;

    // Only for the main thread.
    private ModelRenderer? _renderer;
    private PhotoEffects? _effects;

    /// <summary> Takes a photo of a look that has none. </summary>
    public void Add(string folder, bool needsAllFiles = false)
        => Add(new Request(folder, false, needsAllFiles));

    /// <summary> Takes the photos from around a look if it has none. Its own photo stays. </summary>
    public void AddSides(string folder)
    {
        if (View.SideCount > 1)
            Add(new Request(folder, false, true, true));
    }

    /// <summary> Takes all photos of a look of the album that it does not have, or that are automatic ones of an older version. </summary>
    /// <param name="isAsked"> Whether the player asked for new ones and wants to know if it does not work. </param>
    /// <param name="isOneOfMany"> Whether it can wait until the others are done. </param>
    public void AddOfAlbum(string path, bool isAsked = false, bool isOneOfMany = false)
        => Add(new Request(path, isAsked, false, true) { AlbumPath = path, IsOneOfMany = isOneOfMany });

    /// <summary> The same for a look that was just saved. The character can be gone or wear something else by now. </summary>
    public void AddOfSaved(string path)
        => Add(new Request(path, false, false, dellow.Configuration.Photo.AddsSidesToAlbum)
        {
            AlbumPath = path,
            IsSaved = true,
            ReplacesOwnPhoto = dellow.Configuration.ReplacePictureWhenSaving
        });

    /// <summary> The same for one version. </summary>
    public void AddOfVersion(string path, GlamourerHistoryEntry version)
        => Add(new Request(LookVersionPhotos.GetFolder(path, version), false, false, true) { AlbumPath = path, Version = version.Timestamp });

    /// <summary> Takes a new photo. </summary>
    public void Replace(string folder, bool needsAllFiles = false)
        => Add(new Request(folder, true, needsAllFiles));

    /// <summary> How many looks still get a new photo because the player asked for it. </summary>
    public int WaitingCount
    {
        get
        {
            lock (_lock)
                return _requests.Count(request => request is { Replaces: true, IsInAlbum: false });
        }
    }

    /// <summary> How many looks of the album still get theirs because the player asked for all of them. </summary>
    public int WaitingAlbumCount
    {
        get
        {
            lock (_lock)
                return _requests.Count(request => request.IsOneOfMany);
        }
    }

    public void StopAlbum()
    {
        lock (_lock)
        {
            var current = _isWorking ? _requests.FirstOrDefault() : null;
            _requests.RemoveAll(request => request.IsOneOfMany && request != current);
        }
    }

    /// <summary> Leaves out the photos that nobody asked for, because there should be none anymore. </summary>
    /// <param name="isAlbum"> Whether those of the album are meant, or those of friends. </param>
    public void StopAutomatic(bool isAlbum)
    {
        lock (_lock)
        {
            var current = _isWorking ? _requests.FirstOrDefault() : null;
            _requests.RemoveAll(request => request is { Replaces: false, IsOneOfMany: false } && request.IsInAlbum == isAlbum && !ReferenceEquals(request, current));
        }
    }

    /// <summary> Leaves out the new photos that have not begun yet. </summary>
    public void Stop()
    {
        lock (_lock)
        {
            var current = _isWorking ? _requests.FirstOrDefault() : null;
            _requests.RemoveAll(request => request is { Replaces: true, IsInAlbum: false } && request != current);
        }
    }

    private PhotoView View
        => dellow.Configuration.Photo.View.GetValid();

    /// <summary> Whether the photo of a look is not there yet. </summary>
    public bool IsWaiting(string folder)
    {
        lock (_lock)
            return _requests.Any(request => IsFor(request, folder));
    }

    /// <summary> Has to be called on the main thread. </summary>
    public void Dispose()
    {
        _isDisposed = true;
        lock (_lock)
            _requests.Clear();
        if (_gamePhotos is { } photos)
            Finish(photos, GameResult.Failed);
        ReleaseRenderer();
    }

    private void Add(Request request)
    {
        lock (_lock)
        {
            if (_isDisposed || request.IsDone)
                return;

            // The one that is being worked on may show a look of the album as it was before.
            var index = _requests.FindIndex(request.IsInAlbum && _isWorking && _requests.Count > 0 ? 1 : 0, other => IsFor(other, request.Folder));
            if (index >= 0)
            {
                // Someone near can wear a look that is still waiting from the last time.
                if (!request.IsInAlbum && (index > 0 || !_isWorking))
                    _requests[index] = new Request(request.Folder, request.Replaces || _requests[index].Replaces,
                        request.NeedsAllFiles && _requests[index].NeedsAllFiles, request.AddsSides || _requests[index].AddsSides);
                if (request is not { IsInAlbum: true, IsOneOfMany: false } || (!_requests[index].IsOneOfMany && request is { Replaces: false, IsSaved: false }))
                    return;

                // Goes to the front instead, since someone looks at it now.
                _requests.RemoveAt(index);
            }

            // Someone looks at it right now, and there can be hundreds of others.
            if (request is { IsInAlbum: true, IsOneOfMany: false })
                _requests.Insert(_isWorking && _requests.Count > 0 ? 1 : 0, request);
            else
                _requests.Add(request);
            if (_isWorking)
                return;

            _isWorking = true;
        }

        dellow.ExecuteBackgroundTask(WorkAsync);
    }

    private static bool IsFor(Request request, string folder)
        => string.Equals(request.Folder, folder, StringComparison.OrdinalIgnoreCase);

    private async Task WorkAsync()
    {
        while (true)
        {
            Request request;
            lock (_lock)
            {
                if (_requests.Count == 0)
                {
                    _isWorking = false;
                    break;
                }

                request = _requests[0];
            }

            try
            {
                await (request.IsInAlbum ? TakeOfAlbumAsync(request, request.AlbumPath!) : TakeAsync(request)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not take a photo of the look in '{request.Folder}': {ex}");
                if (request.Replaces && !_isDisposed)
                    Notify.Error($"{(request.IsInAlbum ? "The photos from all sides" : "The photo")} did not work.\n{ex.Message}");
            }

            lock (_lock)
                _requests.Remove(request);
            await Task.Delay(PauseMs).ConfigureAwait(false);
        }

        dellow.QueueAction(() =>
        {
            lock (_lock)
                if (_isWorking)
                    return;

            // Nothing stays on the graphics card for the time until the next photo.
            ReleaseRenderer();
        });
    }

    private async Task TakeAsync(Request request)
    {
        var folder = request.Folder;
        if (!Directory.Exists(folder) || request.IsDone)
            return;

        using var look = await LoadAsync(folder, request.NeedsAllFiles, true).ConfigureAwait(false);
        if (look == null)
            return;

        await WaitForPeaceAsync().ConfigureAwait(false);
        var view = View;
        await RunWhileDrawingAsync(() => Show(look)).ConfigureAwait(false);
        var target = SnapshotPaths.From(folder).PreviewFile;
        var first = request.Replaces || !File.Exists(target) ? 0 : 1;
        var photos = await DrawPhotosAsync(look, view, first).ConfigureAwait(false);
        if (first == 0)
        {
            var picture = photos[0];
            photos.RemoveAt(0);
            // Someone can have chosen one while this was drawn.
            if (!request.Replaces && File.Exists(target))
                SnapshotPreviewService.Discard(picture);
            else
                await SavePhotoAsync(folder, picture, photos).ConfigureAwait(false);
        }

        // Also removes the ones that do not fit to the new photo.
        await LookSidePhotos.SaveAsync(folder, photos).ConfigureAwait(false);
        ShowNewPicture(folder);
    }

    /// <summary> Lets go of the others if it does not work. </summary>
    private static async Task SavePhotoAsync(string folder, Task<IDalamudTextureWrap> photo, IEnumerable<Task<IDalamudTextureWrap>> others)
    {
        try
        {
            await SnapshotPreviewService.SaveAsync(folder, photo, PictureSize).ConfigureAwait(false);
        }
        catch
        {
            foreach (var other in others)
                SnapshotPreviewService.Discard(other);
            throw;
        }
    }

    private async Task TakeOfAlbumAsync(Request request, string path)
    {
        var view = request.AddsSides ? View : View with { SideCount = 1 };
        if (await ReadVersionAsync(request, path).ConfigureAwait(false) is not { } version || !IsNeeded(request, version, view))
            return;

        await WaitForPeaceAsync().ConfigureAwait(false);
        using var look = await PrepareAsync(path, version, GetLargestTexture(view)).ConfigureAwait(false);
        await WaitForPeaceAsync().ConfigureAwait(false);
        await RunWhileDrawingAsync(() => Show(look)).ConfigureAwait(false);
        await SaveOfAlbumAsync(request, path, version, view, await DrawPhotosAsync(look, view, 0).ConfigureAwait(false)).ConfigureAwait(false);
    }

    private static bool IsNeeded(Request request, GlamourerHistoryEntry version, PhotoView view)
        => request.Replaces || request.ReplacesOwnPhoto || LookSidePhotos.AreNeeded(request.Folder, version.Timestamp, view.SideCount > 1);

    /// <returns> The version of the look that the photos should show, or null if it is gone. </returns>
    private static async Task<GlamourerHistoryEntry?> ReadVersionAsync(Request request, string path)
    {
        if (!Directory.Exists(path))
            return null;

        var history = await JsonUtil.DeserializeAsync<GlamourerHistory>(SnapshotPaths.From(path).GlamourerHistoryFile).ConfigureAwait(false);
        return request.Version == null ? history?.Entries.LastOrDefault() : history?.Entries.FirstOrDefault(entry => entry.Timestamp == request.Version);
    }

    /// <summary>
    /// A picture that someone chose stays, unless the settings say something else. It can be from the game or of anything else,
    /// so the front is among the others as well.
    /// </summary>
    /// <param name="photos"> All of them, from the front. They are used up. </param>
    private async Task SaveOfAlbumAsync(Request request, string path, GlamourerHistoryEntry version, PhotoView view, List<Task<IDalamudTextureWrap>> photos)
    {
        var folder = request.Folder;
        // Someone can have taken some, or saved the look again, while these were drawn.
        if (!IsNeeded(request, version, view) || (await ReadVersionAsync(request, path).ConfigureAwait(false))?.Timestamp != version.Timestamp)
        {
            foreach (var photo in photos)
                SnapshotPreviewService.Discard(photo);
            return;
        }

        var isOwn = request.ReplacesOwnPhoto || LookSidePhotos.HasAutomaticPhoto(folder) || !File.Exists(SnapshotPaths.From(folder).PreviewFile);
        if (isOwn)
        {
            var picture = photos[0];
            photos.RemoveAt(0);
            // Versions have no folder before their first photo.
            if (request.Version != null)
                Directory.CreateDirectory(folder);
            await SavePhotoAsync(folder, picture, photos).ConfigureAwait(false);
        }
        else if (photos.Count == 1)
        {
            // Only one photo is wanted, and that is there.
            SnapshotPreviewService.Discard(photos[0]);
            photos.Clear();
        }

        await LookSidePhotos.SaveAsync(folder, photos, version.Timestamp, isOwn).ConfigureAwait(false);
        if (request.IsSaved && isOwn && LookVersionPhotos.TryAddFromLook(path, version))
            ShowNewPicture(LookVersionPhotos.GetFolder(path, version));
        ShowNewPicture(folder);
    }

    /// <summary> With the graphics that the player chose, or with those of Dellow if the game cannot do it. </summary>
    /// <param name="first"> The number of the first one, from 0. </param>
    private async Task<List<Task<IDalamudTextureWrap>>> DrawPhotosAsync(LoadedLook look, PhotoView view, int first)
        => await DrawWithGameAsync(look, view, first).ConfigureAwait(false) ?? await DrawSidesAsync(look, view, first).ConfigureAwait(false);

    /// <param name="first"> The number of the first one, from 0. </param>
    private async Task<List<Task<IDalamudTextureWrap>>> DrawSidesAsync(LoadedLook look, PhotoView view, int first)
    {
        var sides = new List<Task<IDalamudTextureWrap>>();
        try
        {
            // Some frames of the game in between, so that it does not stop for all of them.
            for (var side = first; side < view.SideCount; ++side)
            {
                if (side > first)
                    await Task.Delay(SidePauseMs).ConfigureAwait(false);
                var number = side;
                sides.Add(await RunWhileDrawingAsync(() => Draw(look, view, number)).ConfigureAwait(false));
            }
        }
        catch
        {
            foreach (var side in sides)
                SnapshotPreviewService.Discard(side);
            throw;
        }

        return sides;
    }

    private void ShowNewPicture(string folder)
        => dellow.QueueAction(() => dellow.MainWindow.ShowNewPicture(folder));

    /// <summary> Everything that is needed to draw a look. </summary>
    internal sealed record LoadedLook(SnapshotModelReader Reader, ViewerModel Model, Matrix4x4[] Pose, ViewerBackground Background,
        PhotoFraming Framing, UploadedTextures Textures) : IDisposable
    {
        /// <summary> Removes the files that were only written for this, once nobody needs the look anymore. </summary>
        public Action? RemoveFiles { get; init; }

        public void Dispose()
        {
            Textures.Dispose();
            RemoveFiles?.Invoke();
        }
    }

    /// <summary> Reads a look in the background. </summary>
    /// <param name="keepsFiles"> Whether this is for a photo, where the game may need its files until the look is not used anymore. </param>
    /// <returns> Null if files are missing that are needed. </returns>
    internal async Task<LoadedLook?> LoadAsync(string lookFolder, bool needsAllFiles, bool keepsFiles = false)
    {
        var look = store.Read(lookFolder);
        var files = finder.Find(look, false, true);
        var missing = look.Files.Where(file => SyncedLook.IsWorn(file.Key) && !files.ContainsKey(file.Value)).ToArray();
        if (missing.Length > 0 && needsAllFiles)
            return null;
        if (missing.Length > 0 && !look.Files.Any(file => IsModel(file.Key) && files.ContainsKey(file.Value)))
            throw new FileNotFoundException("The files of this look are gone.");

        // Reading a look needs the processor, and a photo the graphics card.
        await WaitForPeaceAsync().ConfigureAwait(false);
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        var path = dellow.SnapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
        try
        {
            var loaded = await PrepareAsync(path, null, keepsFiles ? GetLargestTexture(View) : ViewerTexture.MaximumSize).ConfigureAwait(false);
            if (keepsFiles)
                return loaded with { RemoveFiles = RemoveFiles };

            RemoveFiles();
            return loaded;
        }
        catch
        {
            RemoveFiles();
            throw;
        }

        void RemoveFiles()
        {
            UnsavedLookFiles.Remove(path);
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception ex)
            {
                // The rest is removed when the plugin starts the next time.
                PluginLog.Verbose($"Could not remove '{folder}': {ex.Message}");
            }
        }
    }

    /// <param name="path"> The folder with all files of the look. </param>
    /// <param name="version"> The one to show, or null for the newest one. </param>
    private async Task<LoadedLook> PrepareAsync(string path, GlamourerHistoryEntry? version, int largestTexture)
    {
        SnapshotModelReader reader;
        ViewerModel model;
        Matrix4x4[] pose;
        await _reading.WaitAsync().ConfigureAwait(false);
        try
        {
            (reader, model, pose) = await ReadAsync(path, version, largestTexture).ConfigureAwait(false);
        }
        finally
        {
            _reading.Release();
        }

        var background = await ReadBackgroundAsync().ConfigureAwait(false);
        await ModelRenderer.PrepareAsync().ConfigureAwait(false);
        ModelRenderer.Measure(model);
        return new LoadedLook(reader, model, pose, background, new PhotoFraming(model, pose),
            new UploadedTextures(Svc.PluginInterface.UiBuilder.DeviceHandle, model, _ => false, background));
    }

    private static int GetLargestTexture(PhotoView view)
        => view is { Part: PhotoPart.WholeBody, Zoom: <= LongestWholeBodyZoom } ? WholeBodyTextureSize : ViewerTexture.MaximumSize;

    private static bool IsModel(string gamePath)
        => gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

    /// <summary> Waits for the end of a fight. </summary>
    private async Task WaitForPeaceAsync()
    {
        while (await Svc.Framework.RunOnFrameworkThread(() => Svc.Condition[ConditionFlag.InCombat] || Svc.Condition[ConditionFlag.BetweenAreas]
                       || Svc.Condition[ConditionFlag.BetweenAreas51]).ConfigureAwait(false))
        {
            ThrowIfDisposed();
            await Task.Delay(PeaceCheckMs).ConfigureAwait(false);
        }

        ThrowIfDisposed();
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_isDisposed, this);

    private async Task<(SnapshotModelReader Reader, ViewerModel Model, Matrix4x4[] Pose)> ReadAsync(string path, GlamourerHistoryEntry? version,
        int largestTexture)
    {
        var bodies = new BodyLibrary(path, dellow.Configuration.WorkingDirectory, dellow.IpcManager.PenumbraGetModDirectory());
        var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), dellow.SnapshotChangedItemService, path, version, bodies)
            .ConfigureAwait(false);
        reader.LargestTexture = largestTexture;
        var model = reader.ReadCharacter(reader.Parts.Where(part => part != ViewerPart.Weapons).ToHashSet());
        if (model.Meshes.Count == 0)
            throw new InvalidDataException("There is nothing to see of this look.");

        try
        {
            return (reader, model, await ReadPoseAsync(reader, model).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            // Then it stands like its models were made.
            PluginLog.Warning($"The look in '{path}' has no pose for its photo: {ex.Message}");
            return (reader, model, []);
        }
    }

    /// <summary> The character stands as usual, with the body shape of the look. </summary>
    private async Task<Matrix4x4[]> ReadPoseAsync(SnapshotModelReader reader, ViewerModel model)
    {
        var animator = CharacterAnimator.Open(reader);
        var animation = animator.Animations.FirstOrDefault(animation => animation.Group == AnimationCatalog.PoseGroup);
        if (animation == null)
            return [];

        for (var tries = 0; !await Svc.Framework.RunOnFrameworkThread(dellow.ModelViewerWindow.TryBeginPose).ConfigureAwait(false); ++tries)
        {
            ThrowIfDisposed();
            if (tries >= PoseTries)
                return [];

            await Task.Delay(PoseTryMs).ConfigureAwait(false);
        }

        var isRead = false;
        try
        {
            await animator.PlayAsync(animation, true).ConfigureAwait(false);
            isRead = true;
        }
        finally
        {
            await Svc.Framework.RunOnFrameworkThread(() => dellow.ModelViewerWindow.FinishPose(isRead)).ConfigureAwait(false);
        }

        animator.Update(0f);
        return animator.GetSkinning(model.Bones, model.Weapons);
    }

    /// <summary> The one of the viewer. A place would take too long. </summary>
    private async Task<ViewerBackground> ReadBackgroundAsync()
    {
        var settings = dellow.Configuration.ViewerBackground;
        if (settings == null || settings.Kind == ViewerBackgroundKind.Place)
            return ModelViewerWindow.DefaultBackground;

        try
        {
            return settings.Kind == ViewerBackgroundKind.Colors ? new ViewerBackground.Colors(settings.Top, settings.Bottom)
                : await ModelViewerWindow.ReadBackgroundAsync(settings.Kind, settings.Path, settings.Name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"The background for photos could not be read: {ex.Message}");
            return ModelViewerWindow.DefaultBackground;
        }
    }

    private Task<T> RunWhileDrawingAsync<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        dellow.QueueAction(() =>
        {
            try
            {
                ThrowIfDisposed();
                result.SetResult(action());
            }
            catch (Exception ex)
            {
                result.SetException(ex);
            }
        });
        return result.Task;
    }

    /// <summary> Gives a look to a renderer. </summary>
    internal static void Show(ModelRenderer renderer, LoadedLook look)
    {
        renderer.SetModel(look.Model);
        renderer.SetPose(look.Pose);
        renderer.SetBackground(look.Background);
        renderer.BackgroundTurn = 0f;
        renderer.BackgroundBlur = 0f;
    }

    private bool Show(LoadedLook look)
    {
        try
        {
            Show(_renderer ??= new ModelRenderer(Svc.PluginInterface.UiBuilder.DeviceHandle), look);
            return true;
        }
        catch
        {
            ReleaseRenderer();
            throw;
        }
    }

    /// <summary> The shape of the photos, with a longer side of the given length. </summary>
    internal static (int Width, int Height) GetSize(PhotoSettings settings, int length)
    {
        var area = PhotoSettings.FitFrame(new Vector2(length), settings.Frame);
        return ((int)area.X, (int)area.Y);
    }

    /// <param name="side"> The number of the photo from around the look, from 0. </param>
    private Task<IDalamudTextureWrap> Draw(LoadedLook look, PhotoView view, int side)
    {
        var settings = dellow.Configuration.Photo.Settings.GetValid() with { Blur = 0f };
        var size = GetSize(settings, PictureSize);
        try
        {
            var renderer = _renderer ?? throw new InvalidOperationException("There is nothing to draw.");
            Task<IDalamudTextureWrap>? photo = null;
            renderer.DrawPhoto(size.Width, size.Height, look.Framing.GetCamera(view, (float)size.Width / size.Height, side), (picture, _) =>
                photo = CopyWithEffects(picture, size, settings));
            return photo!;
        }
        catch
        {
            // It can be in the middle of something.
            ReleaseRenderer();
            throw;
        }
    }

    private Task<IDalamudTextureWrap> CopyWithEffects(nint picture, (int Width, int Height) size, PhotoSettings settings)
    {
        if (!settings.IsNeutral)
        {
            _effects ??= new PhotoEffects(Svc.PluginInterface.UiBuilder.DeviceHandle);
            _effects.Draw(new PhotoInput(picture, size.Width, size.Height, null, 1f), settings with { Frame = PhotoFrame.Free });
            picture = _effects.Picture;
        }

        var photo = ModelViewerWindow.CopyPicture(picture, size);
        // It is copied a bit later. Until then, nothing else may be drawn to it.
        _effects?.ForgetPicture();
        return photo;
    }

    private void ReleaseRenderer()
    {
        _renderer?.Dispose();
        _renderer = null;
        _effects?.Dispose();
        _effects = null;
    }
}
