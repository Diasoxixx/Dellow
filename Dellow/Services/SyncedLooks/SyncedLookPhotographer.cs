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
internal sealed class SyncedLookPhotographer(Dellow dellow, SyncedLookStore store, SyncedFileFinder finder) : IDisposable
{
    // Large enough for the details of a look, and small enough for a list with hundreds of them.
    private const int PictureSize = 1024;
    // The game has the graphics card for itself in between.
    private const int PauseMs = 1_000;

    /// <param name="Replaces"> Whether the player asked for it, also if there is a photo already. </param>
    /// <param name="NeedsAllFiles"> Leaves out looks that would have holes. </param>
    /// <param name="AddsSides"> Whether the photos from around the look are taken if only those are missing. </param>
    /// <param name="IsInAlbum"> Whether it is a look of the album, which only gets the photos from around it. </param>
    private sealed record Request(string Folder, bool Replaces, bool NeedsAllFiles, bool AddsSides = false, bool IsInAlbum = false)
    {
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

    /// <summary> The same for a look of the album, also if it has such photos of an older version. </summary>
    /// <param name="isAsked"> Whether the player asked for them and wants to know if it does not work. </param>
    public void AddSidesOfAlbum(string path, bool isAsked = false)
    {
        if (View.SideCount > 1)
            Add(new Request(path, isAsked, false, true, true));
    }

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
        ReleaseRenderer();
    }

