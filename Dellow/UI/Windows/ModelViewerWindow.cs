using Dalamud.Interface.Windowing;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows the look of the selected snapshot in 3D, whole or piece by piece, without loading it on anyone. </summary>
public sealed partial class ModelViewerWindow : DellowWindow, IDisposable
{
    private const string PartsPopupId = "Parts##ModelViewer";
    private const string WholeCharacterName = "Whole character";
    private const float DefaultYaw = 0.45f;
    private const float DefaultPitch = 0.15f;
    private const float FaceYaw = 0.25f;
    private const float MaximumPitch = 1.5f;
    // As parts of the size of the face or, without one, of the model.
    private const float MinimumFaceDistance = 1.5f;
    private const float MinimumDistance = 0.3f;
    private const float MaximumZoom = 4f;
    // Resizing the window would otherwise make a new picture for every pixel.
    private const int SizeStep = 16;
    private const int MaximumSize = 4096;

    // Everything else is worn, or held.
    private static readonly ViewerPart[] BodyParts = [ViewerPart.Hair, ViewerPart.Tail];

    private readonly Dellow _dellow;
    private readonly MainWindow _mainWindow;
    private readonly ISnapshotChangedItemService _changedItemService;

    // Loading runs in the background. A higher number means that what is loading is not needed anymore.
    private volatile int _version;
    private string? _snapshotPath;
    // Shown until another snapshot is selected in the main window.
    private (Snapshot Snapshot, string? SelectedPath)? _opened;
    private SnapshotModelReader? _reader;
    // The newest look of the snapshot without one.
    private GlamourerHistoryEntry? _chosenLook;
    // The version to begin with when the next look is opened.
    private GlamourerHistoryEntry? _wantedLook;
    private IReadOnlyList<GlamourerHistoryEntry> _looks = [];
    private bool _isLoading;
    private string? _error;
    private IReadOnlyList<string> _problems = [];
    private string _report = string.Empty;

    // These stay when another snapshot is selected.
    private bool _showsCharacter = true;
    private ViewerPiece? _piece;
    private readonly HashSet<ViewerPart> _hiddenParts = [ViewerPart.Weapons];
    private bool _partsChanged;
    private bool _isUpdatingParts;
    private ViewerModel? _shownModel;

    // The model itself is only on the graphics card.
    private ViewerBounds? _bounds;
    private ViewerBounds? _face;
    private ModelRenderer? _renderer;
    private bool _needsDrawing;
    private (int Width, int Height) _drawnSize;
    private ViewerCamera _drawnCamera;

    // The view turns around the target. Without zoom, all of the frame fits into the window.
    private ViewerBounds _frame;
    private Vector3 _target;
    private float _yaw = DefaultYaw;
    private float _pitch = DefaultPitch;
    private float _zoom = 1f;
    private float _brightness = 1f;

