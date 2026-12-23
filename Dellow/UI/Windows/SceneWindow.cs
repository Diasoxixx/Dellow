using Dalamud.Interface.Windowing;
using Dellow.Services;
using Dellow.Services.SnapshotManager;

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

    private readonly List<(ICharacter Character, int ObjectIndex)> _characters = [];
    private readonly List<string> _characterNames = [];
    private readonly List<GroupSceneEntry> _currentLooks = [];
    private long _nextCharacterRefreshTick;
    private bool _inGpose;
    private RunningTask? _loadTask;

    internal SceneWindow(Dellow dellow, MainWindow mainWindow, IActorService actorService,
        IActiveSnapshotManager activeSnapshotManager, GroupSceneService sceneService)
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
    }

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
        _characters.Clear();
        _characterNames.Clear();
        _currentLooks.Clear();
        foreach (var character in _actorService.GetSelectableActors())
        {
            var name = _actorService.GetDisplayName(character);
            if (string.IsNullOrEmpty(name))
                continue;

            _characters.Add((character, character.ObjectIndex));
            _characterNames.Add(name);

            var active = _activeSnapshotManager.GetSnapshotForCharacter(character);
            if (active?.GlamourerSnapshotPath is { } path && IsInWorkingDirectory(path))
                _currentLooks.Add(new GroupSceneEntry
                {
                    CharacterName = name,
                    SnapshotName = Path.GetFileName(path),
                    LookTimestamp = active.GlamourerHistoryTimestamp
                });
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
            _draft = new SceneDraft(null, string.Empty, []);
        Im.Tooltip.OnHover("Choose the characters and their snapshots yourself.");

        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Save Current Looks",
                _currentLooks.Count == 0
                    ? "Load a snapshot onto at least one character first."
                    : $"Make a scene from the snapshots that are loaded right now ({_currentLooks.Count} character(s)).",
                default, _currentLooks.Count == 0))
            _draft = new SceneDraft(null, string.Empty, _currentLooks);

        if (_loadTask != null)
        {
            ImGui.SameLine();
            UiHelpers.DrawRunningTask(_loadTask);
        }

        ImGui.Separator();
        if (Scenes.Count == 0)
        {
            Im.TextWrapped(
                "A scene remembers which snapshot goes on which character. Load the looks of your group in GPose and press 'Save Current Looks'. Next time, one click loads them all.");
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
        var matches = GroupSceneService.MatchCharacters(scene.Entries, _characterNames);
        var presentCount = matches.Count(match => match != null);

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text(scene.Name);

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        Im.Text($"{presentCount} of {scene.Entries.Count} here");
        Im.Tooltip.OnHover(string.Join('\n', scene.Entries.Select((entry, i) =>
            $"{entry.CharacterName}: {entry.SnapshotName}{(matches[i] == null ? " (not here)" : string.Empty)}")));

        ImGui.TableNextColumn();
        var problem = !_inGpose ? "Enter GPose to load a scene."
            : _loadTask != null ? "A scene is already being loaded."
            : presentCount == 0 ? "None of the characters in this scene are here."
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

    private void LoadScene(GroupScene scene)
    {
        // The list may be a moment old, and object slots get reused.
        _nextCharacterRefreshTick = 0;
        RefreshCharactersIfNeeded();

        var matches = GroupSceneService.MatchCharacters(scene.Entries, _characterNames);
        var targets = new List<GroupSceneTarget>();
        var absentNames = new List<string>();
        for (var i = 0; i < matches.Length; i++)
        {
            // Copied, so that editing the scene does not change what is being loaded.
            var entry = scene.Entries[i] with { };
            if (matches[i] is { } index)
                targets.Add(new GroupSceneTarget(entry, _characters[index].Character, _characters[index].ObjectIndex));
            else
                absentNames.Add(entry.CharacterName);
        }

        var sceneName = scene.Name;
        _loadTask = _dellow.ExecuteTrackedTask("Loading scene", async task =>
        {
            try
            {
                await _sceneService.LoadAsync(sceneName, targets, absentNames, task.Report).ConfigureAwait(false);
            }
            finally
            {
                _dellow.QueueAction(() => _loadTask = null);
            }
        });
    }
}
