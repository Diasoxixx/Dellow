using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

/// <summary> Lists, edits and loads group scenes. Stays open next to the game while posing. </summary>
public sealed partial class SceneWindow : DellowWindow
{
    private const int CharacterRefreshIntervalMs = 250;
    private const string DeletePopupId = "DeleteScene";
    private const string ShufflePopupId = "ShuffleScene";
    private const float ScenePhotoSize = 44f;
    // With fewer scenes, the search would only be in the way.
    private const int MinimumScenesForSearch = 6;

    private readonly Dellow _dellow;
    private readonly MainWindow _mainWindow;
    private readonly IActorService _actorService;
    private readonly IActiveSnapshotManager _activeSnapshotManager;
    private readonly GroupSceneService _sceneService;

    private readonly ActorSpreader _actorSpreader;
    private readonly ISnapshotIndexService _snapshotIndexService;
    private readonly IIpcManager _ipcManager;

    private readonly List<GroupSceneActor> _actors = [];
    private readonly List<(int ActorIndex, GroupSceneEntry Entry)> _currentLooks = [];
    // Those with an outfit that is not in the album.
    private readonly List<string> _unsavedWearers = [];
    private long _nextCharacterRefreshTick;
    private bool _inGpose;
    private bool _canSpawn;
    private RunningTask? _loadTask;
    private string _sceneSearch = string.Empty;

