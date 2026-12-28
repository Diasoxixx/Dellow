using Dellow.Common;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using Luna;

namespace Dellow.UI.Windows;

public sealed partial class SceneWindow
{
    private const string CharacterPopupId = "PickCharacter";
    private const string PartPopupId = "PickPart";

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
        ImGui.TableSetupColumn("##Buttons", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFrameHeight() * 4f + ImGui.GetStyle().ItemSpacing.X * 3f);
        ImGui.TableHeadersRow();

        SceneRow? removed = null;
        SceneRow? copied = null;
        var raised = 0;
        for (var i = 0; i < draft.Rows.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawCharacterInput(draft.Rows[i]);
            ImGui.TableNextColumn();
            DrawSnapshotInput(draft.Rows[i]);
            DrawPartNote(draft.Rows[i]);
            ImGui.TableNextColumn();
            DrawLookInput(draft.Rows[i]);
            ImGui.TableNextColumn();
            DrawPartInput(draft.Rows[i]);
            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.ArrowUp, "Move this one up. If there are too few actors, the first ones get their look.", default, i == 0))
                raised = i;
            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Clone, "Add another one with the same look"))
                copied = draft.Rows[i];
            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, "Remove this character from the scene"))
                removed = draft.Rows[i];
        }

        if (raised > 0)
            draft.Rows.Reverse(raised - 1, 2);
        if (removed != null)
            draft.Rows.Remove(removed);
        // The same character cannot wear it twice.
        if (copied != null)
            draft.Rows.Insert(draft.Rows.IndexOf(copied) + 1, CreateRow(new GroupSceneEntry
            {
                SnapshotName = copied.SnapshotName, LookTimestamp = copied.LookTimestamp,
                Part = copied.Part, OutfitName = copied.OutfitName, OutfitTimestamp = copied.OutfitTimestamp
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
        var preview = row.SnapshotName.Length == 0 ? "Select a Look..." : GetNameWithState(row.SnapshotName);
        if (!row.SnapshotCombo.Draw("##Snapshot", preview, ImGui.GetContentRegionAvail().X)
            || row.SnapshotCombo.Selection is not { } selection || selection.Value.Name == row.SnapshotName)
            return;

        row.SnapshotName = selection.Value.Name;
        row.LookTimestamp = null;
        LoadLooks(row);
    }

    private void DrawPartInput(SceneRow row)
    {
        if (UiHelpers.IconButton(FontAwesomeIcon.Tshirt, "Put on only a part of the look, or mix it with another one"))
            ImGui.OpenPopup(PartPopupId);

        using var popup = ImRaii.Popup(PartPopupId);
        if (!popup)
            return;

        DrawChoice("The whole look", SnapshotLookPart.All, false, "Face, hair, body, clothes and Customize+.");
        DrawChoice("The whole look in another outfit", SnapshotLookPart.All, true, "Clothes, accessories and weapons come from another look.");
        if (row.OutfitName != null)
        {
            using var indent = ImRaii.PushIndent();
            var node = FindSnapshot(row.OutfitName);
            row.OutfitCombo.SetSelection(node);
            var preview = row.OutfitName.Length == 0 ? "Select a Look..." : GetNameWithState(row.OutfitName);
            if (row.OutfitCombo.Draw("##Outfit", preview, 260f * ImGuiHelpers.GlobalScale)
                && row.OutfitCombo.Selection is { } selection && selection.Value.Name != row.OutfitName)
                (row.OutfitName, row.OutfitTimestamp) = (selection.Value.Name, null);
            if (row.OutfitTimestamp != null)
            {
                ImGui.TextDisabled(HistoryEntryUtil.TryParseTimestamp(row.OutfitTimestamp, out var time)
                    ? $"The version of {time.ToLocalTime():g}"
                    : "An older version");
                ImGui.SameLine();
                if (Im.Button("Use the newest"))
                    row.OutfitTimestamp = null;
            }
        }

        DrawChoice("Only the outfit", SnapshotLookPart.Outfit, false, "Clothes, accessories and weapons. The character stays as it is.");
        DrawChoice("Only the character", SnapshotLookPart.Character, false, "Face, hair, body and Customize+. The clothes stay as they are.");
        DrawKeptOutfitChoice(row);
        return;

        void DrawChoice(string text, SnapshotLookPart part, bool hasOtherOutfit, string tooltip)
        {
            if (ImGui.RadioButton(text, row.Part == part && row.OutfitName != null == hasOtherOutfit))
                (row.Part, row.OutfitName, row.OutfitTimestamp) = (part, hasOtherOutfit ? row.OutfitName ?? string.Empty : null,
                    hasOtherOutfit ? row.OutfitTimestamp : null);
            Im.Tooltip.OnHover(tooltip);
        }
    }

    private void DrawKeptOutfitChoice(SceneRow row)
    {
        var outfits = _dellow.Configuration.KeptOutfits;
        if (outfits.Count == 0)
            return;

        ImGui.Separator();
        ImGui.SetNextItemWidth(260f * ImGuiHelpers.GlobalScale);
        using var combo = ImRaii.Combo("##KeptOutfit", JobLookNames.IsOutfit(row.SnapshotName) ? GetNameWithState(row.SnapshotName) : "Use an outfit from the Mix page...");
        Im.Tooltip.OnHover("Outfits that you keep there with the button with the bookmark. The look that wears it comes with it.");
        if (!combo)
            return;

        foreach (var (index, outfit) in outfits.Index())
        {
            using var id = ImRaii.PushId(index);
            var name = JobLookNames.FromOutfit(outfit.Name);
            if (ImGui.Selectable(outfit.Name, string.Equals(name, row.SnapshotName, StringComparison.OrdinalIgnoreCase)))
            {
                (row.SnapshotName, row.LookTimestamp) = (name, null);
                LoadLooks(row);
            }
        }
    }

    private string GetNameWithState(string name)
        => (JobLookNames.IsOutfit(name) ? name[1..] : name) + (FindPhotoOwner(name) == null ? " (missing)" : string.Empty);

    private void DrawPartNote(SceneRow row)
    {
        var note = row.Part switch
        {
            SnapshotLookPart.Outfit => "Only the outfit",
            SnapshotLookPart.Character => "Only the character",
            _ when row.OutfitName is not { } outfit => null,
            _ when row.OutfitName.Length == 0 => "Choose the other outfit",
            _ => $"Outfit: {GetNameWithState(row.OutfitName)}"
        };
        if (note == null)
            return;

        using var color = ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText);
        Im.Text(AlbumUi.Shorten(note, ImGui.GetContentRegionAvail().X));
        Im.Tooltip.OnHover(note);
    }

    private void DrawLookInput(SceneRow row)
    {
        var look = row.Looks.Find(entry => entry.Timestamp == row.LookTimestamp);
        row.LookCombo.SetSelection(look);
        var preview = JobLookNames.IsOutfit(row.SnapshotName) ? "Outfit you kept"
            : row.LookTimestamp != null && look == null
            ? row.AreLooksLoaded ? "Deleted version" : "Loading..."
            : row.LookCombo.PreviewLabel;
        using var disabled = ImRaii.Disabled(!row.AreLooksLoaded);
        if (row.LookCombo.Draw("##Look", preview, ImGui.GetContentRegionAvail().X))
            row.LookTimestamp = row.LookCombo.Selection?.Timestamp;
    }

    // The looks by name. The list of scenes asks for every look of every scene in each frame.
    private readonly Dictionary<string, IFileSystemData<Snapshot>> _looksByName = new(StringComparer.OrdinalIgnoreCase);
    private object? _namedLooks;

    private IFileSystemData<Snapshot>? FindSnapshot(string name)
    {
        // The album makes a new list for every change.
        var looks = _mainWindow.Snapshots;
        if (!ReferenceEquals(_namedLooks, looks))
        {
            _looksByName.Clear();
            foreach (var look in looks)
                _looksByName.TryAdd(look.Value.Name, look);
            _namedLooks = looks;
        }

        return _looksByName.GetValueOrDefault(name);
    }

    private SceneRow CreateRow(GroupSceneEntry entry)
    {
        var row = new SceneRow(entry, new SnapshotCombo(() => _mainWindow.Snapshots, _mainWindow.PreviewCache),
            new SnapshotCombo(() => _mainWindow.Snapshots, _mainWindow.PreviewCache));
        LoadLooks(row);
        return row;
    }

    private void LoadLooks(SceneRow row)
    {
        var snapshotName = row.SnapshotName;
        row.Looks = [];
        row.AreLooksLoaded = false;
        // Outfits have no versions.
        if (snapshotName.Length == 0 || JobLookNames.IsOutfit(snapshotName))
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
            : draft.Rows.Exists(row => row.OutfitName is { Length: 0 }) ? "Choose the other outfit, or use the whole look."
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
            Place = row.Place,
            Part = row.Part,
            OutfitName = row.OutfitName,
            OutfitTimestamp = row.OutfitTimestamp
        }).ToList();
        Scenes.Sort((a, b) => NaturalComparer.Instance.Compare(a.Name, b.Name));
        _dellow.Configuration.Save();
        _draft = null;
        return scene;
    }

    /// <summary> Keeps an open editor working when a snapshot gets a new name. </summary>
    public void OnSnapshotRenamed(string oldName, string newName)
    {
        foreach (var row in _draft?.Rows ?? [])
        {
            if (string.Equals(row.OutfitName, oldName, StringComparison.OrdinalIgnoreCase))
                row.OutfitName = newName;
            if (string.Equals(row.SnapshotName, oldName, StringComparison.OrdinalIgnoreCase))
            {
                row.SnapshotName = newName;
                LoadLooks(row);
            }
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

        public SceneRow(GroupSceneEntry entry, SnapshotCombo snapshotCombo, SnapshotCombo outfitCombo)
        {
            CharacterName = entry.CharacterName;
            SnapshotName = entry.SnapshotName;
            LookTimestamp = entry.LookTimestamp;
            Place = entry.Place;
            Part = entry.Part;
            OutfitName = string.IsNullOrEmpty(entry.OutfitName) ? null : entry.OutfitName;
            OutfitTimestamp = entry.OutfitTimestamp;
            SnapshotCombo = snapshotCombo;
            OutfitCombo = outfitCombo;
            LookCombo = new HistoryEntryCombo<GlamourerHistoryEntry>(() => Looks, "Newest version");
        }

        public string SnapshotName { get; set; }
        public string? LookTimestamp { get; set; }
        public ScenePlace? Place { get; }
        public SnapshotLookPart Part { get; set; }
        /// <summary> Another look for the outfit. Null without one, and empty until it is chosen. </summary>
        public string? OutfitName { get; set; }
        public string? OutfitTimestamp { get; set; }
        public List<GlamourerHistoryEntry> Looks { get; set; } = [];
        public bool AreLooksLoaded { get; set; }
        public SnapshotCombo SnapshotCombo { get; }
        public SnapshotCombo OutfitCombo { get; }
        public HistoryEntryCombo<GlamourerHistoryEntry> LookCombo { get; }
    }
}