    internal ModelViewerWindow(Dellow dellow, MainWindow mainWindow, ISnapshotChangedItemService changedItemService)
        : base("Dellow 3D Viewer", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        Size = new Vector2(520, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(320, 320),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        _dellow = dellow;
        _mainWindow = mainWindow;
        _changedItemService = changedItemService;
        _labComposer = new OutfitLabComposer(GameRaceData.FromGame, changedItemService);
        _labCatalog = new OutfitLabCatalog(changedItemService);
    }

    public void Dispose()
    {
        _poseNote.Dispose();
        // Nothing is queued anymore.
        if (_photo is { } photo)
            SnapshotPreviewService.Discard(photo.Picture);
        _photo = null;
        DiscardPausedPhoto();
        DiscardPhotoForDialog();
        Reset();
        _gameView?.Dispose();
        DiscardLabPhoto();
        DeleteLabSpawnFolder();
    }

    public override void OnClose()
    {
        _opened = null;
        CloseLab();
        Reset();
    }

    /// <summary> Shows a snapshot without selecting it in the main window. </summary>
    internal void Show(string snapshotPath)
    {
        // The outfit is still there when the page for it is opened again.
        if (IsOpen)
            CloseLab();
        else
            PauseLab();
        _opened = (new Snapshot(snapshotPath), _mainWindow.SelectedSnapshot?.FullName);
        // The files can be new, even if the path is not.
        _snapshotPath = null;
        _wantedLook = null;
        if (IsOpen)
            BringToFront();
        else
            _mainWindow.ShowViewerPage();
    }

    internal void ShowVersion(string snapshotPath, GlamourerHistoryEntry version)
    {
        Show(snapshotPath);
        _wantedLook = version;
    }

    // What was changed before the look got a copy that can be saved.
    private (string Path, LookAdjustments Adjustments)? _carriedAdjustments;

    private string? GetUnsavedProblem(Snapshot snapshot)
        => !UnsavedLookFiles.Contains(snapshot.FullName) ? null
            : _mainWindow.IsShowingFriendLook ? $"Press \"{ChangeLookText}\" at the top first."
            : "This look is not in your album. Save it under \"People nearby\" first, or add it on the Friends page.";

    private const string ChangeLookText = "Change this look";

    /// <summary> A look of a friend is shown without its own files. To save something to it, it needs a copy. </summary>
    private void DrawChangeFriendLook(Snapshot snapshot)
    {
        if (!UnsavedLookFiles.Contains(snapshot.FullName) || !_mainWindow.IsShowingFriendLook)
            return;

        var problem = _mainWindow.GetFriendCopyProblem();
        if (AlbumUi.Button(ChangeLookText, FontAwesomeIcon.Pen,
                problem ?? "Makes a copy of this look, so that everything here can be saved. What you changed already stays.\nThe copy is removed when the plugin closes, unless you add it to your album.",
                disabled: problem != null))
        {
            var shown = snapshot.FullName;
            _mainWindow.ChangeShownFriendLook(path => _carriedAdjustments = _snapshotPath == shown ? (path, _adjustments) : null);
        }
    }

    /// <summary> A person or a new look can be shown that is not the one that is chosen in the album. </summary>
    private bool IsOpenedInstead(Snapshot snapshot)
        => _labCharacter == null && _opened != null && snapshot.FullName != _mainWindow.SelectedSnapshot?.FullName;

    internal bool IsShowingSomebodyElse
        => GetSnapshot() is { } snapshot && IsOpenedInstead(snapshot);

    internal bool HasUnsavedChanges
        => _adjustments != LookAdjustments.None || ShownClippingFix != null;

    internal bool IsSavingLook
        => _isSavingLab;

    /// <summary> Something works on the look, or takes photos of one after the other. </summary>
    internal bool IsBusy
        => _isSavingLab || _round != null;

    /// <summary> The version that was picked, or null for the newest one. </summary>
    internal GlamourerHistoryEntry? ChosenVersion
        => _chosenLook == null || _chosenLook == _looks.LastOrDefault() ? null : _chosenLook;

    private void DrawOpenedNote(Snapshot snapshot)
    {
        if (!IsOpenedInstead(snapshot))
            return;

        ImGui.TextWrapped(UnsavedLookFiles.Contains(snapshot.FullName)
            ? $"Showing {snapshot.Name}, who is not saved to your album."
            : $"Showing {snapshot.Name}.");
        if (AlbumUi.Button("Back to the album look", FontAwesomeIcon.ArrowLeft))
            _opened = null;
        DrawChangeFriendLook(snapshot);
    }

    private Snapshot? GetSnapshot()
    {
        if (_labCharacter != null)
            return _labCharacter;

        var selected = _mainWindow.SelectedSnapshot;
        if (_opened is { } opened && opened.SelectedPath == selected?.FullName
            // It can be gone by the time that it is read again. What is there already can still be shown.
            && (_snapshotPath == opened.Snapshot.FullName || KnownFolders.Exists(opened.Snapshot.FullName)))
            return opened.Snapshot;

        _opened = null;
        return selected;
    }

    public override void Draw()
    {
        ResizeForLab();
        if (UpdateShown() is not { } snapshot)
        {
            Im.Text("Choose a look in the album to see it in 3D."u8);
            return;
        }

        if (_labCharacter == null)
        {
            DrawViewer(snapshot);
            return;
        }

        using (var panel = ImRaii.Child("LabPanel", new Vector2(LabPanelWidth * ImGuiHelpers.GlobalScale, 0f), false))
        {
            if (panel)
                DrawLabPanel();
        }

        ImGui.SameLine();
        using var viewer = ImRaii.Child("Viewer", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (viewer)
            DrawViewer(snapshot);
    }

    /// <summary> Starts to read what is to be shown now, if that is not what is there. </summary>
    private Snapshot? UpdateShown()
    {
        if (GetSnapshot() is not { } snapshot)
        {
            if (_snapshotPath != null)
                Reset();
            return null;
        }

        if (_snapshotPath != snapshot.FullName)
        {
            ForgetChanges();
            if (_carriedAdjustments is { } carried && carried.Path == snapshot.FullName)
                _adjustments = carried.Adjustments;
            _carriedAdjustments = null;
            (_chosenLook, _wantedLook) = (_wantedLook, null);
            OpenSnapshot(snapshot.FullName);
        }

        // The other graphics can need the pictures in the textures, or not anymore.
        if (_reader != null && !_isLoading && !_isUpdatingParts && !GetReadAdjustments().Stamps.SequenceEqual(_readStamps))
            _labChanged = true;
        if (_labChanged && !_isLoading && !_isUpdatingParts)
            UpdateLab();
        else if (_partsChanged && !_isLoading && !_isUpdatingParts)
            UpdateParts();
        // The outfit can change while nobody looks at the choices.
        if (_adjustments.Bodies.Count > 0)
            UpdateBodyChoices();
        return snapshot;
    }

    /// <summary> What was chosen for the last look does not fit another one. </summary>
    private void ForgetChanges()
    {
        _chosenLook = null;
        _looks = [];
        ForgetStamps();
        _pictureColors?.Forget();
        _lookColors?.Forget();
        _adjustments = LookAdjustments.None;
    }

    private void DrawViewer(Snapshot snapshot)
    {
        DrawControls(snapshot);
        DrawRepairs(snapshot);
        UpdatePose();
        UpdateBackground();
        DrawStatus();
        DrawView();
    }

    private void DrawControls(Snapshot snapshot)
    {
        DrawLabButton(snapshot);
        ImGui.SameLine();
        DrawClippingButton();
        ImGui.SameLine();
        if (IsOpenedInstead(snapshot))
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.ArrowLeft, "Back to the album look"))
                _opened = null;
            ImGui.SameLine();
        }

