using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.Bodies;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> The viewer and the outfit lab as pages of the album. While the viewer has a window of its own, they are not there. </summary>
public sealed partial class ModelViewerWindow
{
    private const string PosePopupId = "Pose##ModelViewer";

    private static readonly (RaceConversionParts Part, string Name)[] MixParts =
    [
        (RaceConversionParts.Outfit, "All"), (RaceConversionParts.Head, "Hat"), (RaceConversionParts.Body, "Top"),
        (RaceConversionParts.Hands, "Gloves"), (RaceConversionParts.Legs, "Legs"), (RaceConversionParts.Feet, "Shoes"),
        (RaceConversionParts.Accessories, "Jewelry"), (RaceConversionParts.Weapons, "Weapon"),
        (RaceConversionParts.Hair, "Hair"), (RaceConversionParts.Tail, "Tail"),
        (RaceConversionParts.Eyes, "Eyes"), (RaceConversionParts.Makeup, "Makeup"), (RaceConversionParts.Tattoos, "Tattoos")
    ];

    /// <summary> The outfit while another page is open, with everything that was done for it and is not saved yet. </summary>
    private sealed record PausedLab(Snapshot Character, List<OutfitLabChoice> Choices, GlamourerHistoryEntry? Look,
        LookAdjustments Adjustments, Task<IDalamudTextureWrap>? Photo, string Name);

    private PausedLab? _pausedLab;
    // One or several of them. A click on a photo takes all of these from that look.
    private RaceConversionParts _mixPart = RaceConversionParts.Outfit;
    private int _mixPhotoPage;
    private string _mixFilter = string.Empty;
    private bool _mixShowsOnlyFavorites;
    private object? _mixSnapshots;
    // What the search found, and what it was for. Going through all looks takes too long for every frame.
    private readonly Dictionary<OutfitLabSource, bool> _mixFound = new(ReferenceEqualityComparer.Instance);
    private (object? Snapshots, RaceConversionParts Part, string Filter) _mixFoundFor = (null, RaceConversionParts.None, string.Empty);
    // The folders of the looks. The notes of a look belong to the album and not to the pieces.
    private Dictionary<string, Snapshot> _mixLooks = [];

    /// <summary> Frees the graphics card, but keeps the outfit for the next time. </summary>
    internal void LeavePage()
    {
        if (IsOpen)
            return;

        PauseLab();
        Reset();
    }

    private void PauseLab()
    {
        if (_labCharacter is not { } character)
            return;

        // One from before the viewer had a window of its own is replaced.
        DiscardPausedPhoto();
        _pausedLab = new PausedLab(character, _labChoices, _chosenLook, _adjustments, _labPhoto, _labName);
        // It is kept, not thrown away with the rest.
        _labPhoto = null;
        ForgetLab();
        _snapshotPath = null;
    }

    internal void PrepareViewerPages()
    {
        PauseLab();
        UpdateShown();
    }

    internal void PrepareMixPages(Snapshot? selected)
    {
        if (_labCharacter == null)
        {
            if (_pausedLab is { } lab && (lab.Choices.Count > 0 || lab.Adjustments != LookAdjustments.None)
                                      && FindLabLook(lab.Character.FullName) is { } path)
                ResumeLab(lab, path);
            else if (selected != null)
                OpenLab(selected);
            // What was not taken over is not needed anymore.
            DiscardPausedPhoto();
            _pausedLab = null;
        }

        // Only a window has to make room.
        _labWidthChange = 0f;
        if (_labCharacter != null)
            UpdateShown();
    }

    /// <summary> Whether there are pieces or changes that are not saved. The Mix page goes on with them. </summary>
    private bool HasStartedOutfit
        => _labCharacter != null ? _labChoices.Count > 0 || _adjustments != LookAdjustments.None
            : _pausedLab is { } lab && (lab.Choices.Count > 0 || lab.Adjustments != LookAdjustments.None);

    /// <summary> Lets the Mix page begin with the look that is chosen now, unless an outfit was started. </summary>
    /// <returns> Whether nothing was started. </returns>
    internal bool LeaveEmptyOutfit()
    {
        if (HasStartedOutfit)
            return false;

        CloseLab();
        return true;
    }