    private void Add(Request request)
    {
        lock (_lock)
        {
            if (_isDisposed || request.IsDone)
                return;

            var index = _requests.FindIndex(other => IsFor(other, request.Folder));
            if (index >= 0)
            {
                // Someone near can wear a look that is still waiting from the last time.
                if (!request.IsInAlbum && (index > 0 || !_isWorking))
                    _requests[index] = new Request(request.Folder, request.Replaces || _requests[index].Replaces,
                        request.NeedsAllFiles && _requests[index].NeedsAllFiles, request.AddsSides || _requests[index].AddsSides);
                return;
            }

            // Someone looks at it right now, and there can be hundreds of others.
            if (request.IsInAlbum)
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
                await (request.IsInAlbum ? TakeOfAlbumAsync(request.Folder) : TakeAsync(request)).ConfigureAwait(false);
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

        using var look = await LoadAsync(folder, request.NeedsAllFiles).ConfigureAwait(false);
        if (look == null)
            return;

        await WaitForPeaceAsync().ConfigureAwait(false);
        var view = View;
        await RunWhileDrawingAsync(() => Show(look)).ConfigureAwait(false);
        var target = SnapshotPaths.From(folder).PreviewFile;
        if (request.Replaces || !File.Exists(target))
        {
            var picture = await RunWhileDrawingAsync(() => Draw(look, view, 0)).ConfigureAwait(false);
            // Someone can have chosen one while this was drawn.
            if (!request.Replaces && File.Exists(target))
                SnapshotPreviewService.Discard(picture);
            else
                await SnapshotPreviewService.SaveAsync(folder, picture, PictureSize).ConfigureAwait(false);
            ShowNewPicture(folder);
        }

        // Also removes the ones that do not fit to the new photo.
        await LookSidePhotos.SaveAsync(folder, await DrawSidesAsync(look, view, 1).ConfigureAwait(false)).ConfigureAwait(false);
        ShowNewPicture(folder);
    }

    /// <summary>
    /// The picture of the look stays. It can be from the game or of anything else, so the front is among the others as well.
    /// </summary>
    private async Task TakeOfAlbumAsync(string path)
    {
        if (await ReadVersionAsync().ConfigureAwait(false) is not { } version || !LookSidePhotos.AreNeeded(path, version))
            return;

        await WaitForPeaceAsync().ConfigureAwait(false);
        using var look = await PrepareAsync(path).ConfigureAwait(false);
        await WaitForPeaceAsync().ConfigureAwait(false);
        await RunWhileDrawingAsync(() => Show(look)).ConfigureAwait(false);
        var sides = await DrawSidesAsync(look, View, 0).ConfigureAwait(false);
        // Someone can have taken some, or saved the look again, while these were drawn.
        if (!LookSidePhotos.AreNeeded(path, version) || await ReadVersionAsync().ConfigureAwait(false) != version)
        {
            foreach (var side in sides)
                SnapshotPreviewService.Discard(side);
            return;
        }

        await LookSidePhotos.SaveAsync(path, sides, version).ConfigureAwait(false);
        ShowNewPicture(path);
        return;

        async Task<string?> ReadVersionAsync()
            => Directory.Exists(path)
                ? (await JsonUtil.DeserializeAsync<GlamourerHistory>(SnapshotPaths.From(path).GlamourerHistoryFile).ConfigureAwait(false))
                ?.Entries.LastOrDefault()?.Timestamp
                : null;
    }

    /// <param name="first"> The number of the first one, from 0. </param>
    private async Task<List<Task<IDalamudTextureWrap>>> DrawSidesAsync(LoadedLook look, PhotoView view, int first)
    {
        var sides = new List<Task<IDalamudTextureWrap>>();
        try
        {
            // One in each frame, so that the game does not stop for all of them.
            for (var side = first; side < view.SideCount; ++side)
            {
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
    internal sealed record LoadedLook(ViewerModel Model, Matrix4x4[] Pose, ViewerBackground Background, PhotoFraming Framing,
        UploadedTextures Textures) : IDisposable
    {
        public void Dispose()
            => Textures.Dispose();
    }

    /// <summary> Reads a look in the background. </summary>
    /// <returns> Null if files are missing that are needed. </returns>
    internal async Task<LoadedLook?> LoadAsync(string lookFolder, bool needsAllFiles)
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
            return await PrepareAsync(path).ConfigureAwait(false);
        }
        finally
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
    private async Task<LoadedLook> PrepareAsync(string path)
    {
        ViewerModel model;
        Matrix4x4[] pose;
        await _reading.WaitAsync().ConfigureAwait(false);
        try
        {
            (model, pose) = await ReadAsync(path).ConfigureAwait(false);
        }
        finally
        {
            _reading.Release();
        }

        var background = await ReadBackgroundAsync().ConfigureAwait(false);
        await ModelRenderer.PrepareAsync().ConfigureAwait(false);
        ModelRenderer.Measure(model);
        return new LoadedLook(model, pose, background, new PhotoFraming(model, pose),
            new UploadedTextures(Svc.PluginInterface.UiBuilder.DeviceHandle, model, _ => false));
    }

    private static bool IsModel(string gamePath)
        => gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);

    /// <summary> Waits for the end of a fight. </summary>
    private async Task WaitForPeaceAsync()
    {
        while (await Svc.Framework.RunOnFrameworkThread(() => Svc.Condition[ConditionFlag.InCombat] || Svc.Condition[ConditionFlag.BetweenAreas]
                       || Svc.Condition[ConditionFlag.BetweenAreas51]).ConfigureAwait(false))
        {
            ThrowIfDisposed();
            await Task.Delay(PauseMs).ConfigureAwait(false);
        }

        ThrowIfDisposed();
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_isDisposed, this);

    private async Task<(ViewerModel Model, Matrix4x4[] Pose)> ReadAsync(string path)
    {
        var bodies = new BodyLibrary(path, dellow.Configuration.WorkingDirectory, dellow.IpcManager.PenumbraGetModDirectory());
        var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), dellow.SnapshotChangedItemService, path, null, bodies)
            .ConfigureAwait(false);
        var model = reader.ReadCharacter(reader.Parts.Where(part => part != ViewerPart.Weapons).ToHashSet());
        if (model.Meshes.Count == 0)
            throw new InvalidDataException("There is nothing to see of this look.");

        try
        {
            return (model, await ReadPoseAsync(reader, model).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            // Then it stands like its models were made.
            PluginLog.Warning($"The look in '{path}' has no pose for its photo: {ex.Message}");
            return (model, []);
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
            await animator.PlayAsync(animation).ConfigureAwait(false);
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
            {
                if (!settings.IsNeutral)
                {
                    _effects ??= new PhotoEffects(Svc.PluginInterface.UiBuilder.DeviceHandle);
                    _effects.Draw(new PhotoInput(picture, size.Width, size.Height, null, 1f), settings with { Frame = PhotoFrame.Free });
                    picture = _effects.Picture;
                }

                photo = ModelViewerWindow.CopyPicture(picture, size);
                // It is copied a bit later. Until then, nothing else may be drawn to it.
                _effects?.ForgetPicture();
            });
            return photo!;
        }
        catch
        {
            // It can be in the middle of something.
            ReleaseRenderer();
            throw;
        }
    }

    private void ReleaseRenderer()
    {
        _renderer?.Dispose();
        _renderer = null;
        _effects?.Dispose();
        _effects = null;
    }
}
