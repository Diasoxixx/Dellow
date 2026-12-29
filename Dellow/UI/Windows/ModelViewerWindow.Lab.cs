using System.Threading;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Services.Bodies;
using Dellow.Services.ModelViewer;
using Dellow.Services.LookTools;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The outfit lab: puts pieces of all snapshots on the shown character, and shows the result right away. </summary>
public sealed partial class ModelViewerWindow
{
    private const float LabPanelWidth = 300f;
    private const string LabSavePopupId = "Save outfit##ModelViewer";
    private const string OwnPieceName = "Their own";
    private const string NoPieceName = "Nothing";

    private static readonly (RaceConversionParts Part, string Name)[] LabParts =
    [
        (RaceConversionParts.Head, "Head"), (RaceConversionParts.Body, "Body"), (RaceConversionParts.Hands, "Hands"),
        (RaceConversionParts.Legs, "Legs"), (RaceConversionParts.Feet, "Feet"),
        (RaceConversionParts.Accessories, "Accessories"), (RaceConversionParts.Weapons, "Weapons"),
        (RaceConversionParts.Hair, "Hair"), (RaceConversionParts.Tail, "Tail"),
        (RaceConversionParts.Eyes, "Eyes"), (RaceConversionParts.Makeup, "Makeup"), (RaceConversionParts.Tattoos, "Tattoos")
    ];

    private readonly OutfitLabComposer _labComposer;
    private readonly OutfitLabCatalog _labCatalog;

    // The character that the outfit is for. Without one, the lab is closed.
    private Snapshot? _labCharacter;
    // From the first to the last one that was picked.
    private List<OutfitLabChoice> _labChoices = [];
    private readonly StepHistory<List<OutfitLabChoice>> _labHistory = new((first, second) => first.SequenceEqual(second));
    private IReadOnlyList<OutfitLabSource> _labSources = [];
    // The snapshots that have something for each part, for the sources and the character next to them.
    private readonly Dictionary<RaceConversionParts, List<OutfitLabSource>> _labOffers = [];
    private IReadOnlyList<OutfitLabSource>? _labOffersSources;
    private string? _labOffersCharacter;
    // The list of the main window that the sources were read for. It is replaced after every change to a snapshot.
    private IReadOnlyList<Luna.IFileSystemData<Snapshot>> _labSnapshots = [];
    private bool _isReadingLabSources;
    private Task _labSourcesTask = Task.CompletedTask;
    private int _labSourcesVersion;
    private bool _labChanged;
    // What is shown, or null while that is still being put together.
    private OutfitLabLook? _labLook;
    private string? _labError;
    // The one in use still belongs to the look before the last change.
    private bool _isAnimatorOld;
    private float _labWidthChange;
    private string _labFilter = string.Empty;
    private bool _closesLabCombo;
    private string _labName = string.Empty;
    private bool _isSavingLab;
    // Uses the same lock, but nothing is saved to the album.
    private bool _isPreparingSpawn;
    private string? _labSpawnFolder;
    // The files are deeper in the folders than those of the album.
    private const int LongestUnlistedName = 60;
    private int _labSpawnCount;
    private readonly Lock _labSpawnLock = new();

    /// <param name="paused"> Set if the outfit was left for another page, to go on where it was. </param>
    private void OpenLab(Snapshot character, List<OutfitLabChoice>? choices = null, PausedLab? paused = null)
    {
        _labCharacter = character;
        _labChoices = choices ?? [];
        if (paused == null)
            _labHistory.Clear();
        _labWidthChange += LabPanelWidth;
        _labName = string.Empty;
        ReadLabSources();
        // Shows the whole character, because that is what is changed.
        _showsCharacter = true;
        // The same character keeps its version and what was changed about it.
        if (_snapshotPath != character.FullName || paused != null)
            ForgetChanges();
        // Before reading, so that the picture has them.
        if (paused != null)
            (_chosenLook, _adjustments, _labName) = (paused.Look, paused.Adjustments, paused.Name);
        OpenSnapshot(character.FullName);
    }

    private void CloseLab()
    {
        if (_labCharacter == null)
            return;

        ForgetLab();
        _labWidthChange -= LabPanelWidth;
        // The main window may have another one selected by now.
        _snapshotPath = null;
    }

    private void ForgetLab()
    {
        DiscardLabPhoto();
        _labCharacter = null;
        _labChoices = [];
        _labSources = [];
        ++_labSourcesVersion;
        _isReadingLabSources = false;
        _labChanged = false;
        _labLook = null;
        _labError = null;
        _labComposer.Forget();
    }

    private void DrawLabButton(Snapshot snapshot)
    {
        var isOpen = _labCharacter != null;
        var problem = GetUnsavedProblem(snapshot);
        if (UiHelpers.ButtonEx(isOpen ? "Close outfit lab" : "Outfit lab", isOpen
                ? "Go back to the look. An outfit that you did not save is lost."
                : problem ?? "Build a new look on this character from pieces of all your looks.", default, problem != null))
        {
            if (isOpen)
                CloseLab();
            else
                OpenLab(snapshot);
        }
    }

