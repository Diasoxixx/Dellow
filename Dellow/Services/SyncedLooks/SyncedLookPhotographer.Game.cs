using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.GameView;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;

namespace Dellow.Services.SyncedLooks;

/// <summary> Lets the game draw the character for the photos, like the game graphics of the 3D viewer. </summary>
internal sealed partial class SyncedLookPhotographer
{
    // The game loads sharper textures a bit after the character is there.
    private const long GameLoadMs = 1_500;
    // The character needs some frames until it is seen from the next side.
    private const long GameTurnMs = 500;
    // Something is good enough after this time, even if the picture is not cut out perfectly.
    private const long LongestGameTurnMs = 4_000;
    private const long LongestGameMs = 60_000;
    // Many looks can wait for their photos, and not every one of them should wait that long.
    private const long LongestObstacleMs = 10_000;
    private const long LongestWaitForViewerMs = 120_000;
    private const int GameTries = 3;
    private const int GameReleaseTries = 40;
    // It breathes and moves its hair, and stands a bit different from the pose that the view was measured with.
    private const float GameDistance = 1.05f;

    private static readonly HashSet<ViewerPart> GameHiddenParts = [ViewerPart.Weapons];

    private enum GameResult
    {
        Done,

        /// <summary> The 3D viewer needs the character of the game now. </summary>
        Interrupted,
        Failed
    }

    /// <summary> The photos that the game draws right now. </summary>
    private sealed class GamePhotos(LoadedLook look, PhotoView view, int first)
    {
        public LoadedLook Look { get; } = look;
        public PhotoView View { get; } = view;
        public int Side { get; set; } = first;
        public List<Task<IDalamudTextureWrap>> Pictures { get; } = [];
        public TaskCompletionSource<GameResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long StartedAt { get; } = Environment.TickCount64;

        /// <summary> Since when something in the game is in the way, such as a loading screen. </summary>
        public long? BlockedSince { get; set; }

        /// <summary> Since when the character can be seen. </summary>
        public long? ReadySince { get; set; }

        /// <summary> Since when it is seen from this side. Until then, it still moves. </summary>
        public long? TurnedAt { get; set; }

        public int DrawnSide { get; set; } = -1;
    }

    // Only for the main thread.
    private GamePhotos? _gamePhotos;
    private GameViewComposer? _gameComposer;

    /// <summary> Whether the photos should look the same as in the game. </summary>
    private bool WantsGameGraphics
        => dellow.Configuration.Photo.UsesGameGraphics;

    /// <summary> Tries to let the game draw the photos. </summary>
    /// <returns> Null if that is not possible right now, so that Dellow has to draw them. </returns>
    private async Task<List<Task<IDalamudTextureWrap>>?> DrawWithGameAsync(LoadedLook look, PhotoView view, int first)
    {
        // Also turns the option off if the game closed the last time.
        if (!WantsGameGraphics || !await RunWhileDrawingAsync(CanStartGame).ConfigureAwait(false))
            return null;

        for (var tries = 0; tries < GameTries; ++tries)
        {
            var waitsUntil = Environment.TickCount64 + LongestWaitForViewerMs;
            // There is only one character for both.
            while (await RunWhileDrawingAsync(() => dellow.ModelViewerWindow.IsShown).ConfigureAwait(false))
            {
                if (Environment.TickCount64 > waitsUntil)
                    return null;
                await Task.Delay(PauseMs).ConfigureAwait(false);
            }

            await WaitForPeaceAsync().ConfigureAwait(false);
            var photos = await RunWhileDrawingAsync(() => _gamePhotos = new GamePhotos(look, view, first)).ConfigureAwait(false);
            var result = await photos.Result.Task.ConfigureAwait(false);
            if (result != GameResult.Interrupted)
                await WaitForReleaseAsync().ConfigureAwait(false);
            if (result == GameResult.Done)
                return photos.Pictures;

            foreach (var picture in photos.Pictures)
                SnapshotPreviewService.Discard(picture);
            ThrowIfDisposed();
            if (result == GameResult.Failed)
                return null;
        }

        return null;
    }

