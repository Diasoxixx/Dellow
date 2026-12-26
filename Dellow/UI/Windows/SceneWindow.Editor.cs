using Dellow.Common;
using Luna;

namespace Dellow.UI.Windows;

public sealed partial class SceneWindow
{
    private const string CharacterPopupId = "PickCharacter";

    private SceneDraft? _draft;

    private void DrawEditor(SceneDraft draft)
    {
        ImGui.AlignTextToFramePadding();
        Im.Text("Scene name"u8);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        Im.Input.Text("##SceneName", ref draft.Name, "Name of the scene...");
        ImGui.Separator();

        var footerHeight = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y;
        using (var child = ImRaii.Child("SceneRows", new Vector2(0, -footerHeight), false))
        {
            if (child)
            {
                DrawDraftRows(draft);
                if (Im.Button("Add Character"))
                    draft.Rows.Add(CreateRow(new GroupSceneEntry()));
            }
        }

        ImGui.Separator();
        var problem = GetDraftProblem(draft);
        if (UiHelpers.ButtonEx("Save Scene", problem ?? "Save this scene.",
                new Vector2(120f * ImGuiHelpers.GlobalScale, 0), problem != null))
            SaveDraft(draft);

        ImGui.SameLine();
        var loadProblem = problem ?? (!_inGpose ? "Enter GPose to load the scene."
            : _loadTask != null ? "A scene is already being loaded." : null);
        if (UiHelpers.ButtonEx("Save and Load", loadProblem ?? "Save this scene and load it right away.",
                new Vector2(120f * ImGuiHelpers.GlobalScale, 0), loadProblem != null))
            LoadScene(SaveDraft(draft));

        ImGui.SameLine();
        if (Im.Button("Cancel", new Vector2(120f * ImGuiHelpers.GlobalScale, 0)))
            _draft = null;
    }

