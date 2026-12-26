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
    private long _nextCharacterRefreshTick;
    private bool _inGpose;
    private bool _canSpawn;
    private RunningTask? _loadTask;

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
        foreach (var character in _actorService.GetSelectableActors())
        {
            // Spawned actors do not always have a name.
            var name = _actorService.GetDisplayName(character);
            var isSelf = character.ObjectIndex == ObjectIndex.GPosePlayer.Index
                         || character.Address == Player.Object?.Address;
            _actors.Add(new GroupSceneActor(character, character.ObjectIndex, name,
                _actorService.IsPerson(character), isSelf));

            var active = _activeSnapshotManager.GetSnapshotForCharacter(character);
            if (active?.GlamourerSnapshotPath is { } path && IsInWorkingDirectory(path))
            {
                // Two looks can be mixed on one character. Dellow does not know that anymore after a restart.
                var entry = _mainWindow.GetWornAsSceneEntry(character, character.ObjectIndex)
                            ?? new GroupSceneEntry { SnapshotName = Path.GetFileName(path), LookTimestamp = active.GlamourerHistoryTimestamp };
                _currentLooks.Add((character.ObjectIndex, entry with { CharacterName = name }));
            }
        }
    }

    private bool IsInWorkingDirectory(string snapshotPath)
        => _dellow.Configuration.IsValid()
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
                _currentLooks.Count == 0
                    ? "Load a look onto at least one character first."
                    : $"Make a scene from the looks that are loaded right now ({_currentLooks.Count} character(s)).",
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

        using var child = ImRaii.Child("SceneList", Vector2.Zero, false);
        if (!child)
            return;

        using var table = ImRaii.Table("Scenes", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit);
        if (!table)
            return;

        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Characters", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("Buttons", ImGuiTableColumnFlags.WidthFixed);

        // A copy, because a scene can be deleted while the list is drawn.
        foreach (var scene in Scenes.ToArray())
        {
            using var id = ImRaii.PushId(scene.Name);
            DrawSceneRow(scene);
        }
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

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(_inGpose
            ? $"{presentCount} of {scene.Entries.Count} looks have an actor"
            : $"{scene.Entries.Count} look(s)");
        var missingCount = scene.Entries.Count(entry => GetMissingLook(entry) != null);
        Im.Tooltip.OnHover(string.Join('\n', scene.Entries.Select((entry, i) => GetMissingLook(entry) is { } missing
            ? $"{missing}: this look is not in your album anymore"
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

    private string? GetMissingLook(GroupSceneEntry entry)
        => entry.LookNames.FirstOrDefault(name => FindSnapshot(name) == null);

    private static string DescribeEntry(GroupSceneEntry entry)
        => entry.Part switch
        {
            SnapshotLookPart.Outfit => $"{entry.SnapshotName} (only the outfit)",
            SnapshotLookPart.Character => $"{entry.SnapshotName} (only the character)",
            _ => string.IsNullOrEmpty(entry.OutfitName) ? entry.SnapshotName : $"{entry.SnapshotName} in the outfit of {entry.OutfitName}"
        };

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
    {
        RefreshCharacters();

        var matches = GroupSceneService.MatchActors(scene.Entries, _actors, !SpawnsMissingActors);
        var targets = new List<GroupSceneTarget>();
        var unusedSnapshots = new List<string>();
        for (var i = 0; i < matches.Length; i++)
        {
            // Copied, so that editing the scene does not change what is being loaded.
            var entry = scene.Entries[i] with { };
            if (matches[i] is { } index)
                targets.Add(new GroupSceneTarget(entry, _actors[index]));
            else if (SpawnsMissingActors)
                targets.Add(new GroupSceneTarget(entry, null));
            else
                unusedSnapshots.Add(entry.SnapshotName);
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
                await _sceneService.LoadAsync(sceneName, targets, unusedSnapshots, task.Report, (actor, parts) =>
                    _dellow.QueueAction(() => _mainWindow.RememberSceneLook(actor.Character, actor.ObjectIndex, parts))).ConfigureAwait(false);
            }
            finally
            {
                _dellow.QueueAction(() => _loadTask = null);
            }
        });
    }
}