    /// <param name="path"> Where the character is now. </param>
    private void ResumeLab(PausedLab lab, string path)
    {
        var choices = FindLabChoices(lab.Choices);
        _labHistory.Update(choices, FindLabChoices);
        var adjustments = lab.Adjustments;
        // The height was measured for shoes that are gone now.
        if (choices.Any(choice => choice.Part == RaceConversionParts.Feet)
            != lab.Choices.Any(choice => choice.Part == RaceConversionParts.Feet))
            adjustments = adjustments with { HeelHeight = null };
        OpenLab(new Snapshot(path), choices, lab with { Adjustments = adjustments });
        // A photo of pieces that are gone does not show the outfit.
        if (choices.Count == lab.Choices.Count)
        {
            _labPhoto = lab.Photo;
            _pausedLab = lab with { Photo = null };
        }
    }

    private void DiscardPausedPhoto()
    {
        if (_pausedLab is not { Photo: { } photo } lab)
            return;

        SnapshotPreviewService.Discard(photo);
        _pausedLab = lab with { Photo = null };
    }

    /// <summary> The left page of the 3D tab: everything that can be set. </summary>
    internal void DrawSettingsPage(Action drawHeader)
    {
        drawHeader();
        if (GetSnapshot() is not { } snapshot)
            return;

        DrawOpenedNote(snapshot);
        using var child = ImRaii.Child("ViewerSettings", Vector2.Zero, false);
        if (!child)
            return;

        if (_looks.Count > 1)
        {
            DrawHeading("Version");
            DrawLookCombo(snapshot);
        }

        DrawHeading("Graphics");
        DrawGraphicsSwitch();
        DrawHeading("Show");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        DrawPieceCombo();
        if (_showsCharacter)
        {
            DrawHeading("Pose");
            DrawPoseRow();
        }

        DrawHeading("Background and light");
        DrawBackgroundButton();
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        if (ImGui.SliderFloat("##Brightness", ref _brightness, 0.3f, 3f, "Light %.1f"))
            _needsDrawing = true;

        DrawHeading("Clipping");
        DrawClippingButton();
        DrawClipping(snapshot);
        DrawAdjustments(snapshot);
        DrawHeading("More");
        if (AlbumUi.Button("Open in its own window", FontAwesomeIcon.ExternalLinkAlt, "Keeps the 3D viewer next to the game."))
            // The other page is still drawn in this frame.
            _dellow.QueueAction(() => IsOpen = true);
        ImGui.SameLine();
        if (AlbumUi.Button("Read again", FontAwesomeIcon.Sync, "Read the look again, for example after saving to it."))
            OpenSnapshot(snapshot.FullName);

        // At the end, as this is only known once the look is there.
        if (HasMaterialNotes)
        {
            DrawHeading("Materials");
            DrawMaterialsButton();
        }

        DrawMaterialsPopup();
    }

    private static void DrawHeading(string text)
    {
        ImGui.Spacing();
        ImGui.TextDisabled(text);
    }

    /// <summary> The right page of the 3D tab. </summary>
    internal void DrawPicturePage()
    {
        if (_snapshotPath == null)
        {
            AlbumUi.DrawMessage("Choose a look on the left to see it in 3D.");
            return;
        }

        DrawViewButtons();
        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Reset the view"))
            ResetView();
        UpdatePose();
        UpdateBackground();
        DrawStatus(true);
        DrawView();
    }

