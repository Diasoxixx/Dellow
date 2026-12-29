using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.GameView;

/// <summary>
/// Keeps the character of the game view alive for as long as someone looks at it. Everything that touches the game happens in
/// its own update, never while windows are drawn. Only for the main thread.
/// </summary>
internal sealed class GameViewSession : IDisposable
{
    // Without a window that asks for the picture, for example because it was collapsed or the UI is hidden.
    private const int MaximumUnusedFrames = 120;
    // The character is made twice, and each time can take as long as the scene and the dresser allow.
    private static readonly TimeSpan LoadingTimeout = TimeSpan.FromSeconds(60);
    // The game cleans up its own characters after entering or leaving a place.
    private static readonly TimeSpan PauseAfterChange = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan PauseAfterStop = TimeSpan.FromMilliseconds(250);
    private const int MaximumShots = 16;
    // Mistakes with memory often only show a moment later.
    private const int SafeFrames = 90;

    private readonly Configuration _configuration;
    private readonly GameViewScene _scene = new();
    private readonly GameViewDresser _dresser;
    private readonly GameViewFraming _framing = new();
    private readonly GameViewMotion _motion = new();
    private readonly List<GameViewShot> _shots = [];
    private readonly GameViewSettings _settings;
    private readonly CrashNote _note = new(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "StartingGameGraphics"));

    private bool _isUpdating;
    private bool _isWanted;
    private bool _isDisposed;
    private int _unusedFrames;
    private long _resumeAt;
    private bool _wasInGpose;

    // What is asked for.
    private SnapshotModelReader? _reader;
    private HashSet<ViewerPart> _hiddenParts = [];
    // Poses have to leave out what the body shape already does.
    private Task<(GameViewLook Look, BodyShape Shape)>? _look;
    private GameViewCamera _camera;
    private Vector2 _size;
    private ViewerMotionChoice? _animation;
    private PoseFile? _pose;
    private bool _isPaused;
    private bool _changesSettings;
    private bool _showsWeapon;
    private GameViewExpression? _expression;
    private GazeKind _gaze;
    private BodyShape _shape = BodyShape.None;

    // What the scene has.
    private bool _hasScene;
    private (byte Race, byte Gender) _body;
    private GameViewLook? _wornLook;
    private SnapshotModelReader? _wornReader;
    private SnapshotModelReader? _shownReader;
    private bool _isMotionNew;
    private long _loadingSince;
    private int _shownFrames;
    private int _shotNumber;
    // The character still has on what was shown before, while only parts of it change.
    private bool _showsLastLook;

    public GameViewSession(Configuration configuration, IIpcManager ipcManager)
    {
        _configuration = configuration;
        _dresser = new GameViewDresser(ipcManager);
        _settings = new GameViewSettings(configuration);
        if (!_note.TakeLeftover() && !configuration.ViewerIsStartingGameGraphics)
            return;

        PluginLog.Warning("[GameView] The game closed while it began to draw a look, so game graphics are turned off.");
        configuration.ViewerIsStartingGameGraphics = false;
        configuration.ViewerUsesGameGraphics = false;
        configuration.Photo.UsesGameGraphics = false;
        configuration.ViewerGameGraphicsFailed = true;
        configuration.SaveNow();
    }

    /// <summary> Why there is no picture and will not be one, or null. </summary>
    public string? Failure { get; private set; }

    /// <summary> What has to be over before there can be a picture, or null. </summary>
    public string? Obstacle { get; private set; }

    /// <summary> Whether the picture shows the look that was asked for last. Stays that way while only parts of it change. </summary>
    public bool HasPicture
        => _hasScene && Failure == null && _reader != null && _shownReader == _reader && (_dresser.IsDressed || _showsLastLook)
           && _scene is { HasPicture: true, Picture: not 0 };

    /// <summary> Whether nothing of it is left in the game. </summary>
    public bool IsIdle
        => !_hasScene;

    public GameViewPicture Picture
        => new(_scene.Picture, _scene.PictureEnd);

    /// <summary> See <see cref="GameViewScene.GetBuffers"/>. </summary>
    public GameViewPicture[] Buffers
        => _scene.GetBuffers();

    /// <summary> Which part of the view the picture shows. </summary>
    public GameViewFraming Framing
        => _framing;

    /// <summary> What the game was asked to show in its last updates, with the newest one at the end. </summary>
    public IReadOnlyList<GameViewShot> Shots
        => _shots;

    /// <summary> Shows a bright wall behind the character instead of nothing. </summary>
    public bool HasBrightWall
    {
        set => _scene.HasBrightWall = value;
    }

    public IEnumerable<string> Problems
    {
        get
        {
            if (!_hasScene)
                yield break;
            if (_dresser.Problem is { } look)
                yield return look;
            if (_motion.Problem is { } motion)
                yield return motion;
        }
    }

    /// <summary> Asks for a picture. Has to be called again in every frame. </summary>
    /// <param name="size"> The size of the picture in pixels. </param>
    /// <param name="changesSettings"> Whether settings of the game may change for that time, if the player wants that. </param>
    public void Show(SnapshotModelReader reader, IReadOnlySet<ViewerPart> hiddenParts, GameViewCamera camera, Vector2 size,
        bool changesSettings = true)
    {
        if (_isDisposed)
            return;

        (_camera, _size, _changesSettings) = (camera, size, changesSettings);
        if (_reader != reader || !_hiddenParts.SetEquals(hiddenParts))
        {
            // Another look can work where the last one did not.
            if (_reader != reader)
                Failure = null;
            _reader = reader;
            var hidden = _hiddenParts = [.. hiddenParts];
            _look = Task.Run(() =>
            {
                // Nothing else may use the reader at the same time.
                lock (reader)
                {
                    return (GameViewDresser.Read(reader, hidden), BodyShape.FromLook(reader.Files));
                }
            });
        }

        _isWanted = true;
        _unusedFrames = 0;
        Listen();
    }

    /// <summary> Keeps the character while the next look is loading. </summary>
    public void Hold()
        => _unusedFrames = 0;

    /// <summary> Tells the character what to do, also if it is not there yet. </summary>
    public void Move(ViewerMotionChoice? animation, PoseFile? pose, bool isPaused, bool showsWeapon)
    {
        if (_animation == animation && _pose == pose && _isPaused == isPaused && _showsWeapon == showsWeapon)
            return;

        (_animation, _pose, _isPaused, _showsWeapon) = (animation, pose, isPaused, showsWeapon);
        _isMotionNew = true;
    }

    /// <summary> What the face does. Without an expression, it is the one of the animation. </summary>
    /// <param name="gaze"> What of it looks at the camera. </param>
    public void SetFace(GameViewExpression? expression, GazeKind gaze)
    {
        _gaze = gaze;
        if (_expression == expression)
            return;

        _expression = expression;
        _isMotionNew = true;
    }

    public float Speed
    {
        get => _motion.Speed;
        set => _motion.Speed = value;
    }

    /// <summary> How long the animation is in seconds, or zero if it is not known. </summary>
    public float Duration
        => _hasScene ? _motion.Duration : 0f;

    public float Time
    {
        get => _motion.Time;
        set => _motion.Time = value;
    }

    /// <summary> Lets go of the character with the next update of the game. </summary>
    public void Release()
    {
        _isWanted = false;
        _reader = null;
        _look = null;
        Failure = null;
    }

    /// <summary> Tries again after a failure. </summary>
    public void Retry()
        => Release();

    public void Fail(string text, Exception? exception = null)
    {
        if (exception != null)
            PluginLog.Error($"[GameView] {text} {exception}");
        else
            PluginLog.Warning($"[GameView] {text}");
        Failure = text;
    }

    private void Listen()
    {
        if (_isUpdating)
            return;

        _isUpdating = true;
        _wasInGpose = PluginUtil.IsInGpose();
        Svc.Framework.Update += OnUpdate;
        Svc.ClientState.Logout += OnLogout;
    }

    private void StopListening()
    {
        if (!_isUpdating)
            return;

        _isUpdating = false;
        Svc.Framework.Update -= OnUpdate;
        Svc.ClientState.Logout -= OnLogout;
    }

    private void OnLogout(int type, int code)
        => End();

    private void OnUpdate(IFramework framework)
    {
        try
        {
            if (!_isWanted || ++_unusedFrames > MaximumUnusedFrames)
            {
                End();
                if (_isWanted)
                    Release();
                StopListening();
                return;
            }

            if (IsWaiting())
                return;

            if (Failure != null)
            {
                End();
                return;
            }

            Update();
        }
        catch (Exception ex)
        {
            Fail("Game graphics had an error.", ex);
            End();
        }
    }

    /// <summary> Lets go of the character while the game changes places, and for a moment after that. </summary>
    private bool IsWaiting()
    {
        var isInGpose = PluginUtil.IsInGpose();
        var hasChanged = isInGpose != _wasInGpose;
        _wasInGpose = isInGpose;
        var isBusy = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
                                                               || Svc.Condition[ConditionFlag.LoggingOut];
        Obstacle = !Svc.ClientState.IsLoggedIn ? "Log in with a character to use game graphics."
            : isBusy ? null
            // Goes on by itself once this is over, for example when a window of the game is closed.
            : GameViewScene.GetObstacle();
        if (hasChanged || isBusy || Obstacle != null)
        {
            End();
            Pause(PauseAfterChange);
        }

        return Environment.TickCount64 < _resumeAt;
    }

    private void Pause(TimeSpan time)
        => _resumeAt = Math.Max(_resumeAt, Environment.TickCount64 + (long)time.TotalMilliseconds);

    private void Update()
    {
        if (_look is { IsFaulted: true } failed)
        {
            Fail("Game graphics could not read this look.", failed.Exception?.InnerException);
            return;
        }

        // Taken over here, as a look that was asked for before can still be read after this one.
        var look = _look is { IsCompletedSuccessfully: true } ready ? ready.Result.Look : null;
        if (look != null)
            _shape = _look!.Result.Shape;
        if (!_hasScene)
        {
            if (look != null)
                Start(look);
            return;
        }

        // The game only builds a body once, so another one needs a new character.
        if (look != null && _body != (look.Race, look.Gender))
        {
            End();
            Pause(PauseAfterStop);
            return;
        }

        _settings.Update(_changesSettings && _configuration.ViewerTurnsOffSmoothing);
        _framing.SetView(_camera, _size);
        _scene.Update(_camera, _size, _framing.Lens);
        if (_scene.Problem is { } problem)
        {
            Fail(problem);
            return;
        }

        if (_shots.Count >= MaximumShots)
            _shots.RemoveAt(0);
        _shots.Add(new GameViewShot(++_shotNumber, _camera, _framing.Lens));

        // From here on, it is a new character that is not complete yet.
        _showsLastLook &= _scene.HasPicture;
        if (_scene.HasCharacter)
        {
            if (look != null && look != _wornLook && !Dress(look))
                return;

            _dresser.Update(_scene);
            if (_dresser.HasFailed)
            {
                Fail(_dresser.Problem ?? "The look could not be put on the character.");
                return;
            }

            // Timelines and bones of a character that is still being made are not complete yet.
            if (_scene.IsReady)
                UpdateMotion();
        }

        if (_wornLook != null && _wornLook == look && _dresser.IsDressed && _scene.HasPicture)
        {
            _shownReader = _wornReader;
            if (++_shownFrames == SafeFrames)
                SetGuard(false);
        }
        else if (_shownFrames == 0 && Environment.TickCount64 - _loadingSince > LoadingTimeout.TotalMilliseconds)
        {
            Fail("The game took too long to load this look.");
        }
    }

    private void Start(GameViewLook look)
    {
        SetGuard(true);
        BeginLoading();
        _body = (look.Race, look.Gender);
        _isMotionNew = true;
        _framing.Reset();
        _shots.Clear();
        // Also has to be cleaned up if it only worked halfway.
        _hasScene = true;
        if (!_scene.Start(look.Race, look.Gender))
            Fail(_scene.Problem ?? "The game has no free place for this picture.");
    }

    private bool Dress(GameViewLook look)
    {
        if (_wornReader == _reader && HasPicture && _dresser.Change(_scene, look))
        {
            _wornLook = look;
            return true;
        }

        SetGuard(true);
        _showsLastLook = HasPicture;
        BeginLoading();
        _wornLook = look;
        _wornReader = _reader;
        if (_dresser.Dress(_scene, look))
            return true;

        Fail(_dresser.Problem ?? "The look could not be put on the character.");
        return false;
    }

    private void BeginLoading()
    {
        _loadingSince = Environment.TickCount64;
        _shownFrames = 0;
    }

    private void UpdateMotion()
    {
        if (_isMotionNew)
        {
            _isMotionNew = false;
            _motion.ShowsWeapon = _showsWeapon;
            _motion.IsPaused = _isPaused;
            _motion.Play(_animation);
            _motion.SetPose(_pose);
            _motion.SetExpression(_expression);
        }

        _motion.Shape = _shape;
        _motion.Gaze = _scene.HasPicture ? new Gaze(_scene.CameraPosition, _gaze) : Gaze.Natural;
        _scene.HasWeaponDrawn = _showsWeapon;

        _motion.Update(_scene);
    }

    /// <summary> Gives everything back to the game and to the other plugins. Each step also happens if the one before fails. </summary>
    private void End()
    {
        if (!_hasScene)
            return;

        _hasScene = false;
        _wornLook = null;
        _wornReader = _shownReader = null;
        _showsLastLook = false;
        SetGuard(true);
        Try(() => _motion.Stop(_scene));
        Try(() => _dresser.Undress(_scene));
        Try(_scene.Stop);
        _settings.Update(false);
        SetGuard(false);
        return;

        static void Try(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[GameView] Could not clean up: {ex}");
            }
        }
    }

    /// <summary>
    /// A mistake with the characters of the game would take it down. This has to be on the disk before, so that the viewer does
    /// not do the same thing again as soon as it opens.
    /// </summary>
    private void SetGuard(bool isRisky)
    {
        if (isRisky)
            _note.Write();
        else
            _note.Remove();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        Release();
        if (!_hasScene && !_isUpdating)
        {
            DisposeParts();
            return;
        }

        // Plugins are not always unloaded on the main thread, but the characters of the game may only be changed there.
        if (Svc.Framework.IsInFrameworkUpdateThread)
        {
            DisposeParts();
            return;
        }

        try
        {
            if (!Svc.Framework.RunOnFrameworkThread(DisposeParts).Wait(TimeSpan.FromSeconds(5)))
                PluginLog.Warning("[GameView] The character could not be removed in time.");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[GameView] Could not clean up: {ex}");
        }
    }

    private void DisposeParts()
    {
        StopListening();
        End();
        _motion.Dispose();
        _dresser.Dispose();
        _scene.Dispose();
        _note.Dispose();
    }
}
