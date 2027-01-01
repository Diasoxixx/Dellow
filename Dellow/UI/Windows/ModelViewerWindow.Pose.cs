using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

public sealed partial class ModelViewerWindow
{
    private const string PoseSettingsPopupId = "Pose settings##ModelViewer";
    private const string HeadBone = "j_kao";
    private const string RestPoseName = "Simple pose";
    // A bit less than 1/60, so that a game that runs at 60 frames per second does not skip every other one.
    private const float MinimumStep = 1f / 70f;
    // After the window was collapsed or the game was stuck, the animation goes on where it was.
    private const float MaximumStep = 0.1f;

    // All other groups come after these.
    private static readonly string[] AnimationGroups = [AnimationCatalog.PoseGroup, AnimationCatalog.SnapshotGroup];

    /// <summary> What was picked. With neither of them, the character stands still. </summary>
    private sealed record PoseChoice(AnimationEntry? Animation, string? FilePath);

    // These stay when another snapshot is selected. Until something is picked, the character stands as usual.
    private PoseChoice? _pose;
    private bool _usesBodyShape = true;
    private WeaponPlace _weaponPlace = WeaponPlace.Carried;
    private float _speed = 1f;
    private GazeKind _gaze;
    private string? _poseFolder;
    // Where a paused animation was, for the same one on the next snapshot.
    private float? _pausedTime;

    // Only for the current reader.
    private CharacterAnimator? _animator;
    private bool _isOpeningAnimator;
    private AnimationEntry[] _animations = [];
    private AnimationEntry? _animation;
    private string? _poseError;
    private string _animationFilter = string.Empty;

