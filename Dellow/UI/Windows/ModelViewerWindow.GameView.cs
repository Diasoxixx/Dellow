using Dellow.Services.GameView;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

/// <summary> Lets the game itself draw the character. The model of Dellow stays loaded, and is shown where that does not work. </summary>
public sealed partial class ModelViewerWindow
{
    private GameViewSession? _gameView;
    private GameViewComposer? _gameComposer;
    private GameViewCamera _gameCamera;
    // Whether the last picture was one of the game.
    private bool _showsGamePicture;
    // The game makes a new character for another outfit. It is not ready while it changes, and does not hold its pose.
    private long? _gamePictureHeldSince;
    private const long LongestHold = 10_000;
    // What is in the window: from the renderer, or put together with the picture of the game.
    private readonly ShownPicture _shownPicture = new();

    // The pose file that the character of the game holds.
    private string? _gamePosePath;
    private Task<PoseFile>? _gamePose;
    private (string? Path, bool CanPlay) _checkedAnimation;

    // These stay when another look is selected.
    private IReadOnlyList<GameViewExpression>? _expressions;
    private GameViewExpression? _expression;

    private int _lastShownFrame = -1;

    /// <summary> Whether someone looks at the viewer. Then, nothing else can use the character of the game. </summary>
    internal bool IsShown
        => _lastShownFrame >= ImGui.GetFrameCount() - 1;

    private bool WantsGameGraphics
        => _dellow.Configuration.ViewerUsesGameGraphics;

    // Also finds out whether the game went down the last time, so it has to be there before anything asks for game graphics.
    internal GameViewSession GameView
        => _gameView ??= new GameViewSession(_dellow.Configuration, _dellow.IpcManager);

    /// <summary> Two buttons, one of which is always chosen. </summary>
    private void DrawGraphicsSwitch()
    {
        _ = GameView;
        var isGame = WantsGameGraphics;
        var size = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0f);
        if (AlbumUi.Button("Game graphics", FontAwesomeIcon.Gamepad, "The game draws the character, so it looks the same as in the game.",
                size, isGame ? AlbumButton.Primary : AlbumButton.Normal) && !isGame)
            SetGameGraphics(true);
        ImGui.SameLine();
        if (AlbumUi.Button("Dellow graphics", FontAwesomeIcon.Cube, "Dellow draws the character. It is close to the game, but not the same.",
                size, isGame ? AlbumButton.Normal : AlbumButton.Primary) && isGame)
            SetGameGraphics(false);
        if (!isGame)
            return;

        var configuration = _dellow.Configuration;
        var isSharp = configuration.ViewerTurnsOffSmoothing;
        if (ImGui.Checkbox("No anti-aliasing or depth of field", ref isSharp))
        {
            configuration.ViewerTurnsOffSmoothing = isSharp;
            configuration.Save();
        }