        ImGui.AlignTextToFramePadding();
        Im.Text(UnsavedLookFiles.Contains(snapshot.FullName) ? $"{snapshot.Name} (not saved)" : snapshot.Name);
        if (_looks.Count > 1)
            DrawLookCombo(snapshot);
        DrawChangeFriendLook(snapshot);

        var buttonWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth * 2);
        DrawPieceCombo();

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Reset the view"))
            ResetView();

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Sync, "Read the look again, for example after saving to it"))
        {
            _labComposer.Forget();
            OpenSnapshot(snapshot.FullName);
        }

        DrawGraphicsSwitch();
        DrawViewButtons();
        if (_showsCharacter)
            DrawPoseRow();

        DrawBackgroundButton();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth * 2);
        if (ImGui.SliderFloat("Light##Brightness", ref _brightness, 0.3f, 3f, "%.1f"))
            _needsDrawing = true;
    }

    /// <summary> Picks one of the looks that were saved for the same character. </summary>
    private void DrawLookCombo(Snapshot snapshot)
    {
        var shown = _chosenLook ?? _looks[^1];
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        using var combo = ImRaii.Combo("##Look", GetName(shown));
        if (!combo)
        {
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover($"Choose which of the {_looks.Count} saved looks to show");
            return;
        }

        // The newest one is the first, as in the main window.
        for (var i = _looks.Count - 1; i >= 0; --i)
        {
            using var id = ImRaii.PushId(i);
            var isSelected = _looks[i] == shown;
            if (!ImGui.Selectable(GetName(_looks[i]), isSelected) || isSelected)
                continue;

            _chosenLook = _looks[i];
            // The shoes can be others.
            ConvertAdjustments(adjustments => adjustments with { HeelHeight = null });
            OpenSnapshot(snapshot.FullName);
        }
    }

    private static string GetName(GlamourerHistoryEntry look)
        => HistoryEntryUtil.FormatEntryPreview(look);

    private void DrawPieceCombo()
    {
        using var disabled = ImRaii.Disabled(_reader == null);
        using var combo = ImRaii.Combo("##Piece", _showsCharacter ? WholeCharacterName : _piece?.Name ?? "Nothing to show");
        if (!combo || _reader is not { } reader)
            return;

        if (ImGui.Selectable(WholeCharacterName, _showsCharacter) && !_showsCharacter)
            OpenCharacter(reader);

        ImGui.Separator();
        foreach (var (index, piece) in reader.Pieces.Index())
        {
            using var id = ImRaii.PushId(index);
            var isSelected = !_showsCharacter && piece == _piece;
            if (ImGui.Selectable(piece.Name, isSelected) && !isSelected)
                OpenPiece(reader, piece);
        }
    }

    private void DrawViewButtons()
    {
        if (_showsCharacter)
        {
            // Also without a model, since that is how to get one back after turning everything off.
            if (UiHelpers.ButtonEx("Parts", "Choose what the character shows", default, _reader == null))
                ImGui.OpenPopup(PartsPopupId);
            DrawPartsPopup();
            ImGui.SameLine();
        }

        using var disabled = ImRaii.Disabled(_bounds == null);
        if (_showsCharacter)
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.Male, "Show the whole body") && _bounds is { } bounds)
                Focus(bounds);

            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Smile, "Look at the face", disabled: _face == null) && _posedFace is { } face)
            {
                Focus(face);
                Turn(FaceYaw);
            }

            ImGui.SameLine();
        }

        if (ImGui.Button("Front"))
            Turn(0f);
        ImGui.SameLine();
        if (ImGui.Button("Side"))
            // Again for the other side.
            Turn(_yaw == MathF.PI / 2f ? -MathF.PI / 2f : MathF.PI / 2f);
        ImGui.SameLine();
        if (ImGui.Button("Back"))
            Turn(MathF.PI);
    }

    private void DrawPartsPopup()
    {
        using var popup = ImRaii.Popup(PartsPopupId);
        if (!popup || _reader is not { } reader)
            return;

        if (ImGui.Button("Show all"))
            SetHiddenParts([]);
        ImGui.SameLine();
        if (ImGui.Button("Only the body"))
            SetHiddenParts(Enum.GetValues<ViewerPart>().Except(BodyParts));

        ImGui.Separator();
        foreach (var part in reader.Parts)
        {
            var isShown = !_hiddenParts.Contains(part);
            if (!ImGui.Checkbox(GetName(part), ref isShown))
                continue;

            if (isShown)
                _hiddenParts.Remove(part);
            else
                _hiddenParts.Add(part);
            _partsChanged = true;
        }

        if (_labCharacter != null)
            ImGui.TextDisabled("Only for the picture. To save the look without a piece,\npick \"Nothing\" for it.");
    }

    private void SetHiddenParts(IEnumerable<ViewerPart> parts)
    {
        _hiddenParts.Clear();
        _hiddenParts.UnionWith(parts);
        _partsChanged = true;
    }

    private static string GetName(ViewerPart part)
        => part switch
        {
            ViewerPart.Ears => "Earrings",
            ViewerPart.Neck => "Necklace",
            ViewerPart.Wrists => "Bracelets",
            ViewerPart.RightRing => "Right ring",
            ViewerPart.LeftRing => "Left ring",
            ViewerPart.Tail => "Tail or long ears",
            _ => part.ToString()
        };

    /// <param name="hasMaterials"> Whether the missing materials have a place somewhere else. </param>
    private void DrawStatus(bool hasMaterials = false)
    {
        DrawStatusLine(!hasMaterials);
        if (!hasMaterials)
            DrawMaterialsPopup();
        DrawGraphicsNote();
    }

    private void DrawStatusLine(bool showsMaterials)
    {
        if (_isLoading)
        {
            UiHelpers.DrawLoadingText("Loading...");
            return;
        }

        if (_partsChanged || _isUpdatingParts)
        {
            UiHelpers.DrawLoadingText("Changing the parts...");
        }
        else if (_backgroundLoading != null && _error == null)
        {
            UiHelpers.DrawLoadingText("Loading the background...");
        }
        else if (_error == null && IsLoadingGameView)
        {
            UiHelpers.DrawLoadingText("Loading game graphics...");
        }
        else if (_error != null)
        {
            ImGui.TextWrapped(_error);
            return;
        }
        else
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Drag to turn, right-drag to move, scroll to zoom.");
            if (_report.Length > 0)
            {
                ImGui.SameLine();
                if (UiHelpers.IconButton(FontAwesomeIcon.Bug,
                        "Something looks wrong? Copy a report that says what the viewer read. It has the paths of mods, but no character names."))
                    CopyReport();
            }
        }

        var problems = _problems.Concat(GetBackgroundProblems()).Concat(GetGameViewProblems()).ToList();
        if (GetPoseProblem() is { } poseProblem)
            problems.Add(poseProblem);
        if (problems.Count > 0)
        {
            ImGui.SameLine();
            UiHelpers.DrawStatusIcon(FontAwesomeIcon.ExclamationTriangle, new Vector4(1f, 0.75f, 0.2f, 1f));
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover($"Some of it could not be read, so it may look different:\n{string.Join('\n', problems)}");
        }

        if (showsMaterials && HasMaterialNotes)
            DrawMaterialsButton();
    }

    private void CopyReport()
    {
        var problems = _problems.Count > 0 ? string.Join('\n', _problems) : "none";
        var missing = _missingMaterials.Count > 0
            ? string.Join(", ", _missingMaterials.Select(material => material.GamePaths.FirstOrDefault() ?? material.Name))
            : "none";
        ImGui.SetClipboardText($"Dellow {typeof(ModelViewerWindow).Assembly.GetName().Version} 3D viewer\ngraphics: {GetGraphicsReport()}\nmovement: {_animator?.Movement ?? "none"}\neffects: {GetEffectReport()}\npictures: {GetStampReport()}\nproblems: {problems}\nmissing: {missing}\n{_report}");
        Notify.Success("Copied the report.");
    }

    private string GetEffectReport()
    {
        if (_animator is not { } animator)
            return "none";

        return $"{(GetEffectNote(animator) is { Length: > 0 } note ? note : "none")}, {animator.Effects?.ParticleCount ?? 0} particles, {(animator.ShowsEffects ? "on" : "off")}";
    }

    private void DrawView()
    {
        _lastShownFrame = ImGui.GetFrameCount();
        // Here, because the window and the pages of the album all show the picture with this.
        UpdateStamps();
        CheckClip();
        CheckSides();
        DrawPicture(UpdateRound());
        DrawPhotoPopup();
    }

    /// <param name="takesPhoto"> Whether this is the photo of a look without one. </param>
    private void DrawPicture(bool takesPhoto)
    {
        var area = ImGui.GetContentRegionAvail();
        if (_bounds is not { } bounds || _renderer == null || area.X < 1f || area.Y < 1f)
        {
            // The next look is loading.
            _gameView?.Hold();
            _showsGamePicture = false;
            _gamePictureHeldSince = null;
            return;
        }

        // The photo has a shape of its own.
        var whole = area;
        var corner = ImGui.GetCursorScreenPos();
        area = PhotoSettings.FitFrame(whole, PhotoTools.Frame);
        var topLeft = corner + ((whole - area) / 2f);
        ImGui.SetCursorScreenPos(topLeft);
        ImGui.InvisibleButton("##View", area, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        // The photo buttons are on top of it.
        ImGui.SetItemAllowOverlap();
        PickFocus(topLeft, area);
        HandleStamp(topLeft, area);
        var isHovered = ImGui.IsItemHovered();
        if (_clip is not { Turns: true } && _sides == null)
            HandleMouse(bounds, area);
        LimitToGround(area);

        var size = (GetPictureSize(area.X), GetPictureSize(area.Y));
        var showedGame = _showsGamePicture;
        _showsGamePicture = UpdateGameView(area, size);
        if (HoldsGamePicture(showedGame))
        {
            ImGui.GetWindowDrawList().AddImage(new ImTextureID(_shownPicture.View), topLeft, topLeft + area);
            return;
        }

        if (_renderer.ShowsModel == _showsGamePicture)
        {
            _renderer.ShowsModel = !_showsGamePicture;
            _needsDrawing = true;
        }

        // Of what was in the last frame.
        if (_wantsPhoto && _showsGamePicture == showedGame)
            TakePhoto();
        else if (takesPhoto && _showsGamePicture == showedGame)
            TakePhotoOfRound();
        else if (_showsGamePicture == showedGame)
        {
            UpdateClip();
            UpdateSides();
        }

        var camera = new ViewerCamera(_target + GetBackward() * GetDistance(area), _target, _brightness);
        if (_showsGamePicture && _gameComposer?.ShownCamera is { } shown)
            camera = new ViewerCamera(shown.Target + PhotoFraming.GetBackward(shown.Yaw, shown.Pitch) * shown.Distance, shown.Target, _brightness);
        var isNew = _showsGamePicture || showedGame || _photoSettingsChanged || _shownPicture.View == 0;
        // Also goes on for a moment after the camera stopped, since the picture of the game is a bit behind.
        if (_needsDrawing || size != _drawnSize || camera != _drawnCamera)
            try
            {
                _renderer.Draw(size.Item1, size.Item2, camera);
                (_drawnSize, _drawnCamera) = (size, camera);
                _needsDrawing = false;
                isNew = true;
            }
            catch (Exception ex)
            {
                Fail("The model could not be drawn", ex);
                return;
            }

        (_shownArea, _shownCamera) = (area, camera);
        if (isNew)
            _shownPicture.Set(FinishPicture(size, _renderer.Picture, _renderer.Distances, camera));
        _photoSettingsChanged = false;

        ImGui.GetWindowDrawList().AddImage(new ImTextureID(_shownPicture.View), topLeft, topLeft + area);
        FindHoveredStamp(topLeft, area, isHovered);
        // Photos are taken by themselves now.
        if (_round != null || _sides != null)
            return;

        if (_clip != null)
        {
            DrawClipProgress(corner, whole);
            return;
        }

        DrawPhotoButton(corner, whole);
        DrawClipButton(corner, whole);
        DrawSidesButton(corner, whole);
        DrawPhotoTools(corner, whole);
    }

    private static int GetPictureSize(float size)
        => Math.Clamp((int)MathF.Ceiling(size / SizeStep) * SizeStep, SizeStep, MaximumSize);

    private void HandleMouse(ViewerBounds bounds, Vector2 area)
    {
        var io = ImGui.GetIO();
        if (ImGui.IsItemActive() && io.MouseDelta != Vector2.Zero)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                const float turnPerPixel = 0.01f;
                _yaw = (_yaw - io.MouseDelta.X * turnPerPixel) % (MathF.PI * 2f);
                _pitch = Math.Clamp(_pitch + io.MouseDelta.Y * turnPerPixel, -MaximumPitch, MaximumPitch);
            }
            else
            {
                // The point under the mouse stays there.
                MoveTarget(bounds, new Vector2(-io.MouseDelta.X, io.MouseDelta.Y) * GetUnitsPerPixel(area));
            }

            _needsDrawing = true;
        }

        if (ImGui.IsItemHovered() && io.MouseWheel != 0f)
        {
            var unitsPerPixel = GetUnitsPerPixel(area);
            SetDistance(bounds, area, GetDistance(area) * MathF.Pow(0.88f, io.MouseWheel));

            // What is under the mouse stays there, so that zooming leads to it.
            var fromCenter = io.MousePos - (ImGui.GetItemRectMin() + area / 2f);
            MoveTarget(bounds, new Vector2(fromCenter.X, -fromCenter.Y) * (unitsPerPixel - GetUnitsPerPixel(area)));
            _needsDrawing = true;
        }
    }

    /// <summary> Moves the view to the right and up, but not away from the model. </summary>
    private void MoveTarget(ViewerBounds bounds, Vector2 distance)
    {
        var backward = GetBackward();
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
        var up = Vector3.Cross(backward, right);
        var fromCenter = _target + right * distance.X + up * distance.Y - bounds.Center;
        var maximum = bounds.Radius * 1.5f;
        if (fromCenter.Length() > maximum)
            fromCenter = Vector3.Normalize(fromCenter) * maximum;
        _target = bounds.Center + fromCenter;
    }

    private Vector3 GetBackward()
        => PhotoFraming.GetBackward(_yaw, _pitch);

    private float GetUnitsPerPixel(Vector2 area)
        => 2f * GetDistance(area) * MathF.Tan(ModelRenderer.FieldOfView / 2f) / area.Y;

    private float GetDistance(Vector2 area)
        => GetFrameDistance(area) * _zoom;

    private void SetDistance(ViewerBounds bounds, Vector2 area, float distance)
    {
        var minimum = _face is { } face ? face.Radius * MinimumFaceDistance : bounds.Radius * MinimumDistance;
        var maximum = GetFrameDistance(area, bounds) * MaximumZoom;
        _zoom = Math.Clamp(distance, Math.Min(minimum, maximum), maximum) / GetFrameDistance(area);
    }

    private float GetFrameDistance(Vector2 area)
        => GetFrameDistance(area, _frame);

    /// <summary> Far enough for all of it to fit from every side, also in a narrow window. </summary>
    private static float GetFrameDistance(Vector2 area, ViewerBounds frame)
    {
        const float margin = 1.08f;
        var size = frame.Maximum - frame.Minimum;
        var halfWidth = new Vector2(size.X, size.Z).Length() / 2f;
        var halfHeight = size.Y / 2f;
        var narrowness = Math.Max(1f, area.Y / area.X);
        var halfPicture = Math.Max(Math.Max(halfHeight, halfWidth * narrowness), 0.001f);
        return halfPicture * margin / MathF.Tan(ModelRenderer.FieldOfView / 2f) + halfWidth;
    }

    /// <summary> Fits something into the window without turning the view. </summary>
    private void Focus(ViewerBounds frame)
    {
        _frame = frame;
        _target = frame.Center;
        _zoom = 1f;
        _needsDrawing = true;
    }

    private void Turn(float yaw)
    {
        (_yaw, _pitch) = (yaw, 0f);
        _needsDrawing = true;
    }

    private void ResetView()
    {
        if (_bounds is { } bounds)
            Focus(bounds);
        (_yaw, _pitch) = (DefaultYaw, DefaultPitch);
        _needsDrawing = true;
    }

    private void OpenSnapshot(string path)
    {
        var version = BeginLoading();
        _ = ModelRenderer.PrepareAsync();
        _snapshotPath = path;
        _reader = null;
        ForgetAnimator();
        var look = _chosenLook;
        var labCharacter = _labCharacter;
        var choices = _labChoices.ToArray();
        var adjustments = GetReadAdjustments();
        _readStamps = adjustments.Stamps;
        var bodies = CreateBodyLibrary(path);
        var skeletons = _dellow.CreateSkeletonLibrary();
        var shapes = _dellow.LookBodies.GetShapes();
        ForgetBodyLook();
        _labChanged = false;
        _labLook = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                OutfitLabLook? labLook = null;
                AdjustedLook? notes = null;
                SnapshotModelReader reader;
                Func<Task<SnapshotModelReader>> openBody;
                if (labCharacter == null && adjustments == LookAdjustments.None)
                {
                    reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _changedItemService, path, look, bodies)
                        .ConfigureAwait(false);
                    openBody = () => Task.FromResult(reader);
                }
                else
                    (reader, labLook, notes, openBody) = await OpenLabReaderAsync(path, look, labCharacter == null ? null : choices, adjustments, bodies,
                        skeletons, shapes).ConfigureAwait(false);
                Finish(version, () =>
                {
                    _labLook = labLook;
                    _adjustmentNotes = notes;
                    _labError = null;
                    _reader = reader;
                    if (_labLook == null && _adjustments.Stamps.Count > 0)
                        _labLook = CreateUnchangedLook(reader);
                    _looks = reader.Looks;
                    // Stays on the newest one if that was shown, also after a new one is saved.
                    _chosenLook = reader.ShownLook == reader.Looks.LastOrDefault() ? null : reader.ShownLook;
                    SetBodyLook(_chosenLook, labCharacter == null ? null : choices, openBody);
                    // Another snapshot is most useful to compare with if it shows the same slot.
                    var piece = _showsCharacter
                        ? null
                        : reader.Pieces.FirstOrDefault(piece => piece.Slot == _piece?.Slot)
                          ?? reader.Pieces.FirstOrDefault(piece => piece.IsModded)
                          ?? reader.Pieces.FirstOrDefault();
                    if (piece == null)
                        OpenCharacter(reader);
                    else
                        OpenPiece(reader, piece);
                });
            }
            catch (Exception ex)
            {
                Finish(version, () =>
                {
                    _labError = labCharacter == null ? null : $"This does not work: {ex.Message}";
                    Fail("The look could not be read", ex);
                });
            }
        });
    }

    private BodyLibrary CreateBodyLibrary(string path)
        => new(path, _dellow.Configuration.WorkingDirectory, _dellow.IpcManager.PenumbraGetModDirectory());

    private void OpenPiece(SnapshotModelReader reader, ViewerPiece piece)
    {
        _showsCharacter = false;
        _piece = piece;
        Read(reader, BeginLoading(), () => reader.Read(piece), model => ShowModel(model, false), piece.Name);
    }

    private void OpenCharacter(SnapshotModelReader reader)
    {
        _showsCharacter = true;
        ReadCharacter(reader, BeginLoading(), false);
    }

    /// <summary> Keeps the old picture until the new parts are there. Clicks in the meantime are handled together after that. </summary>
    private void UpdateParts()
    {
        _partsChanged = false;
        if (_reader is not { } reader || (!_showsCharacter && _piece == null))
            return;

        _isUpdatingParts = true;
        if (!_showsCharacter)
        {
            // A piece has no parts, but the gear can have another shape now.
            var (piece, keepsView) = (_piece!, _bounds != null);
            Read(reader, ++_version, () => reader.Read(piece), model => ShowModel(model, keepsView), piece.Name);
            return;
        }

        ReadCharacter(reader, ++_version, _bounds != null);
    }

    private void ReadCharacter(SnapshotModelReader reader, int version, bool keepsView)
    {
        _partsChanged = false;
        // The original can change while this is read.
        var shown = reader.Parts.Where(part => !_hiddenParts.Contains(part)).ToHashSet();
        Read(reader, version, () => reader.ReadCharacter(shown), model =>
        {
            if (_isAnimatorOld && _animator != null && _reader == reader)
            {
                ReplaceAnimator(reader, () => ShowModel(model, keepsView));
                return;
            }

            ShowModel(model, keepsView);
            // Only now, so that the character does not have to wait for its animations.
            OpenAnimator(reader);
        }, "The character");
    }

    private void Read(SnapshotModelReader reader, int version, Func<ViewerModel> read, Action<ViewerModel> show, string name)
        => _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                ViewerModel model;
                // Quickly picking something else starts a second task while the first one is still reading.
                lock (reader)
                {
                    if (version != _version)
                        return;
                    model = read();
                }

                // The game would stand still if this was done where the model is shown.
                await ModelRenderer.PrepareAsync().ConfigureAwait(false);
                if (version != _version)
                    return;

                ModelRenderer.Measure(model);
                var uploaded = new UploadedTextures(Svc.PluginInterface.UiBuilder.DeviceHandle, model, texture => _renderer?.Knows(texture) == true);
                _dellow.QueueAction(() =>
                {
                    // Something else was picked in the meantime.
                    if (version != _version)
                        uploaded.Dispose();
                });
                Finish(version, () => show(model));
            }
            catch (Exception ex)
            {
                Finish(version, () => Fail($"{name} could not be read", ex));
            }
        });

    private void ShowModel(ViewerModel model, bool keepsView)
    {
        try
        {
            model = ApplyClippingFix(model);
            _renderer ??= new ModelRenderer(Svc.PluginInterface.UiBuilder.DeviceHandle);
            _problems = [.. model.Problems, .. _renderer.SetModel(model)];
            _report = model.Report;
            SetMissingMaterials(model.MissingMaterials);
            _error = model.Meshes.Count > 0 ? null : "There is nothing to show, because all parts are turned off.";
            _bounds = GetBounds(model);
            _face = _posedFace = model.Face;
            _bones = model.Bones;
            _shownModel = model;
            _shownStamps = _readStamps;
            _picker = null;
            _weapons = model.Weapons;
            _needsPose = true;
            if (keepsView)
                _needsDrawing = true;
            else
                ResetView();
        }
        catch (Exception ex)
        {
            Fail("The model could not be shown", ex);
        }
    }

    /// <summary> Weapons are only next to the character if they were asked to be. </summary>
    private ViewerBounds? GetBounds(ViewerModel model)
        => model.Meshes.Count == 0 ? null
            : StandsStill || _weaponPlace == WeaponPlace.Beside ? model.Bounds : model.Character ?? model.Bounds;

    private int BeginLoading()
    {
        ForgetModel();
        _error = null;
        _isLoading = true;
        // Whatever is loading now replaces the outfit that was being put together.
        _labChanged |= (_labCharacter != null || _adjustments != LookAdjustments.None) && _labLook == null;
        return ++_version;
    }

    private void Finish(int version, Action action)
        => _dellow.QueueAction(() =>
        {
            if (version != _version)
                return;

            _isLoading = false;
            _isUpdatingParts = false;
            action();
        });

    private void Fail(string text, Exception exception)
    {
        PluginLog.Error($"[Viewer] {text}: {exception}");
        _error = $"{text}: {exception.Message}";
        ForgetModel();
        _shownPicture.Set(0);
        _renderer?.Dispose();
        _renderer = null;
    }

    private void ForgetModel()
    {
        _bounds = null;
        _face = _posedFace = null;
        _bones = [];
        _shownModel = null;
        _picker = null;
        _weapons = [];
        _problems = [];
        _missingMaterials = [];
        _materialFixes = [];
        _report = string.Empty;
        _partsChanged = false;
        _isUpdatingParts = false;
    }

    private void Reset()
    {
        StopRound();
        StopClip(false);
        StopSides();
        ++_version;
        StopPickingMaterial();
        StopClipping();
        _clippingFix = null;
        ++_clippingChoice;
        _isChoosingClipping = false;
        _unfixedSlots.Clear();
        _snapshotPath = null;
        _adjustments = LookAdjustments.None;
        _adjustmentNotes = null;
        ForgetBodyLook();
        _reader = null;
        _chosenLook = null;
        _looks = [];
        ForgetAnimator();
        ForgetModel();
        ForgetBackground();
        ForgetGameView();
        ForgetStamps();
        _pictureColors?.Forget();
        _lookColors?.Forget();
        // Its window is closed now, too.
        DiscardPhoto();
        _isLoading = false;
        _renderer?.Dispose();
        _renderer = null;
    }
}
