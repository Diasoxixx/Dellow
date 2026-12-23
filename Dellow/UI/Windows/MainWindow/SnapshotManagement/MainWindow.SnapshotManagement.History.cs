using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void SetHistoryEntryDescription(HistoryEntryBase entry, string newDescription)
    {
        var previousDescription = entry.Description;
        entry.Description = newDescription;
        if (!SaveHistory())
        {
            entry.Description = previousDescription;
            Notify.Error("Failed to save the renamed history entry.");
            return;
        }

        Notify.Success("History entry renamed.");
        _historyEntryToRename = null;
    }

    private static readonly (HistorySortMode Mode, FontAwesomeIcon Icon, string Label)[] HistorySortModes =
    [
        (HistorySortMode.NameAscending, FontAwesomeIcon.SortAlphaDown, "Name (A to Z)"),
        (HistorySortMode.NameDescending, FontAwesomeIcon.SortAlphaUpAlt, "Name (Z to A)"),
        (HistorySortMode.DateNewestFirst, FontAwesomeIcon.SortAmountDown, "Date (newest first)"),
        (HistorySortMode.DateOldestFirst, FontAwesomeIcon.SortAmountUpAlt, "Date (oldest first)")
    ];

    private const string LoadPartPopupId = "LoadPartPopup";

    private static readonly (string Label, string Tooltip, SnapshotLoadComponents Components, SnapshotLookPart Part)[]
        LoadParts =
        [
            ("Outfit only",
                "Gear, accessories and weapons with their mods.\nKeeps the current face, hair, body and Customize+.",
                SnapshotLoadComponents.Files | SnapshotLoadComponents.Glamourer, SnapshotLookPart.Outfit),
            ("Character only",
                "Face, hair, body and Customize+ with their mods.\nKeeps the current outfit and weapons.",
                SnapshotLoadComponents.All, SnapshotLookPart.Character),
            ("Mods only",
                "Replaces all current mods with the ones of this entry.\nKeeps the current gear, appearance and Customize+.",
                SnapshotLoadComponents.Files, SnapshotLookPart.All)
        ];

    private readonly List<int> _historyOrder = new();

    private void DrawHistorySortTabButton()
    {
        if (UiHelpers.DrawSortTabButton("HistorySortPopup", "Sort entries", HistorySortModes,
                _historySortMode, out var newMode))
            _historySortMode = newMode;
    }

    private List<int> BuildHistoryOrder<T>(List<T> entries)
        where T : HistoryEntryBase
    {
        _historyOrder.Clear();
        for (var i = 0; i < entries.Count; ++i)
            _historyOrder.Add(i);

        Comparison<int> comparison = _historySortMode switch
        {
            HistorySortMode.DateOldestFirst => (a, b) => CompareTimestamps(entries, a, b),
            HistorySortMode.NameAscending => (a, b) => CompareDescriptions(entries, a, b),
            HistorySortMode.NameDescending => (a, b) => CompareDescriptions(entries, b, a),
            _ => (a, b) => CompareTimestamps(entries, b, a)
        };

        _historyOrder.Sort(comparison);
        return _historyOrder;
    }

    private static int CompareTimestamps<T>(List<T> entries, int a, int b)
        where T : HistoryEntryBase
    {
        var result = string.CompareOrdinal(entries[a].Timestamp, entries[b].Timestamp);
        return result != 0 ? result : a.CompareTo(b);
    }

    private static int CompareDescriptions<T>(List<T> entries, int a, int b)
        where T : HistoryEntryBase
    {
        var result = string.Compare(entries[a].Description, entries[b].Description,
            StringComparison.OrdinalIgnoreCase);
        return result != 0 ? result : CompareTimestamps(entries, a, b);
    }

    private void DrawHistoryList<T>(string type, List<T> entries)
        where T : HistoryEntryBase
    {
        using var child = Im.Child.Begin(
            "HistoryList" + type,
            new Vector2(0, -1),
            false,
            WindowFlags.HorizontalScrollbar
        );
        if (!child)
            return;

        var tableId = $"HistoryTable{type}";
        using var table = Im.Table.Begin(
            tableId,
            2,
            TableFlags.RowBackground | TableFlags.SizingFixedFit
        );
        if (!table)
            return;

        var spacingX = 6f * ImGuiHelpers.GlobalScale;
        var buttonSize = ImGui.GetFrameHeight();
        var buttonCount = GetHistoryButtonCount<T>();
        var controlsWidth = buttonCount * buttonSize + (buttonCount - 1) * spacingX
                            + ImGui.GetStyle().CellPadding.X * 2
                            + 8f * ImGuiHelpers.GlobalScale;

        table.SetupColumn("Description", TableColumnFlags.WidthStretch);
        table.SetupColumn(
            "Controls",
            TableColumnFlags.WidthFixed,
            controlsWidth
        );

        // Comfortable row padding so entries don't feel stacked on top of each other.
        var rowHeight = ImGui.GetFrameHeight() + 16f * ImGuiHelpers.GlobalScale;
        var totalEntries = entries.Count;
        var activeSnapshot = TryGetSelectedActor(out var selectedActor)
            ? _activeSnapshotManager.GetSnapshotForCharacter(selectedActor)
            : null;
        var selectedSnapshotPath = _selectedSnapshot == null ? null : Path.GetFullPath(_selectedSnapshot.FullName);
        var order = BuildHistoryOrder(entries);
        using var clipper = new Im.ListClipper(totalEntries, rowHeight);
        foreach (var row in clipper)
        {
            var i = order[row];
            var entry = entries[i];
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
            ImGui.TableNextColumn();

            var initialY = ImGui.GetCursorPosY();
            var frameHeight = ImGui.GetFrameHeight();
            ImGui.SetCursorPosY(initialY + (rowHeight - frameHeight) / 2f);

            if (_historyEntryToRename == entry)
            {
                var onCommit = () => SetHistoryEntryDescription(entry, _tempHistoryEntryName);
                Action onCancel = () => _historyEntryToRename = null;
                UiHelpers.DrawInlineRename($"rename_{i}", ref _tempHistoryEntryName, onCommit, onCancel);
            }
            else
            {
                var description = entry.Description;
                if (string.IsNullOrEmpty(description))
                    description = "Unnamed Entry";
                Im.Text(description);
            }

            ImGui.TableNextColumn();

            var buttonHeight = ImGui.GetFrameHeight();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (rowHeight - buttonHeight) / 2f);
            DrawHistoryEntryControls(type, entry, activeSnapshot, selectedSnapshotPath);
        }
    }

    private void DrawHistoryEntryControls<T>(string type, T entry, ActiveSnapshot? activeSnapshot,
        string? selectedSnapshotPath)
        where T : HistoryEntryBase
    {
        if (_historyEntryToRename == entry)
            return;

        using var id = ImRaii.PushId(entry.GetHashCode());
        var spacingX = 6f * ImGuiHelpers.GlobalScale;
        var buttonSize = ImGui.GetFrameHeight();
        var buttonCount = GetHistoryButtonCount<T>();
        var totalWidth = buttonCount * buttonSize + (buttonCount - 1) * spacingX;

        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(spacingX, 0));

        var available = ImGui.GetContentRegionAvail().X;
        var startX = ImGui.GetCursorPosX() + Math.Max(0, available - totalWidth);
        ImGui.SetCursorPosX(startX);

        var isApplied = IsHistoryEntryApplied(entry, activeSnapshot, selectedSnapshotPath);
        var loadTooltip = isApplied
            ? "Currently applied to the selected actor. Click to reapply this entry."
            : "Load this entry";
        if (_isSnapshotLoadInProgress)
            loadTooltip = "Another entry is being loaded...";
        var loadDisabled = !_isActorModifiable || _isSnapshotLoadInProgress;
        // Without a selected actor, the entry is loaded onto a new one.
        var spawnsActor = entry is GlamourerHistoryEntry && _objIdxSelected == null && _selectedActorAddress == null
                          && !_isSnapshotLoadInProgress && PluginUtil.IsInGpose();
        var spawnDisabled = !_dellow.ActorSpawner.IsAvailable;
        if (spawnsActor)
            loadTooltip = spawnDisabled
                ? $"Select an actor first.\n{ActorSpawner.UnavailableMessage}"
                : "Spawn an actor with Brio and load this entry onto it.\nSelect an actor to load it onto that one instead.";
        var loadClicked = false;
        if (isApplied)
        {
            // Check (not CheckCircle) stays inside the square icon button cleanly.
            using var appliedColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen);
            loadClicked = UiHelpers.IconButton(FontAwesomeIcon.Check, loadTooltip, default, loadDisabled);
        }
        else
        {
            loadClicked = UiHelpers.IconButton(FontAwesomeIcon.Download, loadTooltip, default,
                spawnsActor ? spawnDisabled : loadDisabled);
        }

        if (loadClicked && spawnsActor)
            LoadHistoryEntryOntoNewActor(entry);
        else if (loadClicked)
            LoadHistoryEntryOntoSelectedActor(entry, entry is CustomizeHistoryEntry
                ? SnapshotLoadComponents.CustomizePlus
                : SnapshotLoadComponents.All);
        ImGui.SameLine();

        if (entry is GlamourerHistoryEntry)
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.CaretDown, "Load only a part of this entry", default,
                    loadDisabled))
                ImGui.OpenPopup(LoadPartPopupId);
            DrawLoadPartPopup(entry, loadDisabled);
            ImGui.SameLine();
        }

        if (
            UiHelpers.IconButton(
                FontAwesomeIcon.Copy,
                "Copy Data to Clipboard",
                default
            )
        )
        {
            var textToCopy = string.Empty;
            if (entry is GlamourerHistoryEntry g)
                textToCopy = g.GlamourerString;
            else if (entry is CustomizeHistoryEntry c)
                textToCopy = c.CustomizeTemplate;

            if (!string.IsNullOrEmpty(textToCopy))
            {
                Im.Clipboard.Set(textToCopy);
                Notify.Info("Copied data to clipboard.");
            }
        }

        ImGui.SameLine();

        var pmpDisabled = _selectedSnapshot == null || _pmpExportManager.IsExporting;
        var pmpTooltip = _pmpExportManager.IsExporting
            ? "An export is already in progress..."
            : "Export this entry's state to a Penumbra Mod Pack (.pmp).";
        if (UiHelpers.IconButton(FontAwesomeIcon.BoxOpen, pmpTooltip, default, pmpDisabled))
        {
            var selectedSnapshot = _selectedSnapshot;
            if (selectedSnapshot != null)
            {
                var defaultName =
                    $"{selectedSnapshot.Name}_{PathSanitizer.SanitizeFileSystemName(entry.Description, "entry")}.pmp";
                var snapshotPath = selectedSnapshot.FullName;
                _dellow.FileDialogManager.SaveFileDialog(
                    "Export PMP for Entry",
                    ".pmp",
                    defaultName,
                    ".pmp",
                    (status, path) =>
                    {
                        if (!status || string.IsNullOrEmpty(path))
                            return;

                        Notify.Info($"Starting PMP export for entry '{entry.Description ?? ""}'...");
                        var mapId = entry is GlamourerHistoryEntry
                            ? entry.FileMapId ?? _selectedSnapshotInfo?.CurrentFileMapId
                            : _selectedSnapshotInfo?.CurrentFileMapId;
                        _dellow.ExecuteTrackedTask("Exporting PMP", task =>
                            _pmpExportManager.SnapshotToPMPAsync(snapshotPath, path, mapId, task.Report));
                    },
                    _dellow.Configuration.WorkingDirectory);
            }
        }

        ImGui.SameLine();

        if (UiHelpers.IconButton(FontAwesomeIcon.Pen, "Rename Entry", default))
        {
            _historyEntryToRename = entry;
            _tempHistoryEntryName = entry.Description ?? "";
            ImGui.SetKeyboardFocusHere(-1);
        }

        ImGui.SameLine();

        var deleteTooltip = _historyDeleteInProgress ? "Another history entry is being deleted..." : "Delete Entry";
        if (UiHelpers.IconButton(FontAwesomeIcon.Trash, deleteTooltip, default, _historyDeleteInProgress))
            _historyEntryToDelete = entry;
    }

    private void DrawLoadPartPopup(HistoryEntryBase entry, bool disabled)
    {
        // The row uses no vertical spacing, which would squeeze the menu.
        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * ImGuiHelpers.GlobalScale);
        using var popup = ImRaii.Popup(LoadPartPopupId);
        if (!popup)
            return;

        using var _ = ImRaii.Disabled(disabled);
        foreach (var (label, tooltip, loadComponents, part) in LoadParts)
        {
            if (ImGui.Selectable(label))
                LoadHistoryEntryOntoSelectedActor(entry, loadComponents, part);
            Im.Tooltip.OnHover(tooltip);
        }
    }

    // Glamourer entries have an additional button to load only a part of them.
    private static int GetHistoryButtonCount<T>()
        where T : HistoryEntryBase
        => typeof(T) == typeof(GlamourerHistoryEntry) ? 6 : 5;

    private void LoadHistoryEntryOntoSelectedActor(HistoryEntryBase entry, SnapshotLoadComponents loadComponents,
        SnapshotLookPart part = SnapshotLookPart.All)
    {
        if (TryGetSelectedActor(out var actor) && _objIdxSelected != null && _selectedSnapshot != null)
            LoadHistoryEntry(actor, _objIdxSelected.Value, _selectedSnapshot.FullName, entry, loadComponents, part);
    }

    private void LoadHistoryEntryOntoNewActor(HistoryEntryBase entry)
    {
        if (_selectedSnapshot == null)
            return;

        var snapshotPath = _selectedSnapshot.FullName;
        RunSnapshotLoad(snapshotPath, async () =>
        {
            if (await _dellow.ActorSpawner.SpawnAsync().ConfigureAwait(false) is not { } actor)
            {
                Notify.Error("Brio could not spawn an actor.");
                return;
            }

            var objIdx = await Svc.Framework.RunOnFrameworkThread(() => (int)actor.ObjectIndex).ConfigureAwait(false);
            _dellow.QueueAction(() =>
            {
                // Selected, so that the next look goes onto the same actor.
                _objIdxSelected = objIdx;
                _selectedActorAddress = actor.Address;
                _actorCacheDirty = true;
                UpdateSelectedActorStateIfNeeded(true);
            });
            await _snapshotApplicationService.LoadSnapshotAsync(actor, objIdx, snapshotPath,
                entry as GlamourerHistoryEntry).ConfigureAwait(false);
            if (_dellow.Configuration.SpreadOutSceneActors)
                await Svc.Framework.RunOnFrameworkThread(_dellow.ActorSpreader.SpreadOut).ConfigureAwait(false);
        });
    }

    private void LoadHistoryEntry(ICharacter actor, int objIdx, string snapshotPath, HistoryEntryBase entry,
        SnapshotLoadComponents loadComponents, SnapshotLookPart part)
        => RunSnapshotLoad(snapshotPath, () => _snapshotApplicationService.LoadSnapshotAsync(actor, objIdx, snapshotPath,
            entry as GlamourerHistoryEntry, entry as CustomizeHistoryEntry, loadComponents, part));

    private void RunSnapshotLoad(string snapshotPath, Func<Task> load)
    {
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask("Loading snapshot", async _ =>
        {
            try
            {
                await load().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not load snapshot: {ex.Message}");
                PluginLog.Error($"Failed to load snapshot '{snapshotPath}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _isSnapshotLoadInProgress = false);
            }
        });
    }

    private static bool IsHistoryEntryApplied(HistoryEntryBase entry, ActiveSnapshot? activeSnapshot,
        string? selectedSnapshotPath)
    {
        if (activeSnapshot == null || selectedSnapshotPath == null)
            return false;

        return entry switch
        {
            GlamourerHistoryEntry => string.Equals(activeSnapshot.GlamourerSnapshotPath, selectedSnapshotPath,
                                         StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(activeSnapshot.GlamourerHistoryTimestamp, entry.Timestamp,
                                         StringComparison.Ordinal),
            CustomizeHistoryEntry => string.Equals(activeSnapshot.CustomizeSnapshotPath, selectedSnapshotPath,
                                         StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(activeSnapshot.CustomizeHistoryTimestamp, entry.Timestamp,
                                         StringComparison.Ordinal),
            _ => false
        };
    }

}