        Im.Tooltip.OnHover("Turns both off in the settings of the game while it draws a character here, and back on after that.\n"
                           + "The rest of the game changes for that time, too.");
    }

    private void SetGameGraphics(bool isOn)
    {
        var configuration = _dellow.Configuration;
        configuration.ViewerUsesGameGraphics = isOn;
        configuration.ViewerGameGraphicsFailed = false;
        configuration.Save();
        ReleaseGameView();
    }

    /// <summary> Why Dellow draws this itself, although the game could draw other things. </summary>
    private string? GetOwnGraphicsReason()
        => !_showsCharacter ? "Single pieces are shown with Dellow graphics."
            : ShownClippingFix != null ? "Fixed gear is shown with Dellow graphics."
            : IsPlacingStamp ? "Pictures are placed with Dellow graphics."
            : !CanGamePlayAnimation() ? "This animation only works with Dellow graphics."
            : null;

    /// <summary> Some files of mods are not known to the game as an animation. </summary>
    private bool CanGamePlayAnimation()
    {
        if (_pose == null || _animation is not { } animation)
            return true;
        if (_checkedAnimation.Path != animation.PapPath)
            _checkedAnimation = (animation.PapPath, GameViewMotion.CanPlay(animation.PapPath));
        return _checkedAnimation.CanPlay;
    }

    private bool IsLoadingGameView
        => WantsGameGraphics && _bounds != null && !_showsGamePicture && GetOwnGraphicsReason() == null
           && GameView is { Failure: null, Obstacle: null };

    /// <summary> Says why it does not look like the game. </summary>
    private void DrawGraphicsNote()
    {
        if (_isLoading || _error != null || _bounds == null)
            return;

        var failure = WantsGameGraphics ? GameView.Failure : null;
        var note = WantsGameGraphics
            ? GetOwnGraphicsReason() ?? failure ?? GameView.Obstacle
            : _dellow.Configuration.ViewerGameGraphicsFailed
                ? "Game graphics are off, because the game closed while using them."
                : null;
        if (note == null)
            return;

        var canRetry = failure != null && GetOwnGraphicsReason() == null;
        const string retryText = "Try again";
        var retryWidth = canRetry ? AlbumUi.GetButtonWidth(retryText, null) + ImGui.GetStyle().ItemSpacing.X : 0f;
        if (canRetry)
            ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(AlbumUi.Shorten(note, ImGui.GetContentRegionAvail().X - retryWidth));
        Im.Tooltip.OnHover(WantsGameGraphics
            ? $"{note}\nDellow graphics are used for now."
            : $"{note}\nChoose \"Game graphics\" to try again.");
        if (!canRetry)
            return;

        ImGui.SameLine();
        if (AlbumUi.Button(retryText, null))
            GameView.Retry();
    }

    private IEnumerable<string> GetGameViewProblems()
    {
        if (!_showsGamePicture || _gameView is not { } gameView)
            yield break;

        foreach (var problem in gameView.Problems)
            yield return $"Game graphics: {problem}";
        if (_gameComposer is { Cutout.Kind: GameViewCutoutKind.None })
            yield return "Game graphics: The background cannot be changed.";
        if (_gameComposer is { IsDisturbed: true })
            yield return "Game graphics: Another window shows a character, too. Close it if the picture flickers.";
        if (_gamePose is { IsFaulted: true })
            yield return "Game graphics: The pose file could not be read.";
    }

    /// <summary> Asks the game for a picture of what the window shows. </summary>
    /// <returns> Whether there is one now. </returns>
    private bool UpdateGameView(Vector2 area, (int Width, int Height) size)
    {
        if (!WantsGameGraphics || !_showsCharacter)
        {
            ReleaseGameView();
            return false;
        }

        // The character stays, so that the fixed gear can be compared with the old one without waiting.
        if (_reader is not { } reader || GetOwnGraphicsReason() != null)
        {
            GameView.Hold();
            return false;
        }

        UpdateGameMotion();
        GameView.Show(reader, _hiddenParts, _gameCamera = new GameViewCamera(_target, _yaw, _pitch, GetDistance(area), ModelRenderer.FieldOfView),
            new Vector2(size.Width, size.Height));
        if (!GameView.HasPicture)
            return false;

        // The wall of the game would be seen before it is known how to cut out the character.
        try
        {
            _gameComposer ??= new GameViewComposer(Svc.PluginInterface.UiBuilder.DeviceHandle);
            _gameComposer.Update(GameView, _gameCamera);
            return _gameComposer.IsPrepared;
        }
        catch (Exception ex)
        {
            GameView.Fail("The picture of the game could not be shown.", ex);
            return false;
        }
    }

    /// <summary>
    /// Whether to keep the last picture of the game until it has the next outfit. Otherwise the character would jump between
    /// both graphics, which are never at the same point of a movement.
    /// </summary>
    private bool HoldsGamePicture(bool showedGame)
    {
        var now = Environment.TickCount64;
        if (_showsGamePicture || !IsLoadingGameView || _shownPicture.View == 0 || (!showedGame && _gamePictureHeldSince == null))
        {
            _gamePictureHeldSince = null;
            return false;
        }

        _gamePictureHeldSince ??= now;
        // Stays there after that time, so that it does not start again.
        return now - _gamePictureHeldSince < LongestHold;
    }

    /// <summary> The same animation, pose and weapons as the ones that were chosen for the model. </summary>
    private void UpdateGameMotion()
    {
        // The new look still has to find out what it can do. Until then, the character goes on.
        if (_animator is not { } animator)
            return;

        var path = _pose?.FilePath;
        if (_gamePosePath != path)
        {
            _gamePosePath = path;
            _gamePose = path == null ? null : Task.Run(() => PoseFile.Load(path));
        }

        // Without a choice, the character stands the way it does in the game.
        ViewerMotionChoice? animation = _pose != null && _animation is { } entry ? new ViewerMotionChoice(entry.Name, entry.PapPath) : null;
        GameView.Move(animation, _gamePose is { IsCompletedSuccessfully: true } pose ? pose.Result : null,
            animator is { IsPlaying: false, Duration: > 0f }, _weaponPlace == WeaponPlace.InHands && !_hiddenParts.Contains(ViewerPart.Weapons));
        GameView.SetFace(_expression, _gaze);
        GameView.Speed = _speed;
    }

    /// <summary> What only the game can do with the face. </summary>
    private void DrawFaceSettings()
    {
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("Expression", _expression?.Name ?? "Natural"))
        {
            if (combo)
            {
                if (ImGui.Selectable("Natural", _expression == null))
                    _expression = null;
                _expressions ??= GameViewTimelines.ReadExpressions();
                foreach (var (index, expression) in _expressions.Index())
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(expression.Name, _expression == expression))
                        _expression = expression;
                }
            }
        }
    }

    /// <summary> Puts the picture of the game in front of the background. </summary>
    private nint DrawGamePicture((int Width, int Height) size, nint background, in ViewerCamera camera)
    {
        var picture = _gameComposer!.Compose(size, background, _brightness);
        // The game does not draw effects here.
        _renderer?.DrawEffectsOver(picture, size.Width, size.Height, camera);
        return picture;
    }

    private string GetGraphicsReport()
        => !WantsGameGraphics ? "Dellow"
            : _showsGamePicture ? "game"
            : $"Dellow, because: {GetOwnGraphicsReason() ?? _gameView?.Failure ?? _gameView?.Obstacle ?? "the game is still loading"}";

    private void ReleaseGameView()
    {
        _gameView?.Release();
        _showsGamePicture = false;
        _gamePictureHeldSince = null;
    }

    /// <summary> Also frees the graphics card. </summary>
    private void ForgetGameView()
    {
        ReleaseGameView();
        _shownPicture.Set(0);
        _wantsPhoto = false;
        _gamePosePath = null;
        _gamePose = null;
        _gameComposer?.Dispose();
        _gameComposer = null;
        ForgetPhotoEffects();
    }
}