    /// <summary> The left page of the outfit lab: photos of the looks that have the chosen piece. </summary>
    internal void DrawMixPage(Action drawExtraButton)
    {
        UpdateLabSources();
        DellowTheme.DrawTitle("Mix an outfit");
        var buttonWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - buttonWidth * 6f + ImGui.GetStyle().ItemSpacing.X);
        DrawLabHistory(_mixPart, true);
        ImGui.SameLine();
        DrawKeptOutfits();
        ImGui.SameLine();
        drawExtraButton();
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Eraser, "Start over: give the character back everything of their own",
                disabled: _labChoices.Count == 0))
            ChangeLab([]);

        DrawMixCharacterCombo();
        if (_labCharacter is not { } character)
        {
            AlbumUi.DrawMessage("Choose who wears the new outfit first.");
            return;
        }

        var own = GetLabSource(character.FullName);
        if (_mixPart.HasFlag(RaceConversionParts.Tail) && own?.Pieces.ContainsKey(RaceConversionParts.Tail) != true)
            _mixPart = _mixPart == RaceConversionParts.Tail ? RaceConversionParts.Outfit : _mixPart & ~RaceConversionParts.Tail;
        DrawMixParts(own);
        if (_mixPart == RaceConversionParts.None)
        {
            AlbumUi.DrawMessage("Choose at least one part above. You can choose several.");
            return;
        }

        DrawMixChoice(own);
        if (_isReadingLabSources && _labSources.Count == 0)
        {
            UiHelpers.DrawLoadingText("Looking through your looks...");
            return;
        }

        DrawMixSearch();
        DrawMixPhotos(character, own);
    }

    private void DrawMixSearch()
    {
        var name = IsSeveralParts(_mixPart) ? "pieces" : MixParts.First(item => item.Part == _mixPart).Name.ToLowerInvariant();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        if (Im.Input.Text("##MixFilter", ref _mixFilter, _mixPart == RaceConversionParts.Outfit
                ? "Search looks by name, clothes or #tag..."
                : $"Search {name} by name, mod, look or #tag..."))
            _mixPhotoPage = 0;
        Im.Tooltip.OnHover("Also finds your notes. The dice only picks from what is found."u8);
        ImGui.SameLine();
        if (!AlbumUi.IconButton(FontAwesomeIcon.Heart, _mixShowsOnlyFavorites
                    ? "Show all looks"
                    : "Show only pieces of your favorites. The dice only picks from them, too.",
                _mixShowsOnlyFavorites ? AlbumButton.Primary : AlbumButton.Normal))
            return;

        _mixShowsOnlyFavorites ^= true;
        _mixPhotoPage = 0;
    }

    private bool IsFoundInMix(OutfitLabSource offer)
        => (!_mixShowsOnlyFavorites || _mainWindow.IsFavorite(offer.Name))
           && (_mixFilter.Length == 0 || IsInCurrentMixSearch(offer));

    private bool IsInCurrentMixSearch(OutfitLabSource offer)
    {
        var current = ((object?)_mainWindow.MixableLooks, _mixPart, _mixFilter);
        if (_mixFoundFor != current)
        {
            _mixFound.Clear();
            _mixFoundFor = current;
        }

        // Looks that were read again are new objects.
        if (!_mixFound.TryGetValue(offer, out var isFound))
            _mixFound[offer] = isFound = IsInMixSearch(offer, _mixPart, _mixFilter);
        return isFound;
    }

    /// <summary> Whether every word is in the name or the note of a look, or in what it has for a part. </summary>
    private bool IsInMixSearch(OutfitLabSource offer, RaceConversionParts part, string search)
    {
        if (!ReferenceEquals(_mixSnapshots, _mainWindow.MixableLooks))
        {
            _mixSnapshots = _mainWindow.MixableLooks;
            _mixLooks = new Dictionary<string, Snapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var look in _mainWindow.MixableLooks)
                _mixLooks[look.FullName] = look;
        }

        var words = GetLabParts(part).SelectMany(item => new[] { offer.Pieces.GetValueOrDefault(item), offer.Mods.GetValueOrDefault(item) });
        return LookSearch.HasAllWords($"{offer.Name}\n{_mixLooks.GetValueOrDefault(offer.Path)?.Note}\n{string.Join('\n', words)}", search);
    }

    private void DrawMixCharacterCombo()
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("Worn by");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        using var combo = ImRaii.Combo("##MixCharacter", _labCharacter?.Name ?? "Choose a look...", ImGuiComboFlags.HeightLarge);
        if (!combo)
            return;

        foreach (var (index, look) in _mainWindow.MixableLooks.Index())
        {
            using var id = ImRaii.PushId(index);
            var isSelected = look.FullName == _labCharacter?.FullName;
            if (!ImGui.Selectable(look.Name, isSelected) || isSelected)
                continue;

            // Someone else can try on the same outfit. Their own pieces do not have to be picked.
            var choices = _labChoices.Where(choice => choice.SnapshotPath != look.FullName).ToList();
            ForgetLab();
            OpenLab(look, choices);
            _labWidthChange = 0f;
        }
    }

    private void DrawMixParts(OutfitLabSource? own)
    {
        var spacing = 5f * ImGuiHelpers.GlobalScale;
        var isFirst = true;
        foreach (var (part, name) in MixParts)
        {
            if (part == RaceConversionParts.Tail && own?.Pieces.ContainsKey(part) != true)
                continue;

            // A mark shows where something was picked.
            var isChanged = part != RaceConversionParts.Outfit && GetLabChoice(part) != null;
            FontAwesomeIcon? icon = isChanged ? FontAwesomeIcon.Check : null;
            var width = AlbumUi.GetButtonWidth(name, icon) - 6f * ImGuiHelpers.GlobalScale;
            if (!isFirst)
            {
                ImGui.SameLine(0f, spacing);
                if (ImGui.GetContentRegionAvail().X < width)
                    ImGui.NewLine();
            }

            isFirst = false;
            var isChosen = _mixPart.HasFlag(part);
            var isClicked = AlbumUi.Button($"{name}##Part", icon, GetMixPartTooltip(part, isChosen), new Vector2(width, 0f),
                isChosen ? AlbumButton.Primary : AlbumButton.Normal);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                ChooseMixParts(part);
            else if (isClicked)
                ToggleMixPart(part);
        }
    }

    private static bool IsSeveralParts(RaceConversionParts parts)
        => parts != RaceConversionParts.None && !BitOperations.IsPow2((uint)parts);

    private static string GetMixPartTooltip(RaceConversionParts part, bool isChosen)
        => part == RaceConversionParts.Outfit
            ? isChosen
                ? "All clothes, the jewelry and the weapon are chosen.\nClick a part to leave it out, or click here to choose none."
                : "Choose all clothes, the jewelry and the weapon. Hair and face stay as they are."
            : $"{(isChosen ? "Click to leave it out." : "Click to choose it as well.")} A photo changes all parts that are chosen.\nRight-click to choose only this.";

    private void ChooseMixParts(RaceConversionParts parts)
    {
        _mixPart = parts;
        _mixPhotoPage = 0;
        // The words were for another piece.
        if (parts != RaceConversionParts.None)
            _mixFilter = string.Empty;
    }

    private void ToggleMixPart(RaceConversionParts part)
    {
        if (part == RaceConversionParts.Outfit)
        {
            ChooseMixParts(_mixPart.HasFlag(part) ? _mixPart & ~part : _mixPart | part);
            return;
        }

        // While several pieces of one look are on, leaving one out also takes it off, and choosing it puts it on.
        var clothes = _mixPart & RaceConversionParts.Outfit;
        if (IsSeveralParts(clothes) && RaceConversionParts.Outfit.HasFlag(part) && GetLabChoice(clothes) is { SnapshotPath: { } path })
            SetLabPart(part, path, _mixPart.HasFlag(part));
        ChooseMixParts(_mixPart ^ part);
    }

    /// <summary> Says what is worn now, and lets the piece be hidden in the picture. </summary>
    private void DrawMixChoice(OutfitLabSource? own)
    {
        var choice = GetLabChoice(_mixPart);
        var viewerParts = _mixPart == RaceConversionParts.Outfit ? [] : GetLabParts(_mixPart).SelectMany(GetViewerParts).ToArray();
        var isSeveral = IsSeveralParts(_mixPart);
        var hasOwn = GetLabParts(_mixPart).All(part => GetLabChoice(part) == null);
        var buttonWidth = viewerParts.Length > 0 ? ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X : 0f;
        var text = choice switch
        {
            null when _mixPart == RaceConversionParts.Outfit => _labChoices.Count == 0
                ? "Click a photo to try on the whole outfit."
                : "Pieces of several looks. Click a photo to replace all of them.",
            null when isSeveral => hasOwn ? "Click a photo to take these parts from it." : "From several looks. Click a photo to replace these parts.",
            null => $"Now: {own?.Pieces.GetValueOrDefault(_mixPart) ?? "nothing"} (their own)",
            { SnapshotPath: null } => "Now: nothing",
            { SnapshotPath: { } path } when _mixPart == RaceConversionParts.Outfit => $"Now: everything from {Path.GetFileName(path)}",
            { SnapshotPath: { } path } when isSeveral => $"Now: these parts from {Path.GetFileName(path)}",
            { SnapshotPath: { } path } => $"Now: {GetLabSource(path)?.Pieces.GetValueOrDefault(_mixPart)} from {Path.GetFileName(path)}"
        };
        ImGui.AlignTextToFramePadding();
        if (choice is { SnapshotPath: { } chosen } && GetBodyMatch(chosen, _mixPart) is { } match)
        {
            BodyMatchUi.DrawLabel(match);
            ImGui.SameLine();
        }

        ImGui.TextDisabled(AlbumUi.Shorten(text, ImGui.GetContentRegionAvail().X - buttonWidth));
        if (viewerParts.Length == 0)
            return;

        var isHidden = viewerParts.All(_hiddenParts.Contains);
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight());
        if (!AlbumUi.IconButton(isHidden ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, isHidden
                    ? "Hidden in the picture, but still part of the outfit. Click to show it."
                    : "Hide it in the picture. It stays part of the outfit."))
            return;

        if (isHidden)
            _hiddenParts.ExceptWith(viewerParts);
        else
            _hiddenParts.UnionWith(viewerParts);
        _partsChanged = true;
    }

    /// <summary> How a piece of another look goes with the body of the character, or null if that is not known yet. </summary>
    private BodyMatch? GetBodyMatch(string path, RaceConversionParts parts)
    {
        if ((parts & BodyMatchUi.Parts) == 0 || _labCharacter is not { } character
            || _dellow.LookBodies.Get(character.FullName) is not { } wearer)
            return null;

        return _dellow.LookBodies.Get(path) is { } body ? BodyMatchUi.Compare(body, wearer, parts) : null;
    }

    private void DrawMixPhotos(Snapshot character, OutfitLabSource? own)
    {
        var part = _mixPart;
        var isSeveral = IsSeveralParts(part);
        var parts = GetLabParts(part).ToArray();
        var choice = GetLabChoice(part);
        var offers = GetLabOffers(part).Where(IsFoundInMix).ToList();
        // Their own piece and nothing are not what someone searches for.
        var extraCount = _mixFilter.Length > 0 ? 0 : CanBeEmpty(part) ? 2 : 1;
        if (offers.Count + extraCount == 0)
        {
            AlbumUi.DrawMessage(_mixShowsOnlyFavorites
                ? "None of your favorites fits. Press the heart above to search all looks."
                : "Nothing fits to these words.");
            return;
        }

        var noteHeight = isSeveral ? 0f : ImGui.GetTextLineHeight();
        AlbumUi.DrawPhotoPages("MixPhotos", offers.Count + extraCount, ref _mixPhotoPage, noteHeight, (index, size) =>
        {
            if (index == 0 && extraCount > 0)
            {
                var hasOwn = Array.TrueForAll(parts, item => GetLabChoice(item) == null);
                if (AlbumUi.Photo("##Own", OwnPieceName, _mainWindow.PreviewCache.GetTurning(character.FullName), size, hasOwn,
                        note: isSeveral ? string.Empty : own?.Pieces.GetValueOrDefault(part) ?? "Nothing"))
                    SetLabPart(part, null, true);
                _mainWindow.PreviewCache.TurnWhileHovered(character.FullName);
                return;
            }

            if (index < extraCount)
            {
                if (AlbumUi.Photo("##Nothing", NoPieceName, null, size, choice is { SnapshotPath: null }, note: isSeveral ? string.Empty : " "))
                    SetLabPart(part, null, false);
                return;
            }

            var offer = offers[index - extraCount];
            var taken = GetTakenParts(part, offer.Path);
            var isSelected = string.Equals(GetLabChoice(taken)?.SnapshotPath, offer.Path, StringComparison.OrdinalIgnoreCase);
            if (AlbumUi.Photo(offer.Path, offer.Name, _mainWindow.PreviewCache.GetTurning(offer.Path), size, isSelected,
                    _mainWindow.IsFavorite(offer.Name), isSeveral ? string.Empty : offer.Pieces.GetValueOrDefault(part) ?? string.Empty))
                SetLabPart(taken, offer.Path, false);
            _mainWindow.PreviewCache.TurnWhileHovered(offer.Path);
            var match = GetBodyMatch(offer.Path, part);
            if (match != null)
                BodyMatchUi.DrawBadge(match);
            if (!ImGui.IsItemHovered())
                return;

            var mod = isSeveral ? null : offer.Mods.GetValueOrDefault(part);
            var details = string.Join('\n', new[] { GetRaceNote(offer).Trim(), mod == null ? string.Empty : $"Mod: {mod}", BodyMatchUi.Describe(match) }
                .Where(text => text.Length > 0));
            if (details.Length > 0)
                Im.Tooltip.OnHover(details);
        });
    }

    /// <summary> The right page of the outfit lab: the character with the new outfit. </summary>
    internal void DrawMixResultPage()
    {
        if (_labCharacter is not { } character)
            return;

        var spacing = ImGui.GetStyle().ItemSpacing;
        var inGpose = PluginUtil.IsInGpose();
        var wearer = _mainWindow.GetWearerName();
        var saveHeight = 42f * ImGuiHelpers.GlobalScale;
        var footer = ImGui.GetFrameHeightWithSpacing() * (inGpose || wearer != null ? 3f : 2f) + saveHeight + spacing.Y;
        using (var picture = ImRaii.Child("MixPicture", new Vector2(0f, -footer), false,
                   ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            if (picture)
            {
                DrawRepairs(character);
                UpdatePose();
                UpdateBackground();
                // An error of the outfit is shown below the picture.
                if (_isLoading || _isUpdatingParts || _labError == null)
                    DrawStatus();
                DrawView();
            }
        }

        DrawMixViewButtons();
        // The buttons below would not fit if this took more than one line.
        if (_labError is { } error)
        {
            ImGui.TextUnformatted(AlbumUi.Shorten(error, ImGui.GetContentRegionAvail().X));
            Im.Tooltip.OnHover(error);
        }
        else
        {
            DrawLabStatus();
        }

        if (_labName.Length == 0)
            _labName = GetFreeLabName($"{character.Name} outfit");
        const string saveText = "Save as new look";
        var saveWidth = AlbumUi.GetButtonWidth(saveText, FontAwesomeIcon.Check);
        var start = ImGui.GetCursorPos();
        ImGui.SetCursorPosY(start.Y + (saveHeight - ImGui.GetFrameHeight()) / 2f);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - saveWidth - spacing.X);
        Im.Input.Text("##MixName", ref _labName);
        Im.Tooltip.OnHover("The name of the new look."u8);

        var problem = GetLabProblem();
        var saveProblem = problem ?? _mainWindow.GetNewSnapshotNameProblem(_labName);
        ImGui.SetCursorPos(new Vector2(ImGui.GetContentRegionMax().X - saveWidth, start.Y));
        if (AlbumUi.Button(saveText, FontAwesomeIcon.Check, saveProblem ?? "Add this look to your album. The other looks stay as they are.",
                new Vector2(saveWidth, saveHeight), AlbumButton.Primary, saveProblem != null))
            SaveLab(ShownLabLook!, _labName.Trim(), "Outfit lab");

        var width = ImGui.GetContentRegionAvail().X;
        if (inGpose && wearer != null)
            width = (width - spacing.X) / 2f;
        DrawWearButton(problem, () => ShownLabLook!, new Vector2(width, 0f));
        if (!inGpose)
            return;

        if (wearer != null)
            ImGui.SameLine();
        var spawnProblem = problem ?? GetSpawnProblem();
        if (AlbumUi.Button("Spawn in GPose", FontAwesomeIcon.UserPlus,
                spawnProblem ?? "Spawn a new actor with Brio that wears this, without saving it.",
                new Vector2(width, 0f), disabled: spawnProblem != null))
            SpawnLab(ShownLabLook!);
    }

    private string GetFreeLabName(string name)
        => _mainWindow.GetFreeLookName(name);

    private void DrawMixViewButtons()
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = new Vector2((ImGui.GetContentRegionAvail().X - spacing * 5f) / 6f, 0f);
        if (AlbumUi.Button("Parts", FontAwesomeIcon.Tshirt, "Take clothes off or put them back on in the picture", width, disabled: _reader == null))
            ImGui.OpenPopup(PartsPopupId);
        DrawPartsPopup();
        ImGui.SameLine();
        if (AlbumUi.Button("Body", FontAwesomeIcon.Male, "Show the whole body", width, disabled: _bounds == null) && _bounds is { } bounds)
            Focus(bounds);
        ImGui.SameLine();
        if (AlbumUi.Button("Face", FontAwesomeIcon.Smile, "Look at the face", width, disabled: _posedFace == null) && _posedFace is { } face)
        {
            Focus(face);
            Turn(FaceYaw);
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Pose", FontAwesomeIcon.Play, "Choose a pose or an animation", width))
            ImGui.OpenPopup(PosePopupId);
        ImGui.SetNextWindowSize(new Vector2(460f * ImGuiHelpers.GlobalScale, 0f));
        using (var popup = ImRaii.Popup(PosePopupId))
        {
            if (popup)
                DrawPoseRow();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Place", FontAwesomeIcon.Image, "Choose what is behind the character", width))
            OpenBackgroundPopup();
        DrawBackgroundPopup();
        ImGui.SameLine();
        if (AlbumUi.Button("Fix", FontAwesomeIcon.Magic, _isClippingOpen
                    ? "Hide the clipping fixer and the other changes."
                    : "Fix clipping: find skin that comes through the gear in different poses, and reshape the gear.\nThe choices for body and size, hat, shoes and tattoos are here as well.", width,
                _isClippingOpen ? AlbumButton.Primary : AlbumButton.Normal))
            _isClippingOpen ^= true;
    }
}