    private void DrawDraftRows(SceneDraft draft)
    {
        // The rows need the snapshot list, so they are made on the first draw.
        if (draft.PendingEntries is { } entries)
        {
            draft.Rows.AddRange(entries.Select(CreateRow));
            draft.PendingEntries = null;
        }

        using var table = ImRaii.Table("Rows", 4, ImGuiTableFlags.SizingStretchSame);
        if (!table)
            return;

        ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Look", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Version", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##Buttons", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight() * 2f + ImGui.GetStyle().ItemSpacing.X);
        ImGui.TableHeadersRow();

        SceneRow? removed = null;
        SceneRow? copied = null;
        for (var i = 0; i < draft.Rows.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawCharacterInput(draft.Rows[i]);
            ImGui.TableNextColumn();
            DrawSnapshotInput(draft.Rows[i]);
            ImGui.TableNextColumn();
            DrawLookInput(draft.Rows[i]);
            ImGui.TableNextColumn();
            if (UiHelpers.IconButton(FontAwesomeIcon.Clone, "Add another one with the same look"))
                copied = draft.Rows[i];
            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, "Remove this character from the scene"))
                removed = draft.Rows[i];
        }

        if (removed != null)
            draft.Rows.Remove(removed);
        // The same character cannot wear it twice.
        if (copied != null)
            draft.Rows.Insert(draft.Rows.IndexOf(copied) + 1, CreateRow(new GroupSceneEntry
            {
                SnapshotName = copied.SnapshotName, LookTimestamp = copied.LookTimestamp
            }));
    }

    private void DrawCharacterInput(SceneRow row)
    {
        var buttonWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth);
        Im.Input.Text("##Character", ref row.CharacterName, "Anyone");
        Im.Tooltip.OnHover("Optional. If this actor is there, it gets the look. Otherwise anyone who is left or a new actor gets it.");

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.User, "Pick someone who is here"))
            ImGui.OpenPopup(CharacterPopupId);

        using var popup = ImRaii.Popup(CharacterPopupId);
        if (!popup)
            return;

        if (ImGui.Selectable("Anyone", row.CharacterName.Length == 0))
            row.CharacterName = string.Empty;
        foreach (var actor in _actors.Where(actor => actor.Name.Length > 0))
        {
            using var id = ImRaii.PushId(actor.ObjectIndex);
            if (ImGui.Selectable(actor.Name, actor.Name == row.CharacterName))
                row.CharacterName = actor.Name;
        }
    }

    private void DrawSnapshotInput(SceneRow row)
    {
        // The list is rebuilt after every change, so the selection is looked up by name.
        var node = FindSnapshot(row.SnapshotName);
        row.SnapshotCombo.SetSelection(node);
        var isMissing = node == null && row.SnapshotName.Length > 0;
        var preview = isMissing ? $"{row.SnapshotName} (missing)"
            : node == null ? "Select a Look..."
            : row.SnapshotName;
        if (!row.SnapshotCombo.Draw("##Snapshot", preview, ImGui.GetContentRegionAvail().X)
            || row.SnapshotCombo.Selection is not { } selection || selection.Value.Name == row.SnapshotName)
            return;

        row.SnapshotName = selection.Value.Name;
        row.LookTimestamp = null;
        LoadLooks(row);
    }

    private void DrawLookInput(SceneRow row)
    {
        var look = row.Looks.Find(entry => entry.Timestamp == row.LookTimestamp);
        row.LookCombo.SetSelection(look);
        var preview = row.LookTimestamp != null && look == null
            ? row.AreLooksLoaded ? "Deleted version" : "Loading..."
            : row.LookCombo.PreviewLabel;
        using var disabled = ImRaii.Disabled(!row.AreLooksLoaded);
        if (row.LookCombo.Draw("##Look", preview, ImGui.GetContentRegionAvail().X))
            row.LookTimestamp = row.LookCombo.Selection?.Timestamp;
    }

    private IFileSystemData<Snapshot>? FindSnapshot(string name)
        => _mainWindow.Snapshots.FirstOrDefault(item =>
            string.Equals(item.Value.Name, name, StringComparison.OrdinalIgnoreCase));

    private SceneRow CreateRow(GroupSceneEntry entry)
    {
        var row = new SceneRow(entry, new SnapshotCombo(() => _mainWindow.Snapshots, _mainWindow.PreviewCache));
        LoadLooks(row);
        return row;
    }

    private void LoadLooks(SceneRow row)
    {
        var snapshotName = row.SnapshotName;
        row.Looks = [];
        row.AreLooksLoaded = false;
        if (snapshotName.Length == 0)
            return;

        var historyFile = SnapshotPaths
            .From(Path.Combine(_dellow.Configuration.WorkingDirectory, snapshotName)).GlamourerHistoryFile;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            var history = await JsonUtil.DeserializeAsync<GlamourerHistory>(historyFile).ConfigureAwait(false);
            _dellow.QueueAction(() =>
            {
                if (row.SnapshotName != snapshotName)
                    return;

                row.Looks = history?.Entries ?? [];
                row.AreLooksLoaded = true;
            });
        });
    }

    private string? GetDraftProblem(SceneDraft draft)
    {
        var name = draft.Name.Trim();
        if (name.Length == 0)
            return "Enter a name first.";
        if (Scenes.Exists(scene => scene != draft.Scene
                                   && string.Equals(scene.Name, name, StringComparison.OrdinalIgnoreCase)))
            return "A scene with this name already exists.";
        if (draft.Rows.Count == 0)
            return "Add at least one character.";
        return draft.Rows.Exists(row => row.SnapshotName.Length == 0)
            ? "Choose a look in every row, or remove the row."
            : null;
    }

    private GroupScene SaveDraft(SceneDraft draft)
    {
        var scene = draft.Scene;
        if (scene == null)
        {
            scene = new GroupScene();
            Scenes.Add(scene);
        }

        scene.Name = draft.Name.Trim();
        scene.Entries = draft.Rows.Select(row => new GroupSceneEntry
        {
            CharacterName = row.CharacterName.Trim(),
            SnapshotName = row.SnapshotName,
            LookTimestamp = row.LookTimestamp,
            Place = row.Place
        }).ToList();
        Scenes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        _dellow.Configuration.Save();
        _draft = null;
        return scene;
    }

    /// <summary> Keeps an open editor working when a snapshot gets a new name. </summary>
    public void OnSnapshotRenamed(string oldName, string newName)
    {
        foreach (var row in _draft?.Rows ?? [])
            if (string.Equals(row.SnapshotName, oldName, StringComparison.OrdinalIgnoreCase))
            {
                row.SnapshotName = newName;
                LoadLooks(row);
            }
    }

    /// <summary> A scene while it is edited. Nothing is changed until it is saved. </summary>
    private sealed class SceneDraft(GroupScene? scene, string name, IEnumerable<GroupSceneEntry> entries)
    {
        public string Name = name;

        public GroupScene? Scene { get; } = scene;
        public List<SceneRow> Rows { get; } = [];
        public GroupSceneEntry[]? PendingEntries { get; set; } = entries.ToArray();
    }

    private sealed class SceneRow
    {
        public string CharacterName;

        public SceneRow(GroupSceneEntry entry, SnapshotCombo snapshotCombo)
        {
            CharacterName = entry.CharacterName;
            SnapshotName = entry.SnapshotName;
            LookTimestamp = entry.LookTimestamp;
            Place = entry.Place;
            SnapshotCombo = snapshotCombo;
            LookCombo = new HistoryEntryCombo<GlamourerHistoryEntry>(() => Looks, "Newest version");
        }

        public string SnapshotName { get; set; }
        public string? LookTimestamp { get; set; }
        public ScenePlace? Place { get; }
        public List<GlamourerHistoryEntry> Looks { get; set; } = [];
        public bool AreLooksLoaded { get; set; }
        public SnapshotCombo SnapshotCombo { get; }
        public HistoryEntryCombo<GlamourerHistoryEntry> LookCombo { get; }
    }
}
