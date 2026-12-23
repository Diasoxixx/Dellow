using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

/// <summary> Lists, edits and loads group scenes. Stays open next to the game while posing. </summary>
public sealed partial class SceneWindow : Window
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
    private readonly ActorSpawner _actorSpawner;

    private readonly List<GroupSceneActor> _actors = [];
    private readonly List<(int ActorIndex, GroupSceneEntry Entry)> _currentLooks = [];
    private long _nextCharacterRefreshTick;
    private bool _inGpose;
    private bool _canSpawn;
    private RunningTask? _loadTask;

    internal SceneWindow(Dellow dellow, MainWindow mainWindow, IActorService actorService,
        IActiveSnapshotManager activeSnapshotManager, GroupSceneService sceneService,
        ActorSpreader actorSpreader, ISnapshotIndexService snapshotIndexService, ActorSpawner actorSpawner)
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
        _actorSpawner = actorSpawner;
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

    private void RefreshCharactersIfNeeded()
    {
        var now = Environment.TickCount64;
        if (now < _nextCharacterRefreshTick)
            return;

        _nextCharacterRefreshTick = now + CharacterRefreshIntervalMs;
        _inGpose = PluginUtil.IsInGpose();
        _canSpawn = _actorSpawner.IsAvailable;
        _actors.Clear();
        _currentLooks.Clear();
        foreach (var character in _actorService.GetSelectableActors())
        {
            // Spawned actors do not always have a name.
            var name = _actorService.GetDisplayName(character);
            var isSelf = character.ObjectIndex == ObjectIndex.GPosePlayer.Index
                         || character.Address == Player.Object?.Address;
            // Spawned copies can share the name of the own character, which would then get their look.
            if (!isSelf && name == Player.Object?.Name.TextValue)
                name = string.Empty;
            _actors.Add(new GroupSceneActor(character, character.ObjectIndex, name,
                _actorService.IsPerson(character), isSelf));

            var active = _activeSnapshotManager.GetSnapshotForCharacter(character);
            if (active?.GlamourerSnapshotPath is { } path && IsInWorkingDirectory(path))
                _currentLooks.Add((character.ObjectIndex, new GroupSceneEntry
                {
                    CharacterName = name,
                    SnapshotName = Path.GetFileName(path),
                    LookTimestamp = active.GlamourerHistoryTimestamp
                }));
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
            _draft = new SceneDraft(null, string.Empty, CreateNewEntries());
        Im.Tooltip.OnHover("Choose the snapshots yourself. In GPose, everyone who is there is added with their snapshot.");

        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Save Current Looks",
                _currentLooks.Count == 0
                    ? "Load a snapshot onto at least one character first."
                    : $"Make a scene from the snapshots that are loaded right now ({_currentLooks.Count} character(s)).",
                default, _currentLooks.Count == 0))
            _draft = new SceneDraft(null, string.Empty, _currentLooks.Select(look => look.Entry));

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

        if (spawnMissing && _inGpose && !_canSpawn)
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
                Im.TextWrapped(ActorSpawner.UnavailableMessage);

        var spreadOut = _dellow.Configuration.SpreadOutSceneActors;
        if (ImGui.Checkbox("Spread out overlapping actors after loading or spawning", ref spreadOut))
        {
            _dellow.Configuration.SpreadOutSceneActors = spreadOut;
            _dellow.Configuration.Save();
        }

        Im.Tooltip.OnHover("Actors that already stand apart stay where you put them. Needs Brio.");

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
        Im.Text(scene.Name);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(_inGpose
            ? $"{presentCount} of {scene.Entries.Count} looks have an actor"
            : $"{scene.Entries.Count} look(s)");
        Im.Tooltip.OnHover(string.Join('\n', scene.Entries.Select((entry, i) => !_inGpose
            ? entry.SnapshotName
            : $"{entry.SnapshotName}: {(matches[i] is { } index ? _actors[index].Label : SpawnsMissingActors ? "will be spawned" : "no actor left")}")));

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
        if (UiHelpers.IconButton(FontAwesomeIcon.Trash, "Delete Scene"))
            ImGui.OpenPopup(DeletePopupId);

        using var popup = ImRaii.Popup(DeletePopupId);
        if (!popup)
            return;

        Im.Text($"Delete the scene '{scene.Name}'? The snapshots are kept.");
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

    private IEnumerable<GroupSceneEntry> CreateNewEntries()
    {
        if (!_inGpose)
            return [new GroupSceneEntry()];

        // Everyone gets the snapshot that is loaded or, failing that, the one that was saved from them. The own character
        // is always there, so it is only added if it has a look. Otherwise it would take the place of a new actor.
        var entries = _actors.Where(actor => actor.IsPerson
                                             && (!actor.IsSelf
                                                 || _currentLooks.Exists(look => look.ActorIndex == actor.ObjectIndex)))
            .Select(actor => _currentLooks.Find(look => look.ActorIndex == actor.ObjectIndex).Entry ?? new GroupSceneEntry
            {
                CharacterName = actor.Name,
                SnapshotName = _snapshotIndexService.FindSnapshotPathForActor(actor.Character) is { } path
                    ? Path.GetFileName(path)
                    : string.Empty
            }).ToArray();
        return entries.Length > 0 ? entries : [new GroupSceneEntry()];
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
        // The list may be a moment old, and object slots get reused.
        _nextCharacterRefreshTick = 0;
        RefreshCharactersIfNeeded();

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

        var sceneName = scene.Name;
        _loadTask = _dellow.ExecuteTrackedTask("Loading scene", async task =>
        {
            try
            {
                await _sceneService.LoadAsync(sceneName, targets, unusedSnapshots, task.Report).ConfigureAwait(false);
            }
            finally
            {
                _dellow.QueueAction(() => _loadTask = null);
            }
        });
    }
}