    // Poses are read one after another. A higher number means that the ones before it are not needed anymore.
    private volatile int _poseVersion;
    private Task _poseTask = Task.CompletedTask;
    private int _unfinishedPoses;
    private readonly CrashNote _poseNote = new(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "ReadingPose"));
    private bool _hasCheckedLastStart;

    private IReadOnlyList<string> _bones = [];
    private IReadOnlyList<ViewerWeapon> _weapons = [];
    private ViewerBounds? _posedFace;
    private bool _needsPose;
    private float _step;

    /// <summary> Whether the character is in the pose of its models, because nothing may start by itself. </summary>
    private bool StandsStill
        => _pose == null && !_dellow.Configuration.ViewerStartsWithAnimation;

    private void DrawPoseRow()
    {
        using var id = ImRaii.PushId("Pose");
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttons = (ImGui.GetFrameHeight() + spacing) * 5f;
        var width = Math.Max(ImGui.GetContentRegionAvail().X - buttons - spacing, 2f);

        ImGui.SetNextItemWidth(width * 0.55f);
        DrawAnimationCombo();

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.FolderOpen, "Open a pose file (.pose), for example from Anamnesis or Brio",
                disabled: _animator == null))
            OpenPoseFile();

        ImGui.SameLine();
        DrawPoseExportButton();

        var animator = _animator;
        var duration = animator?.Duration ?? 0f;
        var canPlay = duration > 0f;
        var isPlaying = canPlay && animator!.IsPlaying;
        ImGui.SameLine();
        if (UiHelpers.IconButton(isPlaying ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play, isPlaying ? "Pause" : "Play",
                disabled: !canPlay) && canPlay)
            animator!.IsPlaying = !isPlaying;

        ImGui.SameLine();
        // The game keeps its own time.
        if (_showsGamePicture)
            duration = GameView.Duration;
        var canMove = canPlay && duration > 0f;
        using (ImRaii.Disabled(!canMove))
        {
            ImGui.SetNextItemWidth(width * 0.45f);
            var time = canMove ? Math.Clamp(_showsGamePicture ? GameView.Time : animator!.Time, 0f, duration) : 0f;
            if (ImGui.SliderFloat("##Time", ref time, 0f, canMove ? duration : 1f, canMove ? $"%.1f / {duration:F1} s" : "Still",
                    ImGuiSliderFlags.AlwaysClamp) && canMove)
            {
                // Otherwise the picture would run away from the mouse.
                animator!.IsPlaying = false;
                animator.Time = Math.Min(time, animator.Duration);
                if (_showsGamePicture)
                    GameView.Time = time;
                _needsPose = true;
            }
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Eye, _gaze == GazeKind.Natural
                    ? "Head and eyes follow the camera, like \"Track Camera\" in group pose"
                    : "Stop looking at the camera", _gaze == GazeKind.Natural ? AlbumButton.Normal : AlbumButton.Primary))
            _gaze = _gaze == GazeKind.Natural ? GazeKind.HeadAndEyes : GazeKind.Natural;

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Cog, "Speed, looking at the camera, body shape, effects and weapons"))
            ImGui.OpenPopup(PoseSettingsPopupId);
        DrawPoseSettings();
    }

    private void DrawPoseSettings()
    {
        using var popup = ImRaii.Popup(PoseSettingsPopupId);
        if (!popup)
            return;

        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderFloat("Speed", ref _speed, 0.1f, 2f, "%.1fx", ImGuiSliderFlags.AlwaysClamp))
            ApplyPoseSettings();

        DrawGazeCombo();
        if (_showsGamePicture)
            DrawFaceSettings();

        // The game always uses it.
        using (ImRaii.Disabled(_showsGamePicture))
        {
            if (ImGui.Checkbox("Body shape", ref _usesBodyShape))
                ApplyPoseSettings();
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, _showsGamePicture
                ? "Always on with game graphics."
                : "Uses the height, the bust size and the Customize+ profile of the look.");
        }

        DrawEffectSettings();

        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("Weapons", _hiddenParts.Contains(ViewerPart.Weapons) ? "Hidden" : GetName(_weaponPlace)))
        {
            if (!combo)
                return;

            if (ImGui.Selectable("Hidden", _hiddenParts.Contains(ViewerPart.Weapons)) && _hiddenParts.Add(ViewerPart.Weapons))
                _partsChanged = true;
            foreach (var place in Enum.GetValues<WeaponPlace>())
            {
                if (!ImGui.Selectable(GetName(place), !_hiddenParts.Contains(ViewerPart.Weapons) && place == _weaponPlace))
                    continue;

                _weaponPlace = place;
                if (_hiddenParts.Remove(ViewerPart.Weapons))
                    _partsChanged = true;
                if (_shownModel is { } model)
                    _bounds = GetBounds(model);
                ApplyPoseSettings();
            }
        }
    }

    private void DrawEffectSettings()
    {
        var showsEffects = _dellow.Configuration.ViewerShowsEffects;
        if (ImGui.Checkbox("Effects", ref showsEffects))
        {
            _dellow.Configuration.ViewerShowsEffects = showsEffects;
            _dellow.Configuration.Save();
            ApplyPoseSettings();
        }

        Im.Tooltip.OnHover("Shows the lights, sparks and props of emotes and dances.\nWith game graphics, Dellow adds them to the picture of the game.");
        if (_animator is not { } animator || GetEffectNote(animator) is not { Length: > 0 } note)
            return;

        ImGui.SameLine();
        ImGui.TextDisabled(note);
        Im.Tooltip.OnHover("What this animation has. Effects on the person that an emote is for are not shown.");
    }

    private static string GetEffectNote(CharacterAnimator animator)
    {
        (int Count, string Name)[] counts =
            [(animator.EffectCount, "shown"), (animator.TargetEffectCount, "on someone else"), (animator.MissingEffectCount, "missing")];
        return string.Join(", ", counts.Where(count => count.Count > 0).Select(count => $"{count.Count} {count.Name}"));
    }

    private void DrawGazeCombo()
    {
        ImGui.SetNextItemWidth(160f * ImGuiHelpers.GlobalScale);
        using var combo = ImRaii.Combo("Look at the camera", GetName(_gaze));
        if (!combo)
            return;

        foreach (var kind in Enum.GetValues<GazeKind>())
            if (ImGui.Selectable(GetName(kind), kind == _gaze))
                _gaze = kind;
    }

    private static string GetName(GazeKind kind)
        => kind switch
        {
            GazeKind.HeadAndEyes => "Head and eyes",
            GazeKind.Head => "Only the head",
            GazeKind.Eyes => "Only the eyes",
            _ => "Off"
        };

    private static string GetName(WeaponPlace place)
        => place switch
        {
            WeaponPlace.Carried => "Put away",
            WeaponPlace.InHands => "In the hands",
            _ => "Next to the character"
        };

    private void ApplyPoseSettings()
    {
        if (_animator is not { } animator)
            return;

        animator.Speed = _speed;
        animator.UsesBodyShape = _usesBodyShape;
        animator.WeaponPlace = _weaponPlace;
        animator.ShowsEffects = _dellow.Configuration.ViewerShowsEffects;
        _needsPose = true;
    }

    private void DrawAnimationCombo()
    {
        var name = _animator != null ? _animator.PoseName ?? RestPoseName
            : _isOpeningAnimator || _isLoading ? "Looking for animations..." : RestPoseName;
        using var disabled = ImRaii.Disabled(_animator == null);
        using var combo = ImRaii.Combo("##Animation", name, ImGuiComboFlags.HeightLargest);
        if (!combo || _animator == null)
            return;

        if (ImGui.IsWindowAppearing())
        {
            _animationFilter = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(280f * scale);
        ImGui.InputTextWithHint("##Filter", "Search...", ref _animationFilter, 64);
        DrawAnimationFilters();

        PoseChoice? choice = null;
        // The search stays in view while the list scrolls.
        using (var list = ImRaii.Child("##Animations", new Vector2(280f, 320f) * scale, false))
        {
            if (list)
                choice = DrawAnimations();
        }

        if (choice == null)
            return;

        SetPose(choice);
        ImGui.CloseCurrentPopup();
    }

    private void DrawAnimationFilters()
    {
        var configuration = _dellow.Configuration;
        var isOnlyModded = configuration.ViewerListsOnlyModdedPoses;
        if (ImGui.Checkbox("Modded only", ref isOnlyModded))
        {
            configuration.ViewerListsOnlyModdedPoses = isOnlyModded;
            configuration.Save();
        }

        Im.Tooltip.OnHover("Lists only what comes from the mods of this look.");
        var isOnlyPoses = configuration.ViewerListsOnlyPosesAndEmotes;
        if (ImGui.Checkbox("Poses and emotes only", ref isOnlyPoses))
        {
            configuration.ViewerListsOnlyPosesAndEmotes = isOnlyPoses;
            configuration.Save();
        }

        Im.Tooltip.OnHover("Leaves out walking, running, fighting and other movements that mods of this look change.");
    }

    private PoseChoice? DrawAnimations()
    {
        PoseChoice? choice = null;
        var (isOnlyModded, isOnlyPoses) = (_dellow.Configuration.ViewerListsOnlyModdedPoses, _dellow.Configuration.ViewerListsOnlyPosesAndEmotes);
        if (!isOnlyModded && _animationFilter.Length == 0 && ImGui.Selectable(RestPoseName, _pose is { Animation: null, FilePath: null }))
            choice = new PoseChoice(null, null);

        var isEmpty = true;
        string? group = null;
        foreach (var (index, animation) in _animations.Index())
        {
            if (isOnlyModded && !animation.IsModded || isOnlyPoses && !animation.IsPoseOrEmote
                || !LookSearch.HasAllWords(animation.Name, _animationFilter))
                continue;

            isEmpty = false;
            if (animation.Group != group)
            {
                group = animation.Group;
                ImGui.Spacing();
                ImGui.TextDisabled(group);
                ImGui.Separator();
            }

            using var id = ImRaii.PushId(index);
            if (ImGui.Selectable(animation.IsModded ? $"{animation.Name} (modded)" : animation.Name, animation == _animation))
                choice = new PoseChoice(animation, null);
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover($"{animation.PapPath}\n{(animation.IsLoop ? "Repeats" : "Plays once")}");
        }

        if (isEmpty && (isOnlyModded || _animationFilter.Length > 0))
            ImGui.TextWrapped(_animationFilter.Length > 0 ? "Nothing here has this name."
                : isOnlyPoses ? "This look has no modded poses or emotes." : "This look has no modded poses or animations.");
        return choice;
    }

    private void OpenPoseFile()
        => _dellow.FileDialogManager.OpenFileDialog("Open Pose", "Pose files{.pose}", (isPicked, paths) =>
        {
            if (!isPicked || paths.Count == 0)
                return;

            _poseFolder = Path.GetDirectoryName(paths[0]);
            SetPose(new PoseChoice(null, paths[0]));
        }, 1, Directory.Exists(_poseFolder) ? _poseFolder : null);

    private void SetPose(PoseChoice choice)
    {
        _pose = choice;
        _pausedTime = null;
        // The same file can have another pose by now.
        (_gamePosePath, _gamePose) = (null, null);
        StartPose();
    }

    /// <summary> Does what was picked, or the closest thing that this snapshot has. </summary>
    private void StartPose()
    {
        if (_animator is not { } animator)
            return;

        var filePath = _pose?.FilePath;
        _animation = _pose switch
        {
            null => FindDefaultAnimation(),
            { Animation: { } wanted } => FindAnimation(wanted),
            _ => null
        };
        // Another animation would not be at the same point.
        var pausedTime = _pose == null || _pose.Animation?.Name == _animation?.Name ? _pausedTime : null;
        // Until it is there, another look can be picked, which still has to stand still.
        _pausedTime = pausedTime;
        _poseError = null;

        BeginPose();
        var animation = _animation;
        var version = ++_poseVersion;
        var previous = _poseTask;
        _poseTask = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            if (version != _poseVersion)
            {
                _dellow.QueueAction(() => FinishPose(false));
                return;
            }

            string? error = null;
            try
            {
                await (filePath != null ? animator.LoadPoseAsync(filePath) : animator.PlayAsync(animation))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The pose could not be read: {ex}");
                error = ex.Message;
            }

            _dellow.QueueAction(() =>
            {
                FinishPose(error == null && animation is { Group: AnimationCatalog.PoseGroup });
                if (version != _poseVersion)
                    return;

                _pausedTime = null;
                _poseError = error;
                animator.IsPlaying = pausedTime == null;
                if (pausedTime is { } time)
                    animator.Time = Math.Min(time, animator.Duration);
                _needsPose = true;
            });
        });
    }

    /// <summary>
    /// Poses are read with the code of the game, where a mistake would take the game down. This has to be on the disk before,
    /// so that the viewer does not do the same thing again as soon as it opens.
    /// </summary>
    private void BeginPose()
    {
        if (++_unfinishedPoses == 1)
            _poseNote.Write();
    }

    /// <summary> The same for something else than the viewer. </summary>
    /// <returns> False if no pose may be read by itself. Otherwise, <see cref="FinishPose"/> has to be called afterwards. </returns>
    internal bool TryBeginPose()
    {
        CheckLastStart();
        if (!_dellow.Configuration.ViewerStartsWithAnimation)
            return false;

        BeginPose();
        return true;
    }

    /// <param name="isStandingFine"> Whether one of the usual poses was read, so that the viewer can start with them again. </param>
    internal void FinishPose(bool isStandingFine)
    {
        if (--_unfinishedPoses == 0)
            _poseNote.Remove();
        if (!isStandingFine || _dellow.Configuration.ViewerStartsWithAnimation)
            return;

        _dellow.Configuration.ViewerStartsWithAnimation = true;
        _dellow.Configuration.Save();
    }

    private void CheckLastStart()
    {
        if (_hasCheckedLastStart)
            return;

        _hasCheckedLastStart = true;
        var configuration = _dellow.Configuration;
        if (!_poseNote.TakeLeftover() && !configuration.ViewerIsReadingPose)
            return;

        PluginLog.Warning("[Viewer] The game closed while it read a pose, so the viewer starts without one.");
        configuration.ViewerIsReadingPose = false;
        configuration.ViewerStartsWithAnimation = false;
        configuration.SaveNow();
    }

    private AnimationEntry? FindDefaultAnimation()
        => _animations.FirstOrDefault(animation => animation.Group == AnimationCatalog.PoseGroup);

    private AnimationEntry? FindAnimation(AnimationEntry wanted)
        => FindAnimation(_animations, wanted);

    private static AnimationEntry? FindAnimation(AnimationEntry[] animations, AnimationEntry wanted)
        => animations.FirstOrDefault(animation => animation == wanted)
           ?? animations.FirstOrDefault(animation => animation.Name == wanted.Name && animation.Group == wanted.Group)
           ?? animations.FirstOrDefault(animation => animation.PapPath == wanted.PapPath)
           ?? animations.FirstOrDefault(animation => animation.Name == wanted.Name)
           ?? animations.FirstOrDefault();

    private void OpenAnimator(SnapshotModelReader reader)
    {
        if (_animator != null || _isOpeningAnimator || _reader != reader)
            return;

        CheckLastStart();
        _isOpeningAnimator = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            CharacterAnimator? animator = null;
            AnimationEntry[] animations = [];
            string? error = null;
            try
            {
                // Parts can be read at the same time.
                lock (reader)
                    animator = CharacterAnimator.Open(reader, true);
                animations = Sort(animator.Animations);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The animations could not be read: {ex}");
                animator = null;
                error = ex.Message;
            }

            _dellow.QueueAction(() =>
            {
                if (_reader != reader)
                    return;

                _isOpeningAnimator = false;
                _poseError = error;
                _animator = animator;
                _animations = animations;
                ApplyPoseSettings();
                if (!StandsStill)
                    StartPose();
            });
            return Task.CompletedTask;
        });
    }

    private static AnimationEntry[] Sort(IEnumerable<AnimationEntry> animations)
        => [.. animations.OrderBy(animation => GetGroupOrder(animation.Group))
            .ThenBy(animation => animation.Group, StringComparer.Ordinal)];

    private static int GetGroupOrder(string group)
        => Array.IndexOf(AnimationGroups, group) is >= 0 and var index ? index : AnimationGroups.Length;

    private void ForgetAnimator()
    {
        if (_animator is { IsPlaying: false, Duration: > 0f } animator)
            _pausedTime = animator.Time;
        ++_poseVersion;
        _animator = null;
        _isAnimatorOld = false;
        _isOpeningAnimator = false;
        _animations = [];
        _animation = null;
        _poseError = null;
    }

    /// <summary> The game can also play the animations that Dellow cannot read. </summary>
    private string? GetPoseProblem()
        => _showsCharacter && !_showsGamePicture && (_poseError ?? _animator?.Error) is { } error ? $"Pose: {error}" : null;

    /// <summary> Moves the model on, but not the view. Only makes a new picture if something moved. </summary>
    private void UpdatePose()
    {
        if (_renderer == null || _bounds == null)
            return;

        try
        {
            if (!_showsCharacter || _animator is not { } animator)
            {
                if (!_needsPose)
                    return;

                _needsPose = false;
                _renderer.SetPose([]);
                _renderer.Effects = null;
                SetShownBones([]);
                _posedFace = _face;
            }
            else
            {
                // Where the camera was in the last picture.
                animator.Gaze = _shownArea == Vector2.Zero || _gaze == GazeKind.Natural ? Gaze.Natural : new Gaze(_shownCamera.Position, _gaze);
                _step += ImGui.GetIO().DeltaTime;
                if (_step < MinimumStep && !_needsPose)
                    return;

                // The effects belong to the movement that can be seen.
                if (_showsGamePicture && animator is { ShowsEffects: true, EffectCount: > 0 })
                    animator.Follow(GameView.Time, GameView.Duration);
                var hasMoved = animator.Update(Math.Min(_step, MaximumStep));
                _step = 0f;
                if (!hasMoved && !_needsPose)
                    return;

                var skinning = animator.GetSkinning(_bones, _weapons);
                _renderer.SetPose(skinning);
                _renderer.Effects = animator.Effects;
                SetShownBones(skinning);
                _posedFace = MoveFace(skinning);
            }

            _needsPose = false;
            _needsDrawing = true;
        }
        catch (Exception ex)
        {
            // The character can still be shown without it.
            PluginLog.Error($"[Viewer] The pose could not be shown: {ex}");
            ForgetAnimator();
            _poseError = ex.Message;
            _needsPose = true;
        }
    }

    /// <summary> Where the face is in the pose, so that the button for it looks there. </summary>
    private ViewerBounds? MoveFace(Matrix4x4[] skinning)
    {
        if (_face is not { } face)
            return null;

        for (var i = 0; i < _bones.Count && i < skinning.Length; ++i)
        {
            if (_bones[i] != HeadBone)
                continue;

            var center = Vector3.Transform(face.Center, skinning[i]);
            // Smaller or larger characters also have such a face.
            var scale = Vector3.TransformNormal(Vector3.UnitY, skinning[i]).Length();
            var halfSize = (face.Maximum - face.Minimum) / 2f * scale;
            return new ViewerBounds(center - halfSize, center + halfSize);
        }

        return face;
    }
}
