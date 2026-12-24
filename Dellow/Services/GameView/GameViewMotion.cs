using Dellow.Services.ModelViewer;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using NativeSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace Dellow.Services.GameView;

/// <summary> Moves the character of the game view. Only for the main thread. </summary>
internal sealed unsafe partial class GameViewMotion : IDisposable
{
    private const uint BodySlot = 0;
    private const uint SlotCount = 14;
    // The files of an animation take a moment to load.
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1.5);
    // By then, a face has changed completely, and it has not started to go back.
    private static readonly TimeSpan ExpressionDelay = TimeSpan.FromSeconds(1);
    // One that is stopped earlier would be stuck between two movements, or without any.
    private static readonly TimeSpan BlendDelay = TimeSpan.FromSeconds(1);
    private const int MaxRestarts = 3;
    // An animation that lasted this long was not stopped, but is over.
    private static readonly TimeSpan ShortestAnimation = TimeSpan.FromSeconds(0.4);

    /// <summary> The character that the settings below were given to. Never read without comparing it to the scene first. </summary>
    private (nint Character, nint Model) _shown;

    private GameTimeline? _timeline;
    private GameTimeline? _expression;
    private bool _needsStart;
    private bool _needsExpression;
    private bool _changedSpeed;
    private bool _changedMode;
    private int _restarts;
    private bool _hasFailed;
    private GameTimeline? _reported;
    // When the animation was seen for the first and the last time since it was started.
    private (DateTime First, DateTime Last)? _played;
    private DateTime _startedAt;
    private DateTime _expressionStartedAt;

    /// <summary> What does not work, or null. The character itself is still fine then. </summary>
    public string? Problem { get; private set; }

    /// <summary> Lets the character play an animation of the game, or stand as usual without one. </summary>
    public void Play(ViewerMotionChoice? choice)
    {
        Problem = null;
        _hasFailed = false;
        GameTimeline? timeline = null;
        if (choice is { } picked)
        {
            timeline = GameViewTimelines.FromGame().Find(picked.Path);
            if (timeline == null)
                Problem = $"The game cannot play '{picked.Name}' by itself.";
        }

        if (timeline == _timeline)
            return;

        _timeline = timeline;
        _restarts = 0;
        _needsStart = true;
        _requestedTime = _pausedTime = null;
    }

    /// <summary> Whether the game can play an animation file, which it cannot for some files of mods. </summary>
    public static bool CanPlay(string path)
        => GameViewTimelines.FromGame().Find(path) != null;

    public bool IsPaused { get; set; }
    public float Speed { get; set; } = 1f;

    /// <summary> Whether the weapon is held. The scene has to draw it, as this only knows about movements. </summary>
    public bool ShowsWeapon { get; set; }

    /// <summary> Where the character looks. The target is a place in the scene. </summary>
    public Gaze Gaze
    {
        get;
        set
        {
            if (field.Kind != value.Kind)
                _hasGazeFailed = false;
            field = value;
        }
    }

    /// <summary> Keeps an expression on the face, or lets go of it. </summary>
    public void SetExpression(GameViewExpression? expression)
    {
        if (expression?.Timeline == _expression)
            return;

        _expression = expression?.Timeline;
        _needsExpression = true;
    }

    /// <summary> Has to be called in every frame of the game while the picture is shown. </summary>
    public void Update(GameViewScene scene)
    {
        // Nothing is tried again until something else is picked, as it would fail in every frame.
        if (_hasFailed)
            return;

        try
        {
            if (_poseFile == null && _holdsPose)
            {
                _holdsPose = false;
                _needsStart = true;
            }

            if (_poseFile == null && !Looks)
                StopPosing();

            if (!TryGetModel(scene, out var character, out var model))
            {
                Forget();
                return;
            }

            if (_shown != ((nint)character, (nint)model))
            {
                // Before that, a movement could end without having been seen, for example on a face that is not there yet.
                if (model->HasModelInSlotLoaded != 0 || model->HasModelFilesInSlotLoaded != 0)
                {
                    Forget();
                    return;
                }

                // Another look makes the game build the character again, which then stands as usual.
                Forget();
                _shown = ((nint)character, (nint)model);
                _needsStart = _timeline != null;
                _needsExpression = _expression != null;
                _restarts = 0;
                _startedAt = DateTime.UtcNow;
                if (IsPaused)
                    _requestedTime = _pausedTime;
            }

            if (_poseFile == null)
                UpdateTimeline(character);
            UpdateExpression(character);
            UpdateSpeed(character);
            UpdateTime(model->Skeleton);
            UpdateGaze(character);
            UpdatePoseHook(scene);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Game view] The character could not be moved: {ex}");
            Problem = "The animation does not work with this version of the game.";
            _hasFailed = true;
            StopPosing();
        }
    }

    /// <summary> Lets go of the character. Has to be called before the scene is stopped. </summary>
    public void Stop(GameViewScene scene)
    {
        StopPosing();
        try
        {
            if (TryGetModel(scene, out var character, out var model) && _shown == ((nint)character, (nint)model))
            {
                character->Timeline.BaseOverride = 0;
                if (_changedMode)
                    character->SetMode(CharacterModes.Normal, 0);
                character->LookAt.BannerCameraFollowFlag = LookAtContainer.BannerCameraFollowFlags.None;
                if (_changedSpeed)
                    SetSpeed(character, 1f, 1f);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Game view] The character could not be reset: {ex}");
        }

        Forget();
    }

    public void Dispose()
    {
        StopPosing();
        Forget();
    }

    private void Forget()
    {
        _shown = default;
        _changedSpeed = _changedMode = false;
        _requestedTime = null;
        Duration = _time = 0f;
        _posing = null;
    }

    /// <summary> Only ever finds the character of the scene, and only once it is a complete human one. </summary>
    private static bool TryGetModel(GameViewScene scene, out NativeCharacter* character, out CharacterBase* model)
    {
        character = scene.GetCharacter();
        model = character == null ? null : (CharacterBase*)character->DrawObject;
        if (model == null || model->GetModelType() != CharacterBase.ModelType.Human
                          || character->Timeline.OwnerObject != character || character->LookAt.OwnerObject != character)
            return false;

        var skeleton = model->Skeleton;
        return skeleton != null && skeleton->Owner == model && skeleton->PartialSkeletons != null
               && skeleton->PartialSkeletonCount is > 0 and <= MaxParts;
    }

    private void UpdateTimeline(NativeCharacter* character)
    {
        ref var timelines = ref character->Timeline;
        if (_needsStart)
        {
            _needsStart = false;
            _startedAt = DateTime.UtcNow;
            _played = null;
            // Without this, the game goes back to standing by itself.
            timelines.BaseOverride = _timeline is { Slot: (byte)BodySlot, IsLoop: true } loop ? loop.Id : (ushort)0;
            if (_timeline == null && _changedMode)
            {
                character->SetMode(CharacterModes.Normal, 0);
                _changedMode = false;
            }

            if ((_timeline ?? GameViewTimelines.FromGame().Idle) is { } next)
                timelines.TimelineSequencer.PlayTimeline(next.Id, null);
            return;
        }

        if (_timeline is not { } wanted)
            return;

        var now = DateTime.UtcNow;
        // Some play in another part of the character than the one that the game has for them.
        if (IsPlaying(ref timelines, wanted.Id))
        {
            if (_reported != wanted)
                PluginLog.Information($"[Game view] Playing '{wanted.Key}' ({wanted.Id}, slot {wanted.Slot}, loop {wanted.IsLoop}) after {_restarts} restarts.");
            _reported = wanted;
            _played = (_played?.First ?? now, now);
            if (now - _played.Value.First > RestartDelay)
                _restarts = 0;
            return;
        }

        if (IsPaused)
            return;

        // Most emotes end by themselves. They start again, like all animations of the viewer.
        if (_played is { } played && played.Last - played.First >= ShortestAnimation && !wanted.IsLoop)
        {
            Restart(ref timelines, wanted);
            return;
        }

        if (now - _startedAt < RestartDelay)
            return;

        if (_restarts >= MaxRestarts)
        {
            if (Problem == null)
                PluginLog.Information($"[Game view] The game stopped '{wanted.Key}' ({wanted.Id}, slot {wanted.Slot}, loop {wanted.IsLoop}). "
                                      + $"It was {(_played == null ? "never" : "once")} seen, and the slots have {GetSlots(ref timelines)}.");
            Problem ??= "The game stopped this animation.";
            return;
        }

        // The game only keeps to it in this mode, if it did not do so by itself.
        ++_restarts;
        if (wanted.IsLoop)
        {
            character->SetMode(CharacterModes.AnimLock, 0);
            _changedMode = true;
            timelines.BaseOverride = wanted.Slot == BodySlot ? wanted.Id : (ushort)0;
        }

        Restart(ref timelines, wanted);
    }

    private void Restart(ref TimelineContainer timelines, GameTimeline timeline)
    {
        timelines.TimelineSequencer.PlayTimeline(timeline.Id, null);
        _startedAt = DateTime.UtcNow;
        _played = null;
    }

    private static bool IsPlaying(ref TimelineContainer timelines, ushort id)
    {
        for (var slot = 0u; slot < SlotCount; ++slot)
            if (timelines.TimelineSequencer.GetSlotTimeline(slot) == id)
                return true;
        return false;
    }

    private static string GetSlots(ref TimelineContainer timelines)
    {
        var slots = new List<ushort>();
        for (var slot = 0u; slot < SlotCount; ++slot)
            slots.Add(timelines.TimelineSequencer.GetSlotTimeline(slot));
        return string.Join(" ", slots);
    }

    private void UpdateExpression(NativeCharacter* character)
    {
        if (!_needsExpression)
            return;

        _needsExpression = false;
        ref var sequencer = ref character->Timeline.TimelineSequencer;
        // Has to run again for the face to change.
        sequencer.SetSlotSpeed(GameViewTimelines.FaceSlot, 1f);
        if (_expression is { } expression)
            sequencer.PlayTimeline(expression.Id, null);
        else
            sequencer.SetSlotTimeline(GameViewTimelines.FaceSlot, 0);
        _expressionStartedAt = DateTime.UtcNow;
        _changedSpeed = true;
    }

    private void UpdateSpeed(NativeCharacter* character)
    {
        var body = (IsPaused || _poseFile != null) && !IsBlending ? 0f : Math.Clamp(float.IsFinite(Speed) ? Speed : 1f, 0f, 5f);
        // A face without a pose goes on blinking.
        var face = _poseFile != null && !IsPaused ? 1f : body;
        if (_expression != null)
            face = DateTime.UtcNow - _expressionStartedAt < ExpressionDelay ? 1f : 0f;
        if (body == 1f && face == 1f && !_changedSpeed)
            return;

        // Every new movement starts with the usual speed again.
        SetSpeed(character, body, face);
        _changedSpeed = body != 1f || face != 1f;
    }

    private bool IsBlending
        => DateTime.UtcNow - _startedAt < BlendDelay;

    private static void SetSpeed(NativeCharacter* character, float body, float face)
    {
        ref var sequencer = ref character->Timeline.TimelineSequencer;
        for (var slot = 0u; slot < SlotCount; ++slot)
            if (sequencer.GetSchedulerTimeline(slot) != null)
                sequencer.SetSlotSpeed(slot, slot == GameViewTimelines.FaceSlot ? face : body);
    }

    /// <summary>
    /// Tells the game to do what it does for portraits, which also moves the lids. The bones are turned after that as well, as
    /// the game does not have to listen for a character like this one.
    /// </summary>
    private void UpdateGaze(NativeCharacter* character)
    {
        ref var look = ref character->LookAt;
        if (Looks)
        {
            look.CameraVector = Gaze.Target;
            look.BannerCameraFollowFlag = Gaze.Kind switch
            {
                GazeKind.Head => LookAtContainer.BannerCameraFollowFlags.Head,
                GazeKind.Eyes => LookAtContainer.BannerCameraFollowFlags.Eyes,
                _ => LookAtContainer.BannerCameraFollowFlags.Head | LookAtContainer.BannerCameraFollowFlags.Eyes
            };
        }
        else if (look.BannerCameraFollowFlag != LookAtContainer.BannerCameraFollowFlags.None)
        {
            look.BannerCameraFollowFlag = LookAtContainer.BannerCameraFollowFlags.None;
        }
    }
}

/// <summary> An animation of the game. The path is the one that the viewer uses. </summary>
internal readonly record struct ViewerMotionChoice(string Name, string Path);