    /// <summary> Makes room for the panel instead of making the picture smaller. </summary>
    private void ResizeForLab()
    {
        if (_labWidthChange == 0f)
            return;

        var size = ImGui.GetWindowSize();
        ImGui.SetWindowSize(size with { X = Math.Max(size.X + _labWidthChange * ImGuiHelpers.GlobalScale, 1f) });
        _labWidthChange = 0f;
    }

    private void DrawLabPanel()
    {
        UpdateLabSources();
        using var id = ImRaii.PushId("Lab");
        Im.Text("Outfit lab"u8);
        var iconWidth = ImGui.GetFrameHeight();
        ImGui.SameLine(ImGui.GetContentRegionMax().X - iconWidth * 4f - ImGui.GetStyle().ItemSpacing.X * 3f);
        DrawLabHistory(RaceConversionParts.Outfit);
        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Eraser, "Give the character back everything of their own",
                disabled: _labChoices.Count == 0))
            ChangeLab([]);
        ImGui.Separator();

        // The buttons below stay in view when the parts do not fit.
        var footer = ImGui.GetFrameHeightWithSpacing() * 2f + ImGui.GetTextLineHeightWithSpacing() * 2f;
        using (var parts = ImRaii.Child("Parts", new Vector2(0f, -footer), false))
        {
            if (parts)
            {
                DrawLabPart(RaceConversionParts.Outfit, "Whole outfit");
                ImGui.Separator();
                foreach (var (part, name) in LabParts)
                    if (part != RaceConversionParts.Tail || GetLabSource(_labCharacter!.FullName)?.Pieces.ContainsKey(part) == true)
                        DrawLabPart(part, name);
            }
        }

        ImGui.Separator();
        DrawLabStatus();
        DrawLabActions();
    }

    /// <param name="part"> One of the parts, or the outfit for all pieces of it at once. </param>
    private void DrawLabPart(RaceConversionParts part, string name)
    {
        using var id = ImRaii.PushId((int)part);
        var isOutfit = part == RaceConversionParts.Outfit;
        var choice = GetLabChoice(part);
        var offers = GetLabOffers(part);
        var buttonWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X;

        Im.Text(name);
        // Without this, it would look as if picking a piece did nothing.
        if (GetViewerParts(part) is { Length: > 0 } viewerParts && viewerParts.All(_hiddenParts.Contains))
        {
            ImGui.SameLine();
            ImGui.TextDisabled("(hidden)");
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover("Turn it on with the Parts button to see it. It is still part of the outfit.");
        }

        if (UiHelpers.IconButton(FontAwesomeIcon.ChevronLeft, "Previous look", disabled: offers.Count == 0))
            StepLabPart(part, offers, choice, -1);
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth);
        var source = choice?.SnapshotPath is { } path ? GetLabSource(path) : null;
        var preview = choice == null
            ? isOutfit && GetLabParts(part).Any(item => GetLabChoice(item) != null) ? "Mixed" : OwnPieceName
            : choice.SnapshotPath == null ? NoPieceName
            : isOutfit ? source?.Name ?? Path.GetFileName(choice.SnapshotPath)
            : source?.Pieces.GetValueOrDefault(part) ?? Path.GetFileName(choice.SnapshotPath);
        DrawLabCombo(part, preview, choice, offers);
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        if (UiHelpers.IconButton(FontAwesomeIcon.ChevronRight, "Next look", disabled: offers.Count == 0))
            StepLabPart(part, offers, choice, 1);
    }

    private void DrawLabCombo(RaceConversionParts part, string preview, OutfitLabChoice? choice,
        IReadOnlyList<OutfitLabSource> offers)
    {
        using (var combo = ImRaii.Combo("##Piece", preview, ImGuiComboFlags.HeightLargest))
        {
            if (combo)
            {
                _closesLabCombo = false;
                DrawLabOffers(part, choice, offers);
                if (_closesLabCombo)
                    ImGui.CloseCurrentPopup();
                return;
            }
        }

        if (!ImGui.IsItemHovered())
            return;

        var own = GetLabSource(_labCharacter!.FullName)?.Pieces.GetValueOrDefault(part);
        Im.Tooltip.OnHover(choice switch
        {
            null when part == RaceConversionParts.Outfit => "Takes all gear, accessories and weapons from one look.",
            null => own ?? "The character has nothing here.",
            { SnapshotPath: { } path } => $"{preview}\nFrom {Path.GetFileName(path)}{GetRaceNote(GetLabSource(path))}",
            _ => "Nothing is worn here."
        });
    }

    private void DrawLabOffers(RaceConversionParts part, OutfitLabChoice? choice, IReadOnlyList<OutfitLabSource> offers)
    {
        if (ImGui.IsWindowAppearing())
        {
            _labFilter = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(360f * scale);
        ImGui.InputTextWithHint("##Filter", "Search for a piece, a look or a #tag...", ref _labFilter, 64);
        using var list = ImRaii.Child("##Offers", new Vector2(360f, 320f) * scale, false);
        if (!list)
            return;

        if (_labFilter.Length == 0)
        {
            if (ImGui.Selectable(OwnPieceName, choice == null))
                Pick(null, true);
            if (CanBeEmpty(part) && ImGui.Selectable(NoPieceName, choice is { SnapshotPath: null }))
                Pick(null, false);
            ImGui.Separator();
        }

        foreach (var (index, offer) in offers.Index())
        {
            var piece = part == RaceConversionParts.Outfit ? null : offer.Pieces.GetValueOrDefault(part);
            if (_labFilter.Length > 0 && !IsInMixSearch(offer, part, _labFilter))
                continue;

            using var id = ImRaii.PushId(index);
            var isSelected = string.Equals(choice?.SnapshotPath, offer.Path, StringComparison.OrdinalIgnoreCase);
            if (ImGui.Selectable(piece ?? offer.Name, isSelected))
                Pick(offer.Path, false);
            if (ImGui.IsItemHovered())
            {
                var text = string.Join('\n', new[] { $"{offer.Name}{GetRaceNote(offer)}", BodyMatchUi.Describe(GetBodyMatch(offer.Path, part)) }
                    .Where(line => line.Length > 0));
                _mainWindow.PreviewCache.DrawTooltip(offer.Path, text);
            }

            if (piece == null)
                continue;

            using var indent = ImRaii.PushIndent();
            ImGui.TextDisabled(offer.Name);
        }

        return;

        void Pick(string? path, bool isOwn)
        {
            SetLabPart(part, path, isOwn);
            // The list is in a window of its own inside of the popup.
            _closesLabCombo = true;
        }
    }

    private void DrawLabStatus()
    {
        if (_isReadingLabSources)
            UiHelpers.DrawLoadingText("Looking through your looks...");
        else if (_labError != null)
            ImGui.TextWrapped(_labError);
        else if (GetLabNotes() is { Count: > 0 } notes)
        {
            UiHelpers.DrawStatusIcon(FontAwesomeIcon.ExclamationTriangle, new Vector4(1f, 0.75f, 0.2f, 1f));
            ImGui.SameLine();
            // Not all of them are about something that is missing, such as makeup that was made for another face.
            ImGui.TextWrapped(notes.Count == 1
                ? "There is a note about the outfit. Hover to read it."
                : $"There are {notes.Count} notes about the outfit. Hover to read them.");
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover(string.Join('\n', notes));
        }
        else
            ImGui.TextDisabled(_labPhoto != null ? "Your photo is added when you save." : "Your saved looks are not changed.");
    }

    /// <summary> Also what happened to the body that was chosen, since the choices for it can be out of view. </summary>
    private IReadOnlyList<string> GetLabNotes()
        => _labLook == null ? []
            : [.. _labLook.Problems, .. _adjustmentNotes?.BodyResult?.Problems ?? [], .. _bodyNote == null ? [] : new[] { _bodyNote }];

    private void DrawLabActions()
    {
        var problem = GetLabProblem();
        var width = new Vector2(ImGui.GetContentRegionAvail().X, 0f);
        if (UiHelpers.ButtonEx("Save as new look...", problem ?? "Keep this look in your list.", width, problem != null))
        {
            if (_labName.Length == 0)
                _labName = GetFreeLabName($"{_labCharacter!.Name} outfit");
            ImGui.OpenPopup(LabSavePopupId);
        }

        DrawSavePopup(LabSavePopupId, problem, ShownLabLook, "Outfit lab");

        DrawWearButton(problem, () => ShownLabLook!, width);
        var spawnProblem = problem ?? GetSpawnProblem();
        if (UiHelpers.ButtonEx("Spawn in GPose", spawnProblem ?? "Spawn a new actor with Brio that wears this, without saving it.",
                width, spawnProblem != null))
            SpawnLab(ShownLabLook!);
    }

    private string? GetLabProblem()
        => _labChoices.Count == 0 ? "Pick at least one piece first."
            : _labError != null ? "The outfit could not be put together."
            : _labLook == null || _labChanged || _isLoading || _isUpdatingParts ? "The outfit is still being put together."
            : _isSavingLab ? _isPreparingSpawn ? "The outfit is being prepared for GPose..." : "The outfit is being saved..."
            // The height would be missing in the saved look.
            : _isMeasuringHeels ? "The shoes are being measured..."
            : _isChoosingClipping ? "The gear is being changed..."
            : null;

    private string? GetSpawnProblem()
        => !PluginUtil.IsInGpose() ? "Enter GPose first."
            : !_dellow.IpcManager.CanSpawnBrioActors() ? "Brio is not loaded, or it is too old to spawn actors for Dellow."
            : _mainWindow.IsLoadingSnapshot ? "Another look is being loaded..."
            : null;

    /// <summary> Puts something on that is not saved. Draws nothing if nobody can wear looks right now. </summary>
    /// <returns> Whether the button is there. </returns>
    private bool DrawWearButton(string? problem, Func<OutfitLabLook> getLook, Vector2 size = default)
    {
        if (_mainWindow.GetWearerName() is not { } wearer)
            return false;

        problem ??= _mainWindow.IsLoadingSnapshot ? "Another look is being loaded..." : null;
        if (AlbumUi.Button("Wear it", FontAwesomeIcon.Download, problem ?? $"Put this on {wearer} without saving it. \"Go back\" at the bottom of the album takes it off again.",
                size, disabled: problem != null))
            SpawnLab(getLook(), true);
        return true;
    }

    /// <param name="source"> What made the look, for the description of the snapshot. </param>
    private void DrawSavePopup(string popupId, string? problem, OutfitLabLook? look, string source)
    {
        using var popup = ImRaii.Popup(popupId);
        if (!popup)
            return;

        Im.Text("Name of the new look"u8);
        ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
        Im.Input.Text("##LabName", ref _labName);
        problem ??= _mainWindow.GetNewSnapshotNameProblem(_labName);
        if (!UiHelpers.ButtonEx("Save", problem ?? "Create the new look.", new Vector2(120f * ImGuiHelpers.GlobalScale, 0f), problem != null))
            return;

        SaveLab(look!, _labName.Trim(), source);
        ImGui.CloseCurrentPopup();
    }

    private void SaveLab(OutfitLabLook look, string name, string source)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        _isSavingLab = true;
        var photo = _labPhoto;
        _labPhoto = null;
        var character = _labCharacter?.FullName;
        var choices = _labChoices;
        var addStamps = PrepareStamps();
        _dellow.ExecuteTrackedTask("Saving the outfit", async task =>
        {
            try
            {
                look = await addStamps(look).ConfigureAwait(false);
                SnapshotMixResult result;
                using (_dellow.SnapshotFileService.BlockChanges())
                    result = OutfitLabComposer.Save(look, workingDirectory, name, task.Report, source);
                if (photo != null)
                    await SaveLabPhotoAsync(result.SnapshotPath, photo).ConfigureAwait(false);
                photo = null;
                if (result.MissingFileCount > 0)
                    Notify.Warning($"Created '{name}', but {result.MissingFileCount} mod file(s) were already missing from the originals.");
                else
                    Notify.Success($"Created '{name}'.");
                _dellow.InvokeSnapshotsUpdated();
                _dellow.QueueAction(() =>
                {
                    _labName = string.Empty;
                    // The page can be another one by now. Its name is taken after this.
                    if (_pausedLab is { } paused && paused.Name.Trim() == name)
                        _pausedLab = paused with { Name = string.Empty };
                });
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not save the outfit.\n{ex.Message}");
                PluginLog.Error($"[Outfit lab] Could not save '{name}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    _isSavingLab = false;
                    if (photo != null)
                        KeepLabPhoto(photo, character, choices);
                });
            }
        });
    }

    /// <summary> Gives the photo back to an outfit that could not be saved, so that the next try has it. </summary>
    private void KeepLabPhoto(Task<IDalamudTextureWrap> photo, string? character, List<OutfitLabChoice> choices)
    {
        // Only if it still shows the outfit, and there is no newer one.
        if (_labPhoto == null && character != null && _labCharacter?.FullName == character && _labChoices.SequenceEqual(choices))
            _labPhoto = photo;
        else if (_pausedLab is { Photo: null } paused && paused.Character.FullName == character && paused.Choices.SequenceEqual(choices))
            _pausedLab = paused with { Photo = photo };
        else
            SnapshotPreviewService.Discard(photo);
    }

    private static async Task SaveLabPhotoAsync(string snapshotPath, Task<IDalamudTextureWrap> photo)
    {
        try
        {
            await SnapshotPreviewService.SaveAsync(snapshotPath, photo).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Outfit lab] Could not save the photo of '{snapshotPath}': {ex}");
            Notify.Warning($"The look was saved, but its photo was not.\n{ex.Message}");
        }
    }

    /// <summary>
    /// Actors can only load snapshots, so this makes one that is not in the list. Its files have to stay while the actor is
    /// there, so they are only removed when the plugin closes, or after a day.
    /// </summary>
    /// <param name="wears"> Whether the chosen character puts it on, instead of a new actor. </param>
    private void SpawnLab(OutfitLabLook look, bool wears = false)
    {
        var addStamps = PrepareStamps();
        // It is shown to the player, such as in the bar at the bottom.
        var name = _labCharacter != null && _labName.Trim() is { Length: > 0 } own ? own : $"{Path.GetFileName(look.Look.Paths.RootPath)} (changed)";
        SpawnLab(name, () => addStamps(look), wears ? _mainWindow.WearUnsavedLook : null);
    }

    /// <param name="wear"> Puts on the look in this folder, or null to spawn a new actor. </param>
    private void SpawnLab(string name, Func<Task<OutfitLabLook>> create, Action<string>? wear)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        _isSavingLab = true;
        _isPreparingSpawn = true;
        _dellow.ExecuteTrackedTask("Preparing the outfit", async task =>
        {
            try
            {
                var look = await create().ConfigureAwait(false);
                var path = SaveUnlistedLook(look, workingDirectory, name, task.Report);
                _dellow.QueueAction(() =>
                {
                    if (wear != null)
                        wear(path);
                    else
                        _mainWindow.SpawnSnapshot(path);
                });
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not {(wear != null ? "put on" : "spawn")} the outfit.\n{ex.Message}");
                PluginLog.Error($"[Outfit lab] Could not prepare the outfit: {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isSavingLab = _isPreparingSpawn = false);
            }
        });
    }

    /// <summary> Can be called from any thread. </summary>
    /// <returns> The folder of the look. </returns>
    private string SaveUnlistedLook(OutfitLabLook look, string workingDirectory, string name, Action<float> report)
    {
        var path = GetUnlistedPath(workingDirectory, name);
        return OutfitLabComposer.Save(look, Path.GetDirectoryName(path)!, Path.GetFileName(path), report).SnapshotPath;
    }

    /// <summary> Where a look can be saved that is only worn and does not get into the album. Can be called from any thread. </summary>
    /// <param name="name"> What the player sees while somebody wears it. </param>
    internal string GetUnlistedPath(string workingDirectory, string name)
    {
        // Several can be made at the same time.
        lock (_labSpawnLock)
        {
            _labSpawnFolder ??= SnapshotStagingUtil.Create(workingDirectory);
            // Several can have the same name.
            var folder = Path.Combine(_labSpawnFolder, (++_labSpawnCount).ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, PathSanitizer.SanitizeFileSystemName(name.Length > LongestUnlistedName ? name[..LongestUnlistedName] : name, "Outfit"));
        }
    }

    /// <summary> Whether a look is only worn and gets removed when the plugin closes. </summary>
    internal bool IsUnlisted(string path)
        => _labSpawnFolder is { } folder && path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void DeleteLabSpawnFolder()
    {
        if (_labSpawnFolder == null)
            return;

        try
        {
            Directory.Delete(_labSpawnFolder, true);
        }
        catch (Exception ex)
        {
            // What is still in use is removed on another start.
            PluginLog.Debug($"[Outfit lab] Could not remove '{_labSpawnFolder}': {ex.Message}");
        }

        _labSpawnFolder = null;
    }

    private void ReadLabSources()
    {
        var version = ++_labSourcesVersion;
        _labSnapshots = _mainWindow.Snapshots;
        var paths = _labSnapshots.Select(item => item.Value.FullName).ToArray();
        _isReadingLabSources = true;
        var previous = _labSourcesTask;
        _labSourcesTask = Task.Run(async () =>
        {
            IReadOnlyList<OutfitLabSource> sources = [];
            try
            {
                await previous.ConfigureAwait(false);
                sources = await _labCatalog.ReadAsync(paths).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Outfit lab] The snapshots could not be read: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (version != _labSourcesVersion)
                    return;

                _isReadingLabSources = false;
                _labSources = sources;
            });
        });
    }

    /// <summary>
    /// Reads the sources again after the album has changed. The outfit is put together again if a look of it has another name
    /// or is gone, as it would be saved without the files of that look otherwise.
    /// </summary>
    private void UpdateLabSources()
    {
        if (_labCharacter is not { } character || ReferenceEquals(_labSnapshots, _mainWindow.Snapshots))
            return;

        var path = FindLabLook(character.FullName);
        var choices = FindLabChoices(_labChoices);
        _labHistory.Update(choices, FindLabChoices);
        _labComposer.Forget();
        ReadLabSources();
        if (path != character.FullName)
        {
            // Without the character, someone else can still be chosen for the outfit.
            if (path != null)
                (_labCharacter, _snapshotPath) = (new Snapshot(path), path);
            _labChanged = true;
        }

        // Not a step of its own, as the pieces before it are gone.
        if (!choices.SequenceEqual(_labChoices))
            ShowLabChoices(choices);
    }

    /// <summary> The same pieces, without the ones of looks that are gone. </summary>
    private List<OutfitLabChoice> FindLabChoices(IEnumerable<OutfitLabChoice> choices)
        => choices.Select(choice => choice.SnapshotPath is { } path ? choice with { SnapshotPath = FindLabLook(path) ?? string.Empty } : choice)
            .Where(choice => choice.SnapshotPath != string.Empty).ToList();

    /// <summary>
    /// Where a look of the last list is now, or null if it is gone. One with another name still has the time when it was made.
    /// </summary>
    private string? FindLabLook(string path)
    {
        if (Directory.Exists(path))
            return path;

        var time = _labSnapshots.FirstOrDefault(item => item.Value.FullName == path)?.Value.CreatedUtc ?? DateTime.MinValue;
        return time == DateTime.MinValue ? null : _mainWindow.Snapshots.Select(item => item.Value)
            .FirstOrDefault(look => look.CreatedUtc == time && _labSnapshots.All(known => known.Value.FullName != look.FullName))?.FullName;
    }

    private OutfitLabSource? GetLabSource(string path)
        => _labSources.FirstOrDefault(source => string.Equals(source.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary> The snapshots that have something for a part. </summary>
    private List<OutfitLabSource> GetLabOffers(RaceConversionParts part)
    {
        // Every part asks for them in every frame, and the album can be large.
        var character = _labCharacter?.FullName;
        if (!ReferenceEquals(_labOffersSources, _labSources) || _labOffersCharacter != character)
        {
            _labOffers.Clear();
            (_labOffersSources, _labOffersCharacter) = (_labSources, character);
        }

        if (!_labOffers.TryGetValue(part, out var offers))
            _labOffers[part] = offers = _labSources.Where(source => !string.Equals(source.Path, character, StringComparison.OrdinalIgnoreCase)
                && (part.HasFlag(RaceConversionParts.Outfit) || GetLabParts(part).Any(source.Pieces.ContainsKey))).ToList();
        return offers;
    }

    private static IEnumerable<RaceConversionParts> GetLabParts(RaceConversionParts parts)
        => LabParts.Select(item => item.Part).Where(part => parts.HasFlag(part));

    // Characters always hold a weapon, and hair has a style without any.
    private static bool CanBeEmpty(RaceConversionParts parts)
        => (parts & (RaceConversionParts.Weapons | RaceConversionParts.Hair | RaceConversionParts.Tail | RaceConversionParts.Paint)) == 0;

    /// <summary> What a look can give of several parts. Not everyone has a tail. </summary>
    private RaceConversionParts GetTakenParts(RaceConversionParts parts, string path)
        => parts.HasFlag(RaceConversionParts.Tail) && GetLabSource(path)?.Pieces.ContainsKey(RaceConversionParts.Tail) != true
            ? parts & ~RaceConversionParts.Tail
            : parts;

    private string GetRaceNote(OutfitLabSource? source)
        => source != null && GetLabSource(_labCharacter!.FullName) is { } character && source.Race != character.Race
            ? $"\nMade for {source.Race.ToName()}, and fitted to this character."
            : string.Empty;

    /// <summary> What was picked. For several parts, only if that is the same for all of them. </summary>
    private OutfitLabChoice? GetLabChoice(RaceConversionParts parts)
    {
        OutfitLabChoice? result = null;
        foreach (var (index, part) in GetLabParts(parts).Index())
        {
            if (_labChoices.Find(choice => choice.Part == part) is not { } choice
                || (index > 0 && choice.SnapshotPath != result!.SnapshotPath))
                return null;
            result = choice;
        }

        return result;
    }

    private void StepLabPart(RaceConversionParts part, List<OutfitLabSource> offers, OutfitLabChoice? choice, int step)
    {
        // The own piece of the character is between the last and the first one.
        var index = choice?.SnapshotPath is { } path
            ? offers.FindIndex(offer => string.Equals(offer.Path, path, StringComparison.OrdinalIgnoreCase)) + 1
            : 0;
        var next = (index + step + offers.Count + 1) % (offers.Count + 1);
        SetLabPart(part, next == 0 ? null : offers[next - 1].Path, next == 0);
    }

    private void SetLabPart(RaceConversionParts parts, string? snapshotPath, bool isOwn)
    {
        var changed = GetLabParts(parts).ToArray();
        var choices = _labChoices.Where(choice => !changed.Contains(choice.Part)).ToList();
        if (!isOwn)
            choices.AddRange(changed.Select(part => new OutfitLabChoice(part, snapshotPath)));
        if (!choices.SequenceEqual(_labChoices))
            ChangeLab(choices);
    }

    private void ChangeLab(List<OutfitLabChoice> choices)
    {
        _labHistory.Add(_labChoices);
        ShowLabChoices(choices);
    }

    /// <summary> The buttons to go back and forth between the changes, and to pick something by chance. </summary>
    /// <param name="randomParts"> One of the parts, or the outfit for all pieces of it. </param>
    /// <param name="followsSearch"> Whether the dice only picks what the search of the Mix page finds. </param>
    private void DrawLabHistory(RaceConversionParts randomParts, bool followsSearch = false)
    {
        if (AlbumUi.IconButton(FontAwesomeIcon.Undo, "Undo the last change of the outfit", disabled: _labCharacter == null || !_labHistory.CanUndo)
            && _labHistory.TryUndo(_labChoices, out var before))
            ShowLabChoices(before);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Redo, "Do it again", disabled: _labCharacter == null || !_labHistory.CanRedo)
            && _labHistory.TryRedo(_labChoices, out var after))
            ShowLabChoices(after);
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Dice, randomParts == RaceConversionParts.Outfit
                    ? "Surprise me: pick every piece of the outfit from a random look.\nWeapons, hair and face stay as they are."
                    : IsSeveralParts(randomParts) ? "Surprise me: pick a random one for each of these parts."
                    : "Surprise me: pick a random one for this place.",
                disabled: !GetOffers(randomParts).Any()))
            PickRandomPieces(randomParts, GetOffers);
        return;

        IEnumerable<OutfitLabSource> GetOffers(RaceConversionParts part)
            => followsSearch ? GetLabOffers(part).Where(IsFoundInMix) : GetLabOffers(part);
    }

    /// <summary> Leaves out what is known not to fit the body, as long as there is something else. </summary>
    private void PickRandomPieces(RaceConversionParts parts, Func<RaceConversionParts, IEnumerable<OutfitLabSource>> getOffers)
    {
        var changed = GetLabParts(parts)
            .Where(part => !parts.HasFlag(RaceConversionParts.Outfit) || part != RaceConversionParts.Weapons).ToArray();
        var choices = _labChoices.Where(choice => !changed.Contains(choice.Part)).ToList();
        foreach (var part in changed)
        {
            var current = GetLabChoice(part);
            var offers = getOffers(part).Where(offer => offer.Path != current?.SnapshotPath).ToList();
            var fitting = offers.Where(offer => GetBodyMatch(offer.Path, part)?.Fitness != BodyFitness.WontFit).ToList();
            if (fitting.Count > 0)
                offers = fitting;
            if (offers.Count > 0)
                choices.Add(new OutfitLabChoice(part, offers[Random.Shared.Next(offers.Count)].Path));
            else if (current != null)
                choices.Add(current);
        }

        if (!choices.SequenceEqual(_labChoices))
            ChangeLab(choices);
    }

    private void ShowLabChoices(List<OutfitLabChoice> choices)
    {
        // It shows the outfit before the change.
        DiscardLabPhoto();
        // The height was measured for the shoes before.
        var hasOtherShoes = choices.Find(IsShoes) != _labChoices.Find(IsShoes);
        var before = _labChoices;
        ConvertAdjustments(adjustments => adjustments with
        {
            HeelHeight = hasOtherShoes ? null : adjustments.HeelHeight,
            // The dyes were tried on the pieces before.
            Dyes = [.. adjustments.Dyes.Where(dye => SnapshotMixer.GetPart(dye.Slot) is var part
                && choices.Find(choice => choice.Part == part) == before.Find(choice => choice.Part == part))]
        });
        _labChoices = choices;
        _labChanged = true;
        return;

        static bool IsShoes(OutfitLabChoice choice)
            => choice.Part == RaceConversionParts.Feet;
    }

    private static ViewerPart[] GetViewerParts(RaceConversionParts part)
        => part switch
        {
            RaceConversionParts.Head => [ViewerPart.Head, ViewerPart.Glasses],
            RaceConversionParts.Body => [ViewerPart.Body],
            RaceConversionParts.Hands => [ViewerPart.Hands],
            RaceConversionParts.Legs => [ViewerPart.Legs],
            RaceConversionParts.Feet => [ViewerPart.Feet],
            RaceConversionParts.Weapons => [ViewerPart.Weapons],
            RaceConversionParts.Hair => [ViewerPart.Hair],
            RaceConversionParts.Tail => [ViewerPart.Tail],
            RaceConversionParts.Accessories =>
                [ViewerPart.Ears, ViewerPart.Neck, ViewerPart.Wrists, ViewerPart.RightRing, ViewerPart.LeftRing],
            _ => []
        };

    /// <summary> Keeps the old picture until the new look is there. Clicks in the meantime are handled together after that. </summary>
    private void UpdateLab()
    {
        _labChanged = false;
        if (GetSnapshot() is not { } character)
            return;

        _labLook = null;
        if (!Directory.Exists(character.FullName))
        {
            _labError = $"{character.Name} is not in your album anymore.";
            return;
        }

        _isUpdatingParts = true;
        var version = ++_version;
        var entry = _chosenLook;
        IReadOnlyList<OutfitLabChoice>? choices = _labCharacter == null ? null : [.. _labChoices];
        var adjustments = GetReadAdjustments();
        _readStamps = adjustments.Stamps;
        var bodies = CreateBodyLibrary(character.FullName);
        var skeletons = _dellow.CreateSkeletonLibrary();
        var shapes = _dellow.LookBodies.GetShapes();
        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                var (reader, look, notes, openBody) = await OpenLabReaderAsync(character.FullName, entry, choices, adjustments, bodies,
                    skeletons, shapes).ConfigureAwait(false);
                Finish(version, () =>
                {
                    _labError = null;
                    _labLook = look;
                    _adjustmentNotes = notes;
                    SetBodyLook(entry, choices, openBody);
                    _reader = reader;
                    // One that is opening is for the last look.
                    _isOpeningAnimator = false;
                    _isAnimatorOld = _animator != null;
                    _showsCharacter = true;
                    _isUpdatingParts = true;
                    ReadCharacter(reader, ++_version, _bounds != null);
                });
            }
            catch (Exception ex)
            {
                Finish(version, () =>
                {
                    // The last look is still shown.
                    PluginLog.Error($"[Outfit lab] The outfit could not be put together: {ex}");
                    _labError = $"This does not work: {ex.Message}";
                });
            }
        });
    }

    /// <param name="Notes"> What happened to it, or null if nothing was adjusted. </param>
    /// <param name="OpenBody"> Opens it as it was before its gear was reshaped for another body. </param>
    private sealed record OpenedLook(SnapshotModelReader Reader, OutfitLabLook Look, AdjustedLook? Notes,
        Func<Task<SnapshotModelReader>> OpenBody);

    /// <param name="choices"> The pieces of the outfit lab, or null if it is closed. </param>
    private async Task<OpenedLook> OpenLabReaderAsync(string characterPath, GlamourerHistoryEntry? entry,
        IReadOnlyList<OutfitLabChoice>? choices, LookAdjustments adjustments, BodyLibrary bodies, SkeletonLibrary skeletons, Lazy<IReadOnlyList<KnownBody>> shapes)
    {
        var (looks, shownLook) = await SnapshotModelReader.ReadLooksAsync(characterPath, entry).ConfigureAwait(false);
        var look = choices == null
            ? new OutfitLabLook(await SnapshotMixer.ReadLookAsync(characterPath, shownLook).ConfigureAwait(false), new NewFiles(), [])
            : await _labComposer.ComposeAsync(characterPath, shownLook, choices, skeletons).ConfigureAwait(false);
        var original = look.Look;
        AdjustedLook? adjusted = null;
        if (adjustments != LookAdjustments.None)
        {
            adjusted = await LookAdjuster.ApplyAsync(look, adjustments, Open, adjustments.Bodies.Count > 0 ? shapes.Value : null)
                .ConfigureAwait(false);
            look = adjusted.Look;
        }

        var reader = await Open(look.Look).ConfigureAwait(false);
        return new OpenedLook(reader, look, adjusted, () => adjustments.Bodies.Count > 0 ? Open(original) : Task.FromResult(reader));

        Task<SnapshotModelReader> Open(SnapshotMixer.Look source)
            => SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _changedItemService, source, looks, shownLook, bodies);
    }

    /// <summary>
    /// Another outfit can have other bones. The old one stays and keeps moving until they are read, because the new one would
    /// be twisted without them.
    /// </summary>
    /// <param name="showModel"> Shows the new outfit. </param>
    private void ReplaceAnimator(SnapshotModelReader reader, Action showModel)
    {
        _isAnimatorOld = false;
        var old = _animator!;
        var modelVersion = _version;
        _isUpdatingParts = true;
        _isOpeningAnimator = true;
        var version = _poseVersion;
        var animation = _animation;
        var filePath = _pose?.FilePath;
        BeginPose();
        var previous = _poseTask;
        _poseTask = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            CharacterAnimator? animator = null;
            AnimationEntry[] animations = [];
            AnimationEntry? next = null;
            try
            {
                lock (reader)
                    animator = CharacterAnimator.Open(reader, true);
                animations = Sort(animator.Animations);
                next = animation == null ? null : FindAnimation(animations, animation);
                await (filePath != null ? animator.LoadPoseAsync(filePath) : animator.PlayAsync(next)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Outfit lab] The animations could not be read: {ex}");
                animator = null;
            }

            _dellow.QueueAction(() =>
            {
                FinishPose(false);
                if (_reader != reader)
                    return;

                _isOpeningAnimator = false;
                if (modelVersion != _version)
                {
                    // Something else is shown by now, but the character still needs this later.
                    _isAnimatorOld = _animator == old;
                    return;
                }

                _isUpdatingParts = false;
                showModel();
                // The old one still works, only without the new bones.
                if (animator == null || _animator != old)
                    return;

                _animator = animator;
                _animations = animations;
                ApplyPoseSettings();
                if (version != _poseVersion)
                {
                    StartPose();
                    return;
                }

                _animation = next;
                animator.Time = Math.Min(old.Time, animator.Duration);
                animator.IsPlaying = old.IsPlaying;
                _needsPose = true;
            });
        });
    }
}