    private bool CanStartGame()
    {
        try
        {
            return dellow.ModelViewerWindow.GameView != null && WantsGameGraphics;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"The game cannot draw photos: {ex}");
            return false;
        }
    }

    /// <summary> The game may still use the files of the look until then. </summary>
    private async Task WaitForReleaseAsync()
    {
        for (var tries = 0; tries < GameReleaseTries; ++tries)
        {
            if (await Svc.Framework.RunOnFrameworkThread(() => dellow.ModelViewerWindow.GameView.IsIdle).ConfigureAwait(false))
                return;
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    /// <summary> Has to be called in every frame, after all windows. </summary>
    public void Update()
    {
        if (_gamePhotos is not { } photos)
            return;

        try
        {
            if (dellow.ModelViewerWindow.IsShown)
                Finish(photos, GameResult.Interrupted);
            else if (Environment.TickCount64 - photos.StartedAt > LongestGameMs)
                Fail(photos, dellow.ModelViewerWindow.GameView.Obstacle ?? "It took too long.");
            else
                Update(photos);
        }
        catch (Exception ex)
        {
            Fail(photos, ex.ToString());
        }
    }

    private void Update(GamePhotos photos)
    {
        var game = dellow.ModelViewerWindow.GameView;
        var settings = dellow.Configuration.Photo.Settings.GetValid() with { Blur = 0f };
        var size = GetSize(settings, PictureSize);
        var camera = photos.Look.Framing.GetCamera(photos.View, (float)size.Width / size.Height, photos.Side);
        camera = camera with { Position = camera.Target + (camera.Position - camera.Target) * GameDistance };
        var gameCamera = new GameViewCamera(camera.Target, photos.View.GetTurn(photos.Side), photos.View.Tilt,
            Vector3.Distance(camera.Position, camera.Target), ModelRenderer.FieldOfView);

        // Every side should show the same moment.
        game.Move(null, null, photos.TurnedAt != null, false);
        game.SetFace(null, GazeKind.Natural);
        game.Speed = 1f;
        game.Show(photos.Look.Reader, GameHiddenParts, gameCamera, new Vector2(size.Width, size.Height), false);
        if (game.Failure is { } failure)
        {
            Fail(photos, failure);
            return;
        }

        var now = Environment.TickCount64;
        photos.BlockedSince = game.Obstacle == null ? null : photos.BlockedSince ?? now;
        if (now - photos.BlockedSince > LongestObstacleMs)
        {
            Fail(photos, game.Obstacle!);
            return;
        }

        if (!game.HasPicture)
        {
            photos.ReadySince = null;
            return;
        }

        var renderer = _renderer ?? throw new InvalidOperationException("There is nothing to draw.");
        renderer.ShowsModel = false;
        if (photos.DrawnSide != photos.Side)
        {
            renderer.Draw(size.Width, size.Height, camera);
            photos.DrawnSide = photos.Side;
        }

        _gameComposer ??= new GameViewComposer(Svc.PluginInterface.UiBuilder.DeviceHandle);
        _gameComposer.Compose(game, size, renderer.Picture, gameCamera, camera.Brightness);
        photos.ReadySince ??= now;
        if (photos.TurnedAt == null)
        {
            if (now - photos.ReadySince >= GameLoadMs)
                photos.TurnedAt = now;
            return;
        }

        var turned = now - photos.TurnedAt.Value;
        var isClean = !game.Framing.IsChanging && _gameComposer is { HasBrightWall: false, Cutout: { Kind: not GameViewCutoutKind.None } };
        if (turned < GameTurnMs || (!isClean && (turned < LongestGameTurnMs || _gameComposer.HasBrightWall)))
            return;

        renderer.DrawPhoto(size.Width, size.Height, camera, (background, _) =>
        {
            var picture = _gameComposer.Compose(game, size, background, camera.Brightness);
            photos.Pictures.Add(CopyWithEffects(picture, size, settings));
            _gameComposer.ForgetPicture();
        });
        // Its pictures are used up.
        photos.DrawnSide = -1;
        photos.TurnedAt = now;
        if (++photos.Side >= photos.View.SideCount)
            Finish(photos, GameResult.Done);
    }

    private void Fail(GamePhotos photos, string problem)
    {
        PluginLog.Warning($"The game could not draw a photo, so Dellow draws it: {problem}");
        Finish(photos, GameResult.Failed);
    }

    private void Finish(GamePhotos photos, GameResult result)
    {
        _gamePhotos = null;
        if (_renderer != null)
            _renderer.ShowsModel = true;
        _gameComposer?.Dispose();
        _gameComposer = null;
        var game = dellow.ModelViewerWindow.GameView;
        game.HasBrightWall = false;
        // The viewer has it already.
        if (result != GameResult.Interrupted)
            game.Release();
        photos.Result.TrySetResult(result);
    }
}