    internal SceneWindow(Dellow dellow, MainWindow mainWindow, IActorService actorService,
        IActiveSnapshotManager activeSnapshotManager, GroupSceneService sceneService,
        ActorSpreader actorSpreader, ISnapshotIndexService snapshotIndexService, IIpcManager ipcManager)
        : base("Dellow Group Scenes")
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 260),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        _dellow = dellow;
        _mainWindow = mainWindow;
        _actorService = actorService;
        _activeSnapshotManager = activeSnapshotManager;
        _sceneService = sceneService;
        _actorSpreader = actorSpreader;
        _snapshotIndexService = snapshotIndexService;
        _ipcManager = ipcManager;
    }

    private bool SpawnsMissingActors
        => _canSpawn && _dellow.Configuration.SpawnMissingSceneActors;

    private List<GroupScene> Scenes
        => _dellow.Configuration.GroupScenes;

    public override void OnOpen()
        => _nextCharacterRefreshTick = 0;

    public override void Draw()
    {
        RefreshCharactersIfNeeded();
        if (_draft != null)
            DrawEditor(_draft);
        else
            DrawSceneList();
    }

    /// <summary> The list may be a moment old. Object slots get reused, and the memory of an actor that left may not be read. </summary>
    private void RefreshCharacters()
    {
        _nextCharacterRefreshTick = 0;
        RefreshCharactersIfNeeded();
    }

    private void RefreshCharactersIfNeeded()
    {
        var now = Environment.TickCount64;
        if (now < _nextCharacterRefreshTick)
            return;

        _nextCharacterRefreshTick = now + CharacterRefreshIntervalMs;
        _inGpose = PluginUtil.IsInGpose();
        _canSpawn = _ipcManager.CanSpawnBrioActors();
        _actors.Clear();
        _currentLooks.Clear();
        _unsavedWearers.Clear();
        foreach (var character in _actorService.GetSelectableActors())
        {
            // Spawned actors do not always have a name.
            var name = _actorService.GetDisplayName(character);
            var isSelf = character.ObjectIndex == ObjectIndex.GPosePlayer.Index
                         || character.Address == Player.Object?.Address;
            _actors.Add(new GroupSceneActor(character, character.ObjectIndex, name,
                _actorService.IsPerson(character), isSelf));

            var active = _activeSnapshotManager.GetSnapshotForCharacter(character);
            if (active?.GlamourerSnapshotPath is { } path && GetSceneName(path) is { } lookName)
            {
                // Two looks can be mixed on one character. Dellow does not know that anymore after a restart.
                var entry = _mainWindow.GetWornAsSceneEntry(character, character.ObjectIndex)
                            ?? new GroupSceneEntry
                            {
                                SnapshotName = lookName, LookTimestamp = JobLookNames.IsOutfit(lookName) ? null : active.GlamourerHistoryTimestamp
                            };
                _currentLooks.Add((character.ObjectIndex, entry with { CharacterName = name }));
            }
            else if (active?.GlamourerSnapshotPath != null)
            {
                _unsavedWearers.Add(name);
            }
        }
    }

    /// <summary> How a scene writes what is in this folder, or null if a scene cannot remember it. </summary>
    internal string? GetSceneName(string path)
        => IsInWorkingDirectory(path) ? Path.GetFileName(path)
            : _dellow.ModelViewerWindow.GetOutfitOfFolder(path) ?? Path.GetFileName(_mainWindow.GetKeptLook(path));

    private bool IsInWorkingDirectory(string snapshotPath)
        => _dellow.Configuration.HasLookFolder
           && string.Equals(Path.GetDirectoryName(snapshotPath),
               Path.TrimEndingDirectorySeparator(Path.GetFullPath(_dellow.Configuration.WorkingDirectory)),
               StringComparison.OrdinalIgnoreCase);

    private void DrawSceneList()
    {
        if (Im.Button("New Scene"))
        {
            RefreshCharacters();
            _draft = new SceneDraft(null, string.Empty, CreateNewEntries());
        }

        Im.Tooltip.OnHover("Choose the looks yourself. In GPose, everyone who is there is added with their look.");

        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Save Current Looks",
                (_currentLooks.Count == 0
                    ? "Load a look onto at least one character first."
                    : $"Make a scene from the looks that are loaded right now ({_currentLooks.Count} character(s)).")
                + (_unsavedWearers.Count == 0 ? string.Empty
                    : $"\nLeft out: {string.Join(", ", _unsavedWearers)}. A scene can only remember looks of your album and outfits that you keep on the Mix page, so do one of these first."),
                default, _currentLooks.Count == 0))
        {
            RefreshCharacters();
            var places = GetPlaces();
            _draft = new SceneDraft(null, string.Empty, _currentLooks.Select(look => look.Entry with
            {
                Place = places.GetValueOrDefault(look.ActorIndex)
            }));
        }

        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Spread Out Now",
                _inGpose ? "Move actors that stand inside each other next to each other. Needs Brio."
                    : "Enter GPose to move actors.",
                default, !_inGpose || _loadTask != null))
            SpreadOut();

        if (_loadTask != null)
        {
            ImGui.SameLine();
            UiHelpers.DrawRunningTask(_loadTask);
        }

        var spawnMissing = _dellow.Configuration.SpawnMissingSceneActors;
        if (ImGui.Checkbox("Spawn missing actors when loading a scene", ref spawnMissing))
        {
            _dellow.Configuration.SpawnMissingSceneActors = spawnMissing;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Spawns an actor for every look that nobody is there for. Needs Brio.\nYour own character only gets a look if the scene names it. Without this, it is used last.");

        var restorePlaces = _dellow.Configuration.RestoreScenePlaces;
        if (ImGui.Checkbox("Put everyone where they stood", ref restorePlaces))
        {
            _dellow.Configuration.RestoreScenePlaces = restorePlaces;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Scenes remember how the others stand around your own character, so this works anywhere.\n"
                           + "Your own character stays where it is. The button with the pin saves the places again. Needs Brio.");

        var spreadOut = _dellow.Configuration.SpreadOutSceneActors;
        if (ImGui.Checkbox("Spread out overlapping actors", ref spreadOut))
        {
            _dellow.Configuration.SpreadOutSceneActors = spreadOut;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Happens after a scene was loaded or a look was spawned.\nActors that already stand apart stay where you put them. Needs Brio.");

        ImGui.Separator();
        if (Scenes.Count == 0)
        {
            Im.TextWrapped(
                "A scene remembers the looks of a group. Load the looks of your group in GPose and press 'Save Current Looks'. Next time, one click spawns the group and gives everyone their look.");
            return;
        }

        var shown = Scenes.ToArray();
        if (shown.Length >= MinimumScenesForSearch)
        {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            ImGui.InputTextWithHint("##SceneSearch", "Search for a scene, look or character", ref _sceneSearch, 100);
            shown = Array.FindAll(shown, IsInSearch);
            if (shown.Length == 0)
            {
                ImGui.TextDisabled("No scene fits to the search.");
                return;
            }
        }

        using var child = ImRaii.Child("SceneList", Vector2.Zero, false);
        if (!child)
            return;

        using var table = ImRaii.Table("Scenes", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
        if (!table)
            return;

        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Characters", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Buttons", ImGuiTableColumnFlags.WidthFixed);

        // It is a copy, because a scene can be deleted while the list is drawn.
        foreach (var scene in shown)
        {
            using var id = ImRaii.PushId(scene.Name);
            DrawSceneRow(scene);
        }
    }

    private bool IsInSearch(GroupScene scene)
    {
        var text = string.Join(' ', scene.Entries.SelectMany(entry => entry.LookNames.Append(entry.CharacterName)).Prepend(scene.Name));
        return LookSearch.HasAllWords(text, _sceneSearch);
    }

    /// <summary> Draws the photos of the looks below the name. The last one counts those that have no space. </summary>
    private void DrawScenePhotos(GroupScene scene)
    {
        var size = new Vector2(ScenePhotoSize * ImGuiHelpers.GlobalScale);
        var gap = ImGui.GetStyle().ItemInnerSpacing.X;
        var space = Math.Max(1, (int)((ImGui.GetContentRegionAvail().X + gap) / (size.X + gap)));
        var count = scene.Entries.Count <= space ? scene.Entries.Count : space - 1;
        for (var i = 0; i < count; ++i)
        {
            if (i > 0)
                ImGui.SameLine(0f, gap);
            // Only what can be seen is read.
            if (!ImGui.IsRectVisible(size))
            {
                ImGui.Dummy(size);
                continue;
            }

            var entry = scene.Entries[i];
            var look = FindPhotoOwner(entry.SnapshotName);
            AlbumUi.DrawPicture(look == null ? null : _mainWindow.PreviewCache.Get(look), ImGui.GetCursorScreenPos(), size);
            ImGui.Dummy(size);
            _mainWindow.PreviewCache.DrawTooltip(look, entry.CharacterName.Length > 0 ? $"{entry.CharacterName}: {DescribeEntry(entry)}" : DescribeEntry(entry));
        }

        if (count == scene.Entries.Count)
            return;

        if (count > 0)
            ImGui.SameLine(0f, gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled($"+{scene.Entries.Count - count}");
        Im.Tooltip.OnHover(string.Join('\n', scene.Entries.Skip(count).Select(DescribeEntry)));
    }

    private void DrawSceneRow(GroupScene scene)
    {
        var matches = GroupSceneService.MatchActors(scene.Entries, _actors, !SpawnsMissingActors);
        var presentCount = matches.Count(match => match != null);

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        var isCutOff = ImGui.CalcTextSize(scene.Name).X > ImGui.GetContentRegionAvail().X;
        Im.Text(scene.Name);
        if (isCutOff)
            Im.Tooltip.OnHover(scene.Name);
        DrawScenePhotos(scene);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(_inGpose
            ? $"{presentCount} of {scene.Entries.Count} looks have an actor"
            : $"{scene.Entries.Count} look(s)");
        var missingCount = scene.Entries.Count(entry => GetMissingLook(entry) != null);
        Im.Tooltip.OnHover(string.Join('\n', scene.Entries.Select((entry, i) => GetMissingLook(entry) is { } missing
            ? $"{JobLookNames.DescribeLook(missing)}: {(JobLookNames.IsOutfit(missing) ? "you do not keep this outfit anymore, or the look that wears it is gone" : "this look is not in your album anymore")}"
            : !_inGpose ? DescribeEntry(entry)
            : $"{DescribeEntry(entry)}: {(matches[i] is { } index ? _actors[index].Label : SpawnsMissingActors ? "will be spawned" : "no actor left")}")));
        if (missingCount > 0)
        {
            ImGui.SameLine();
            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow);
            Im.Text($"({missingCount} missing)");
            Im.Tooltip.OnHover("Restore the look from the recycle bin or a backup in the settings, or edit the scene and choose another one.");
        }

        ImGui.TableNextColumn();
        var problem = !_inGpose ? "Enter GPose to load a scene."
            : _loadTask != null ? "A scene is already being loaded."
            : presentCount == 0 && !SpawnsMissingActors ? "There is nobody to load the looks onto."
            : null;
        if (UiHelpers.ButtonEx("Load", problem ?? "Load all looks of this scene.",
                new Vector2(80f * ImGuiHelpers.GlobalScale, 0), problem != null))
            LoadScene(scene);

        ImGui.SameLine();
        DrawShuffleButton(scene, problem);

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Pen, "Edit Scene"))
            _draft = new SceneDraft(scene, scene.Name, scene.Entries);

        ImGui.SameLine();
        var hasPlaces = scene.Entries.Exists(entry => entry.Place != null);
        if (UiHelpers.IconButton(FontAwesomeIcon.MapMarkerAlt,
                (hasPlaces ? "This scene knows where everyone stands.\nSave how they stand now instead." : "Save where everyone stands now.")
                + (_inGpose ? string.Empty : "\nEnter GPose for this."), disabled: !_inGpose || presentCount == 0))
            SavePlaces(scene);

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Clone, "Make a new scene that starts like this one"))
            _draft = new SceneDraft(null, GetFreeName(scene.Name), scene.Entries);

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Trash, "Delete Scene"))
            ImGui.OpenPopup(DeletePopupId);

        using var popup = ImRaii.Popup(DeletePopupId);
        if (!popup)
            return;

        Im.Text($"Delete the scene '{scene.Name}'? The looks are kept.");
        if (Im.Button("Delete"))
        {
            Scenes.Remove(scene);
            _dellow.Configuration.Save();
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel"))
            ImGui.CloseCurrentPopup();
    }

    private void DrawShuffleButton(GroupScene scene, string? problem)
    {
        if (scene.Entries.Count < 2)
            problem = "This needs a scene with at least two looks.";
        if (UiHelpers.IconButton(FontAwesomeIcon.Dice, problem ?? "Load it with the looks or outfits swapped at random.\nThe scene itself stays as it is.",
                disabled: problem != null))
            ImGui.OpenPopup(ShufflePopupId);

        using var popup = ImRaii.Popup(ShufflePopupId);
        if (!popup)
            return;

        // The scene could be loading by now.
        using var disabled = ImRaii.Disabled(problem != null);
        if (ImGui.Selectable("Swap the looks"))
            LoadScene(scene, SceneShuffle.MixLooks(scene.Entries, Random.Shared));
        Im.Tooltip.OnHover("Everyone gets the whole look of someone else.");
        using var tooFew = ImRaii.Disabled(scene.Entries.Count(SceneShuffle.HasOutfit) < 2);
        if (ImGui.Selectable("Swap only the outfits"))
            LoadScene(scene, SceneShuffle.MixOutfits(scene.Entries, Random.Shared));
        Im.Tooltip.OnHover("Everyone keeps their character and gets the outfit of someone else.");
    }

    private string? GetMissingLook(GroupSceneEntry entry)
        => entry.LookNames.FirstOrDefault(name => FindPhotoOwner(name) == null);

    /// <summary> The folder of a look, or of the one that wears an outfit. Null if it is gone. </summary>
    private string? FindPhotoOwner(string name)
        => JobLookNames.IsOutfit(name)
            ? _dellow.ModelViewerWindow.FindKeptOutfit(name) is { } outfit ? _dellow.ModelViewerWindow.GetWearer(outfit) : null
            : FindSnapshot(name)?.Value.FullName;

    /// <summary> Keeps the scenes working when an outfit of the Mix page gets a new name. </summary>
    internal void RenameOutfit(string oldName, string newName)
    {
        var (from, to) = (JobLookNames.FromOutfit(oldName), JobLookNames.FromOutfit(newName));
        _sceneService.OnSnapshotRenamed(from, to);
        OnSnapshotRenamed(from, to);
    }

    private static string DescribeEntry(GroupSceneEntry entry)
    {
        var name = JobLookNames.DescribeLook(entry.SnapshotName);
        return entry.Part switch
        {
            SnapshotLookPart.Outfit => $"{name} (only the outfit)",
            SnapshotLookPart.Character => $"{name} (only the character)",
            _ => string.IsNullOrEmpty(entry.OutfitName) ? name : $"{name} in the outfit of {JobLookNames.DescribeLook(entry.OutfitName)}"
        };
    }

    private Dictionary<int, ScenePlace> GetPlaces()
        => _inGpose ? _actorSpreader.GetPlaces(_actors.Select(actor => actor.Character)) : [];

    /// <summary> Those that are not there keep the place that they had. </summary>
    private void SavePlaces(GroupScene scene)
    {
        RefreshCharacters();
        var places = GetPlaces();
        var matches = GroupSceneService.MatchActors(scene.Entries, _actors, !SpawnsMissingActors);
        var count = 0;
        foreach (var (entry, match) in scene.Entries.Zip(matches))
            if (match is { } own && _actors[own].IsSelf)
                entry.Place = null;
            else if (match is { } index && places.TryGetValue(_actors[index].ObjectIndex, out var place))
            {
                entry.Place = place;
                ++count;
            }

        if (count == 0)
        {
            Notify.Error("Nobody else of this scene is there, or your own character is not.");
            return;
        }

        _dellow.Configuration.Save();
        Notify.Success($"Saved the places of {count} character(s) in '{scene.Name}'.");
    }

    /// <summary> For the chat and macros. Has to be called on the main thread. </summary>
    public void LoadSceneByName(string name)
    {
        var found = LookNames.Find(Scenes.ConvertAll(scene => scene.Name), name);
        if (name.Length == 0)
            Notify.Error("Write the name of the scene behind the command.");
        else if (found.Count == 0)
            Notify.Error($"No scene is called '{name}'.");
        else if (found.Count > 1)
            Notify.Error($"Several scenes fit to '{name}':\n{string.Join('\n', found.Take(5))}");
        else if (!PluginUtil.IsInGpose())
            Notify.Error("Enter GPose to load a scene.");
        else if (_loadTask != null)
            Notify.Warning("A scene is already being loaded.");
        else
            LoadScene(Scenes.First(scene => scene.Name == found[0]));
    }

    private string GetFreeName(string name)
    {
        var copy = $"{name} (copy)";
        for (var number = 2; Scenes.Exists(scene => string.Equals(scene.Name, copy, StringComparison.OrdinalIgnoreCase)); ++number)
            copy = $"{name} (copy {number})";
        return copy;
    }

    private IEnumerable<GroupSceneEntry> CreateNewEntries()
    {
        if (!_inGpose)
            return [new GroupSceneEntry()];

        // Everyone gets the snapshot that is loaded or, failing that, the one that was saved from them.
        return _actors.Where(actor => actor.IsPerson).Select(actor =>
            _currentLooks.Find(look => look.ActorIndex == actor.ObjectIndex).Entry ?? new GroupSceneEntry
            {
                CharacterName = actor.Name,
                SnapshotName = _snapshotIndexService.FindSnapshotPathForActor(actor.Character) is { } path
                    ? Path.GetFileName(path)
                    : string.Empty
            });
    }

    private void SpreadOut()
    {
        var result = _actorSpreader.SpreadOut();
        if (result.Failed > 0)
            Notify.Error($"{result.Failed} actor(s) could not be moved. This needs an up to date Brio.");
        else if (result.Moved == 0)
            Notify.Info("Nobody is standing inside someone else.");
        else
            Notify.Success($"Moved {result.Moved} actor(s).");
    }

    private void LoadScene(GroupScene scene)
        => LoadScene(scene, scene.Entries);

    /// <param name="entries"> The ones of the scene, or the same ones with other looks. </param>
    private void LoadScene(GroupScene scene, IReadOnlyList<GroupSceneEntry> entries)
    {
        RefreshCharacters();

        var matches = GroupSceneService.MatchActors(entries, _actors, !SpawnsMissingActors);
        var targets = new List<GroupSceneTarget>();
        var unusedSnapshots = new List<string>();
        for (var i = 0; i < matches.Length; i++)
        {
            // Copied, so that editing the scene does not change what is being loaded.
            var entry = entries[i] with { };
            if (matches[i] is { } index)
                targets.Add(new GroupSceneTarget(entry, _actors[index]));
            else if (SpawnsMissingActors)
                targets.Add(new GroupSceneTarget(entry, null));
            else
                unusedSnapshots.Add(JobLookNames.DescribeLook(entry.SnapshotName));
        }

        Load(scene.Name, targets, unusedSnapshots);
    }

    internal bool IsEditing
        => _draft != null;

    /// <summary> Opens the editor for a new scene with these looks. </summary>
    internal void StartScene(IEnumerable<string> lookNames)
        => _draft = new SceneDraft(null, string.Empty, lookNames.Select(name => new GroupSceneEntry { SnapshotName = name }));

    internal string? GetSpawnProblem()
        => !PluginUtil.IsInGpose() ? "Enter GPose first."
            : !_ipcManager.CanSpawnBrioActors() ? "Brio is not loaded, or it is too old to spawn actors for Dellow."
            : _loadTask != null ? "A scene is already being loaded."
            : null;

    /// <summary> Everyone gets a new actor, no matter who is there. </summary>
    internal void SpawnLooks(IEnumerable<string> lookNames)
        => Load("Chosen looks", lookNames.Select(name => new GroupSceneTarget(new GroupSceneEntry { SnapshotName = name }, null)).ToList(), []);

    private void Load(string sceneName, IReadOnlyList<GroupSceneTarget> targets, IReadOnlyList<string> unusedSnapshots)
    {
        _loadTask = _dellow.ExecuteTrackedTask("Loading scene", async task =>
        {
            try
            {
                await _sceneService.LoadAsync(sceneName, targets, unusedSnapshots, task.Report, _dellow.ModelViewerWindow.CreateOutfitLookAsync, (actor, parts) =>
                    _dellow.QueueAction(() => _mainWindow.RememberSceneLook(actor.Character, actor.ObjectIndex, parts))).ConfigureAwait(false);
            }
            finally
            {
                _dellow.QueueAction(() => _loadTask = null);
            }
        });
    }
}
