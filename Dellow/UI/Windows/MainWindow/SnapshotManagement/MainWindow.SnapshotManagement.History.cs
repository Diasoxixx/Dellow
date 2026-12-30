using Dellow.Common;
using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private void SetHistoryEntryDescription(HistoryEntryBase entry, string newDescription)
    {
        _historyEntryToRename = null;
        if (_selectedSnapshot?.FullName is not { } snapshotPath)
            return;

        // The file may have newer entries than the list that is shown.
        var previousEntry = entry with { };
        entry.Description = newDescription;
        _dellow.ExecuteTrackedTask("Renaming entry", async _ =>
        {
            try
            {
                await _snapshotFileService.ChangeSnapshotAsync(snapshotPath, (_, glamourerHistory, customizeHistory) =>
                {
                    var saved = previousEntry is GlamourerHistoryEntry
                        ? glamourerHistory.Entries.Find(other => other == previousEntry)
                        : customizeHistory.Entries.Find(other => other == previousEntry) as HistoryEntryBase;
                    if (saved == null)
                        throw new InvalidDataException("The entry no longer exists.");

                    saved.Description = newDescription;
                }).ConfigureAwait(false);
                Notify.Success("History entry renamed.");
            }
            catch (Exception ex)
            {
                _dellow.QueueAction(() => entry.Description = previousEntry.Description);
                Notify.Error($"Failed to save the renamed history entry.\n{ex.Message}");
                PluginLog.Error($"Failed to rename a history entry of '{snapshotPath}': {ex}");
            }
        });
    }

    private static readonly (HistorySortMode Mode, FontAwesomeIcon Icon, string Label)[] HistorySortModes =
    [
        (HistorySortMode.NameAscending, FontAwesomeIcon.SortAlphaDown, "Name (A to Z)"),
        (HistorySortMode.NameDescending, FontAwesomeIcon.SortAlphaUpAlt, "Name (Z to A)"),
        (HistorySortMode.DateNewestFirst, FontAwesomeIcon.SortAmountDown, "Date (newest first)"),
        (HistorySortMode.DateOldestFirst, FontAwesomeIcon.SortAmountUpAlt, "Date (oldest first)")
    ];

    private const string LoadPartPopupId = "LoadPartPopup";
    private const string ExportEntryPopupId = "ExportEntryPopup";

    private readonly PopupReturn _entryReturn = new();
    private HistoryEntryBase? _exportedEntry;
    private string _entryModName = string.Empty;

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
            if (IsVersionFound(entries[i]))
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
        var result = NaturalComparer.Instance.Compare(entries[a].Description, entries[b].Description);
        return result != 0 ? result : CompareTimestamps(entries, a, b);
    }

    private void DrawHistoryList<T>(string type, List<T> entries)
        where T : HistoryEntryBase
    {
        if (entries.Count == 0)
        {
            AlbumUi.DrawMessage(_selectedSnapshotInfo == null ? "Reading the look..."
                : typeof(T) == typeof(CustomizeHistoryEntry) ? "No Customize+ profile was saved with this look."
                : "This look has no saved version.");
            return;
        }

        if (typeof(T) == typeof(GlamourerHistoryEntry))
            DrawVersionSearch();
        var order = BuildHistoryOrder(entries);
        if (order.Count == 0)
        {
            AlbumUi.DrawMessage(VersionSearch.IsReading ? "Nothing yet. Dellow is still reading what the versions wear..." : "No version fits to your search.");
            return;
        }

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
        var activeSnapshot = TryGetSelectedActor(out var selectedActor)
            ? _activeSnapshotManager.GetSnapshotForCharacter(selectedActor)
            : null;
        var selectedSnapshotPath = _selectedSnapshot == null ? null : Path.GetFullPath(_selectedSnapshot.FullName);
        var photoPath = typeof(T) == typeof(GlamourerHistoryEntry) && _selectedSnapshot is { } look
                                                                          && (_dellow.Configuration.TakesSidesOfAlbum() || LookVersionPhotos.Any(look.FullName))
            ? look.FullName
            : null;
        using var clipper = new Im.ListClipper(order.Count, rowHeight);
        foreach (var row in clipper)
        {
            var i = order[row];
            var entry = entries[i];
            ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
            ImGui.TableNextColumn();

            var initialY = ImGui.GetCursorPosY();
            var frameHeight = ImGui.GetFrameHeight();
            if (photoPath != null && entry is GlamourerHistoryEntry photographed)
            {
                DrawVersionPhoto(photoPath, photographed, rowHeight - ImGui.GetStyle().CellPadding.Y * 2f);
                ImGui.SameLine();
            }

            if (_historyEntryToRename == entry)
            {
                ImGui.SetCursorPosY(initialY + (rowHeight - frameHeight) / 2f);
                var onCommit = () => SetHistoryEntryDescription(entry, _tempHistoryEntryName);
                Action onCancel = () => _historyEntryToRename = null;
                UiHelpers.DrawInlineRename($"rename_{i}", ref _tempHistoryEntryName, onCommit, onCancel);
            }
            else
            {
                var description = entry.Description;
                if (string.IsNullOrEmpty(description))
                    description = "Unnamed Entry";
                var hasTime = DateTime.TryParse(entry.Timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time);
                var lineHeight = ImGui.GetTextLineHeight();
                var x = ImGui.GetCursorPosX();
                var y = initialY + (rowHeight - lineHeight * (hasTime ? 2f : 1f)) / 2f - ImGui.GetStyle().CellPadding.Y;
                ImGui.SetCursorPosY(y);
                var isCutOff = ImGui.CalcTextSize(description).X > ImGui.GetContentRegionAvail().X;
                using (ImRaii.Group())
                {
                    Im.Text(description);
                    if (hasTime)
                    {
                        ImGui.SetCursorPos(new Vector2(x, y + lineHeight));
                        ImGui.TextDisabled($"{time.ToLocalTime():g}");
                    }
                }

                if (ImGui.IsItemHovered())
                {
                    var changes = entry is GlamourerHistoryEntry version ? GetVersionChanges(version) : string.Empty;
                    var tooltip = string.Join("\n\n", new[] { isCutOff ? description : string.Empty, changes }.Where(part => part.Length > 0));
                    if (tooltip.Length > 0)
                        ImGui.SetTooltip(tooltip);
                }
            }

            ImGui.TableNextColumn();

            var buttonHeight = ImGui.GetFrameHeight();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (rowHeight - buttonHeight) / 2f);
            DrawHistoryEntryControls(i, entry, activeSnapshot, selectedSnapshotPath);
        }
    }

    private void DrawHistoryEntryControls<T>(int index, T entry, ActiveSnapshot? activeSnapshot,
        string? selectedSnapshotPath)
        where T : HistoryEntryBase
    {
        if (_historyEntryToRename == entry)
            return;

        using var id = ImRaii.PushId(index);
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
        var loadClicked = false;
        if (isApplied)
        {
            // Check (not CheckCircle) stays inside the square icon button cleanly.
            using var appliedColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.HealerGreen);
            loadClicked = UiHelpers.IconButton(FontAwesomeIcon.Check, loadTooltip, default, loadDisabled);
        }
        else
        {
            loadClicked = UiHelpers.IconButton(FontAwesomeIcon.Download, loadTooltip, default, loadDisabled);
        }

        if (loadClicked)
            LoadHistoryEntryOntoSelectedActor(entry, entry is CustomizeHistoryEntry
                ? SnapshotLoadComponents.CustomizePlus
                : SnapshotLoadComponents.All);
        ImGui.SameLine();

        if (entry is GlamourerHistoryEntry)
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.CaretDown, "Load only a part of this entry, see it in 3D, make a card or a look of it, or take its photo", default))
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
            CopyHistoryEntry(entry);
        }

        ImGui.SameLine();

        var pmpDisabled = _selectedSnapshot == null || _pmpExportManager.IsExporting;
        var pmpTooltip = _pmpExportManager.IsExporting
            ? "An export is already in progress..."
            : "Export this entry's state as a mod for Penumbra (.pmp)";
        if (UiHelpers.IconButton(FontAwesomeIcon.BoxOpen, pmpTooltip, default, pmpDisabled))
        {
            (_entryModName, _exportedEntry) = (string.Empty, entry);
            ImGui.OpenPopup(ExportEntryPopupId);
        }

        DrawExportEntryPopup(entry, pmpDisabled ? pmpTooltip : null);

        ImGui.SameLine();

        if (UiHelpers.IconButton(FontAwesomeIcon.Pen, "Rename Entry", default))
        {
            _historyEntryToRename = entry;
            _tempHistoryEntryName = entry.Description ?? "";
        }

        ImGui.SameLine();

        var deleteTooltip = _historyDeleteInProgress ? "Another history entry is being deleted..." : "Delete Entry";
        if (UiHelpers.IconButton(FontAwesomeIcon.Trash, deleteTooltip, default, _historyDeleteInProgress))
            _historyEntryToDelete = entry;
    }

    private void DrawExportEntryPopup(HistoryEntryBase entry, string? problem)
    {
        if (_exportedEntry == entry)
            _entryReturn.Open(ExportEntryPopupId);

        // The row uses no vertical spacing.
        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * ImGuiHelpers.GlobalScale);
        using var popup = ImRaii.Popup(ExportEntryPopupId);
        if (!popup || _selectedSnapshot is not { } snapshot)
            return;

        var usualName = $"{GetExportName(snapshot)} - {(string.IsNullOrWhiteSpace(entry.Description) ? "entry" : entry.Description.Trim())}";
        if (_dellow.ModExport.DrawAll(ref _entryModName, usualName, 420f * ImGuiHelpers.GlobalScale, "A mod for Penumbra with everything of this entry.",
                problem, _entryReturn.Ask) is not { } toFolder)
            return;

        ImGui.CloseCurrentPopup();
        // Another snapshot can be selected while the dialog is open.
        var snapshotPath = snapshot.FullName;
        var mapId = entry is GlamourerHistoryEntry
            ? entry.FileMapId ?? _selectedSnapshotInfo?.CurrentFileMapId
            : _selectedSnapshotInfo?.CurrentFileMapId;
        // The other entries do not know what was worn.
        var glamourer = (entry as GlamourerHistoryEntry
                         ?? _glamourerHistory.Entries.LastOrDefault(other => other.FileMapId == mapId))?.GlamourerString;
        var name = ModExport.GetName(_entryModName, usualName);
        _dellow.ModExport.Choose("Export PMP for Entry", name,
            target =>
            {
                Notify.Info($"Starting PMP export for '{name}'...");
                _dellow.ExecuteTrackedTask("Exporting PMP", async task =>
                {
                    using var file = target;
                    await _pmpExportManager.SnapshotToPMPAsync(snapshotPath, target.Path, mapId, glamourer, task.Report, target.CompleteAsync);
                });
            },
            _dellow.Configuration.WorkingDirectory, toFolder, onCancelled: _entryReturn.Ask);
    }

    /// <summary> Copies a design or profile as Glamourer and Customize+ import it from the clipboard. </summary>
    private static void CopyHistoryEntry(HistoryEntryBase entry)
    {
        var (text, name, target) = entry switch
        {
            GlamourerHistoryEntry design => (design.GlamourerString, "Glamourer design", "Glamourer"),
            CustomizeHistoryEntry profile => (CustomizePlusUtil.GetClipboardTemplate(profile), "Customize+ template",
                "the templates of Customize+"),
            _ => (string.Empty, "data", string.Empty)
        };
        if (string.IsNullOrEmpty(text))
        {
            Notify.Error($"This version has no {name} that can be copied.");
            return;
        }

        Im.Clipboard.Set(text);
        Notify.Success($"{name} copied. Import it from the clipboard in {target}.");
    }

    private void DrawLoadPartPopup(HistoryEntryBase entry, bool disabled)
    {
        // The row uses no vertical spacing, which would squeeze the menu.
        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * ImGuiHelpers.GlobalScale);
        using var popup = ImRaii.Popup(LoadPartPopupId);
        if (!popup)
            return;

        using (ImRaii.Disabled(disabled))
        {
            foreach (var (label, tooltip, loadComponents, part) in LoadParts)
            {
                if (ImGui.Selectable(label))
                    LoadHistoryEntryOntoSelectedActor(entry, loadComponents, part);
                Im.Tooltip.OnHover(tooltip);
            }
        }

        if (entry is not GlamourerHistoryEntry version || _selectedSnapshot is not { } look)
            return;

        ImGui.Separator();
        if (ImGui.Selectable("See it in 3D"))
            _dellow.ModelViewerWindow.ShowVersion(look.FullName, version);
        if (ImGui.Selectable("See its mods"))
            ShowPageOfVersion(version, LookPage.Mods);
        if (ImGui.Selectable("Make a card of it"))
            ShowPageOfVersion(version, LookPage.Card);
        using (ImRaii.Disabled(_isCopyingLook))
        {
            if (ImGui.Selectable("Make it a look of its own"))
                SplitOffVersion(look, version);
        }

        Im.Tooltip.OnHover("Adds this version to your album as a new look, with only the files it needs.");
        DrawVersionPhotoMenu(look, version);
    }

    /// <param name="page"> One where a version can be chosen. </param>
    private void ShowPageOfVersion(GlamourerHistoryEntry version, LookPage page)
    {
        _pmpHistoryCombo.SetSelection(version);
        _lookPage = page;
    }

    // Glamourer entries have an additional button to load only a part of them, or to make a look of them.
    private static int GetHistoryButtonCount<T>()
        where T : HistoryEntryBase
        => typeof(T) == typeof(GlamourerHistoryEntry) ? 6 : 5;

    private void LoadHistoryEntryOntoSelectedActor(HistoryEntryBase entry, SnapshotLoadComponents loadComponents,
        SnapshotLookPart part = SnapshotLookPart.All)
    {
        if (TryGetSelectedActor(out var actor) && _objIdxSelected != null && _selectedSnapshot != null)
            LoadSnapshotOnto(actor, _objIdxSelected.Value, _selectedSnapshot.FullName, entry, loadComponents, part);
    }

    /// <param name="entry"> The entry to load, or null for the newest state. </param>
    private void LoadSnapshotOnto(ICharacter actor, int objIdx, string snapshotPath, HistoryEntryBase? entry,
        SnapshotLoadComponents loadComponents, SnapshotLookPart part)
    {
        var worn = GetWornLooks(actor, objIdx);
        _isSnapshotLoadInProgress = true;
        _dellow.ExecuteTrackedTask("Loading look", async _ =>
        {
            try
            {
                var isLoaded = await _snapshotApplicationService.LoadSnapshotAsync(actor, objIdx, snapshotPath,
                    entry as GlamourerHistoryEntry, entry as CustomizeHistoryEntry, loadComponents, part)
                    .ConfigureAwait(false);
                _dellow.QueueAction(() =>
                {
                    if (!isLoaded)
                        return;

                    worn.Looks.Add(new WornLook(snapshotPath, entry, loadComponents, part));
                    RememberWornLook(actor, objIdx, worn);
                });
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not load look: {ex.Message}");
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
