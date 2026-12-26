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
    private sealed record Request(string Folder, bool Replaces, bool NeedsAllFiles);

    private readonly object _lock = new();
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

    /// <summary> Takes a new photo. </summary>
    public void Replace(string folder)
        => Add(new Request(folder, true, false));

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
            if (_isDisposed || (!request.Replaces && File.Exists(SnapshotPaths.From(request.Folder).PreviewFile)))
                return;

            var index = _requests.FindIndex(other => IsFor(other, request.Folder));
            if (index >= 0)
            {
                // Someone near can wear a look that is still waiting from the last time.
                if (index > 0 || !_isWorking)
                    _requests[index] = new Request(request.Folder, request.Replaces || _requests[index].Replaces,
                        request.NeedsAllFiles && _requests[index].NeedsAllFiles);
                return;
            }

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
                await TakeAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Could not take a photo of the look in '{request.Folder}': {ex}");
                if (request.Replaces && !_isDisposed)
                    Notify.Error($"The photo did not work.\n{ex.Message}");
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
        var target = SnapshotPaths.From(request.Folder).PreviewFile;
        if (!Directory.Exists(request.Folder) || (!request.Replaces && File.Exists(target)))
            return;

        var look = store.Read(request.Folder);
        var files = finder.Find(look, false, true);
        var missing = look.Files.Where(file => SyncedLook.IsWorn(file.Key) && !files.ContainsKey(file.Value)).ToArray();
        if (missing.Length > 0 && request.NeedsAllFiles)
            return;
        if (missing.Length > 0 && !look.Files.Any(file => IsModel(file.Key) && files.ContainsKey(file.Value)))
            throw new FileNotFoundException("The files of this look are gone.");

        // Reading a look needs the processor, and a photo the graphics card.
        await WaitForPeaceAsync().ConfigureAwait(false);
        var folder = Path.Combine(Path.GetTempPath(), "Dellow", "Unsaved", Guid.NewGuid().ToString("N"));
        var path = dellow.SnapshotFileService.ReadUnsavedSyncedLook(look, files, folder);
        try
        {
            var (model, pose) = await ReadAsync(path).ConfigureAwait(false);
            var background = await ReadBackgroundAsync().ConfigureAwait(false);
            await ModelRenderer.PrepareAsync().ConfigureAwait(false);
            ModelRenderer.Measure(model);
            using var uploaded = new UploadedTextures(Svc.PluginInterface.UiBuilder.DeviceHandle, model, _ => false);
            await WaitForPeaceAsync().ConfigureAwait(false);
            var picture = await RunWhileDrawingAsync(() => Draw(model, pose, background)).ConfigureAwait(false);
            // Someone can have chosen one while this was drawn.
            if (!request.Replaces && File.Exists(target))
            {
                SnapshotPreviewService.Discard(picture);
                return;
            }

            await SnapshotPreviewService.SaveAsync(request.Folder, picture, PictureSize).ConfigureAwait(false);
            dellow.QueueAction(() => dellow.MainWindow.ShowNewPicture(request.Folder));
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
        if (animation == null || !await Svc.Framework.RunOnFrameworkThread(dellow.ModelViewerWindow.TryBeginPose).ConfigureAwait(false))
            return [];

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

    private Task<IDalamudTextureWrap> Draw(ViewerModel model, Matrix4x4[] pose, ViewerBackground background)
    {
        var device = Svc.PluginInterface.UiBuilder.DeviceHandle;
        var settings = dellow.Configuration.Photo.Settings.GetValid() with { Blur = 0f };
        var area = PhotoSettings.FitFrame(new Vector2(PictureSize), settings.Frame);
        var size = (Width: (int)area.X, Height: (int)area.Y);
        try
        {
            var renderer = _renderer ??= new ModelRenderer(device);
            renderer.SetModel(model);
            renderer.SetPose(pose);
            renderer.SetBackground(background);
            renderer.BackgroundTurn = 0f;
            renderer.BackgroundBlur = 0f;
            Task<IDalamudTextureWrap>? photo = null;
            renderer.DrawPhoto(size.Width, size.Height, ModelViewerWindow.GetDefaultCamera(model.Character ?? model.Bounds, area), (picture, _) =>
            {
                if (!settings.IsNeutral)
                {
                    _effects ??= new PhotoEffects(device);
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
