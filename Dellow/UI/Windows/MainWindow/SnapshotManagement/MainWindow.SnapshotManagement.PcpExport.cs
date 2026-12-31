using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;
using ECommons.ExcelServices;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    // Below this, a page of the export tab has no room for things beside each other.
    private const float NarrowExportWidth = 500f;

    private void DrawCharacterExportTab()
    {
        // Same footer layout as PMP Export: content region + separator + full-width action row.
        var footerHeight = UiHelpers.GetLabeledIconButtonHeight()
                           + ImGui.GetStyle().ItemSpacing.Y * 3
                           + 1f * ImGuiHelpers.GlobalScale;
        var bodyHeight = Math.Max(0f, ImGui.GetContentRegionAvail().Y - footerHeight);

        using (var body = Im.Child.Begin("CharacterExportBody", new Vector2(0, bodyHeight), false,
                   WindowFlags.None))
        {
            if (body)
                DrawCharacterExportBody();
        }

        ImGui.Separator();
        ImGui.Spacing();
        DrawCharacterExportButtons();
    }

    private void DrawCharacterExportBody()
    {
        using (var warningColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudYellow))
        {
            Im.TextWrapped(
                "Character export is experimental. Please report issues on GitHub.");
        }

        ImGui.Spacing();
        using (var grey = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            Im.TextWrapped(
                "Pick the design to include, or leave it to use the newest one. Its Customize+ profile is included unless you pick another.");
        }

        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("History"u8);
        ImGui.Spacing();
        // Below each other in a small window, where half of the page is too narrow for an entry.
        var columns = ImGui.GetContentRegionAvail().X < NarrowExportWidth * ImGuiHelpers.GlobalScale ? 1 : 2;
        using (var selectors = ImRaii.Table("PcpExportSelectors", columns, ImGuiTableFlags.SizingStretchProp))
        {
            if (selectors)
            {
                ImGui.TableSetupColumn("Left", ImGuiTableColumnFlags.WidthStretch, 0.5f);
                if (columns > 1)
                    ImGui.TableSetupColumn("Right", ImGuiTableColumnFlags.WidthStretch, 0.5f);

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                Im.Text("Glamourer"u8);
                ImGui.Spacing();

                _pcpGlamourerCombo.Draw("##PcpGlamourerEntry", _pcpGlamourerCombo.PreviewLabel,
                    ImGui.GetContentRegionAvail().X);

                Im.Tooltip.OnHover(GetExportTooltip(_pcpGlamourerCombo.PreviewLabel,
                    "Pick a specific Glamourer design to include in the export. If not selected, the latest design will be used."));

                var design = PcpSelectedGlamourerEntry ?? _glamourerHistory.Entries.LastOrDefault();
                DrawCopyEntryButton("Copy Glamourer design", string.IsNullOrEmpty(design?.GlamourerString) ? null : design,
                    "Copies the design. In Glamourer, make a new design from the clipboard to use it.\nMods are not part of a design.",
                    "This look has no Glamourer design.");
                DrawApplyDesignButtons(string.IsNullOrEmpty(design?.GlamourerString) ? null : design);

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                Im.Text("Customize+"u8);
                ImGui.Spacing();

                _pcpCustomizeCombo.Draw("##PcpCustomizeEntry", _pcpCustomizeCombo.PreviewLabel,
                    ImGui.GetContentRegionAvail().X);

                Im.Tooltip.OnHover(GetExportTooltip(_pcpCustomizeCombo.PreviewLabel,
                    "Pick a specific Customize+ profile/template to include in the export. If not selected, the one that belongs to the design will be used."));

                var profile = PcpSelectedCustomizeEntry
                              ?? HistoryEntryUtil.FindCustomizeEntry(_customizeHistory.Entries,
                                  PcpSelectedGlamourerEntry ?? _glamourerHistory.Entries.LastOrDefault());
                DrawCopyEntryButton("Copy Customize+", profile,
                    "Copies the profile as a template. In Customize+, open Templates and add one from the clipboard to use it.",
                    "No Customize+ profile was saved with this look.");
                DrawApplyToSelfButton("Apply Customize+", FontAwesomeIcon.Child,
                    profile == null ? "No Customize+ profile was saved with this look." : null,
                    "Makes a new profile in Customize+ and turns it on for your own character.\nIt gets a higher priority than your other profiles, which stay as they are.",
                    lookName => _snapshotApplicationService.AddCustomizePlusProfileToSelfAsync(profile!, lookName));
            }
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("Character identity (PCP)"u8);
        ImGui.Spacing();
        using (var playerDetails = ImRaii.Table("PcpExportPlayerDetails", 2, ImGuiTableFlags.SizingStretchProp))
        {
            if (playerDetails)
            {
                ImGui.TableSetupColumn("Left", ImGuiTableColumnFlags.WidthStretch, 0.5f);
                ImGui.TableSetupColumn("Right", ImGuiTableColumnFlags.WidthStretch, 0.5f);

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                Im.Text("Player Name"u8);
                ImGui.Spacing();
                ImGui.SetNextItemWidth(-1);
                Im.Input.Text(
                    "##PcpPlayerName"u8,
                    ref _pcpPlayerNameOverride,
                    flags: InputTextFlags.AutoSelectAll
                );
                Im.Tooltip.OnHover(
                    "Name written to PCP's character.json Actor.PlayerName. Defaults to look's Source Actor."u8);

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                Im.Text("Home World"u8);
                ImGui.Spacing();

                var tmpWorldId = _pcpSelectedWorldIdOverride ?? 0; // 0 means 'use snapshot'
                var snapWorldName = _selectedSnapshotInfo?.SourceWorldId is { } swid2
                    ? ExcelWorldHelper.GetName((uint)swid2)
                    : null;
                _pcpWorldSelector.EmptyName = !string.IsNullOrWhiteSpace(snapWorldName)
                    ? $"Use look's world ({snapWorldName})"
                    : "Use look's world";
                ImGui.SetNextItemWidth(-1);
                _pcpWorldSelector.Draw(ref tmpWorldId);
                _pcpSelectedWorldIdOverride = tmpWorldId == 0 ? null : tmpWorldId;
                Im.Tooltip.OnHover("Search and select the player's home world. Written to PCP's Actor.HomeWorld (ID)."u8);
            }
        }
    }

    private static void DrawCopyEntryButton(string label, HistoryEntryBase? entry, string tooltip, string missingTooltip)
    {
        ImGui.Spacing();
        if (AlbumUi.Button(label, FontAwesomeIcon.Copy, entry == null ? missingTooltip : tooltip,
                new Vector2(ImGui.GetContentRegionAvail().X, 0f), disabled: entry == null) && entry != null)
            CopyHistoryEntry(entry);
    }

    private void DrawApplyDesignButtons(GlamourerHistoryEntry? design)
    {
        var missing = design == null ? "This look has no Glamourer design." : null;
        DrawApplyToSelfButton("Apply gear only", FontAwesomeIcon.Tshirt, missing,
            "Changes your own Glamourer look to the gear, accessories, weapons and dyes of the design, also outside of GPose.\nResets your advanced dyes first. Keeps your appearance, Customize+ and mods.",
            lookName => _snapshotApplicationService.ApplyDesignToSelfAsync(design!.GlamourerString, SnapshotLookPart.Outfit, lookName));
        DrawApplyToSelfButton("Apply customizations only", FontAwesomeIcon.User, missing,
            "Changes your own Glamourer look to the face, hair, body and colors of the design, also outside of GPose.\nKeeps your gear, Customize+ and mods.",
            lookName => _snapshotApplicationService.ApplyDesignToSelfAsync(design!.GlamourerString, SnapshotLookPart.Character, lookName));
    }

    /// <summary> For the own character of the user, no matter who is chosen on the left. </summary>
    private void DrawApplyToSelfButton(string label, FontAwesomeIcon icon, string? missing, string tooltip,
        Func<string, Task<bool>> apply)
    {
        var problem = missing
                      ?? (_isSnapshotLoadInProgress ? "Another look is being loaded..."
                          : ECommons.GameHelpers.Player.Object == null ? "Log in with your character first."
                          : null);
        if (!AlbumUi.Button(label, icon, problem ?? tooltip, new Vector2(ImGui.GetContentRegionAvail().X, 0f),
                disabled: problem != null) || _selectedSnapshot is not { } snapshot)
            return;

        var lookName = snapshot.Name;
        _dellow.ExecuteTrackedTask(label, _ => apply(lookName));
    }

    private void DrawCharacterExportButtons()
    {
        var exportDisabled = _selectedSnapshot == null;
        // Two full-height stretch buttons side by side — same height helper as PMP export.
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttonWidth = Math.Max(0f, (ImGui.GetContentRegionAvail().X - spacing) * 0.5f);

        var pcpTooltip =
            "Export the selected entries to a Penumbra Character Package (.pcp). If an entry is not selected, the latest will be used.";
        if (UiHelpers.DrawStretchedIconButtonWithText(FontAwesomeIcon.FileExport, "Export PCP",
                pcpTooltip, exportDisabled, buttonWidth))
        {
            ExportSelectedCharacterAsPcp();
        }

        ImGui.SameLine(0, spacing);
        var mcdfTooltip =
            "Export the selected entries to a Mare Chara File (.mcdf). If an entry is not selected, the latest will be used.";
        if (UiHelpers.DrawStretchedIconButtonWithText(FontAwesomeIcon.FileExport, "Export MCDF",
                mcdfTooltip, exportDisabled, buttonWidth))
        {
            ExportSelectedCharacterAsMcdf();
        }
    }

    /// <summary> With the whole name of what is chosen, which can be cut off in the dropdown. </summary>
    private static string GetExportTooltip(string chosen, string explanation)
        => chosen.Length > 0 ? $"{chosen}\n\n{explanation}" : explanation;

    private void ExportSelectedCharacterAsPcp()
    {
        var snapshot = _selectedSnapshot;
        if (snapshot == null)
            return;

        var snapshotName = GetExportName(snapshot);
        var snapshotPath = snapshot.FullName;
        // Another look can be selected while the dialog is open.
        var glam = PcpSelectedGlamourerEntry;
        var cust = PcpSelectedCustomizeEntry;
        var nameOverride = _pcpPlayerNameOverride;
        var worldOverride = _pcpSelectedWorldIdOverride;
        _dellow.FileDialogManager.SaveFileDialog(
            "Export PCP",
            ".pcp",
            $"{snapshotName}.pcp",
            ".pcp",
            (status, path) =>
            {
                if (!status || string.IsNullOrEmpty(path))
                    return;

                Notify.Info($"Starting PCP export for '{snapshotName}'...");
                _dellow.ExecuteTrackedTask("Exporting PCP", task =>
                    _pcpManager.ExportPcp(snapshotPath, path, glam, cust, nameOverride, worldOverride,
                        task.Report));
            },
            _dellow.Configuration.WorkingDirectory
        );
    }

    private void ExportSelectedCharacterAsMcdf()
    {
        var snapshot = _selectedSnapshot;
        if (snapshot == null)
            return;

        var snapshotName = GetExportName(snapshot);
        var snapshotPath = snapshot.FullName;
        // Another look can be selected while the dialog is open.
        var glam = PcpSelectedGlamourerEntry;
        var cust = PcpSelectedCustomizeEntry;
        _dellow.FileDialogManager.SaveFileDialog(
            "Export MCDF",
            ".mcdf",
            $"{snapshotName}.mcdf",
            ".mcdf",
            (status, path) =>
            {
                if (!status || string.IsNullOrEmpty(path))
                    return;

                Notify.Info($"Starting MCDF export for '{snapshotName}'...");
                _dellow.ExecuteTrackedTask("Exporting MCDF",
                    task => _mcdfManager.ExportMcdf(snapshotPath, path, glam, cust, task.Report));
            },
            _dellow.Configuration.WorkingDirectory
        );
    }
}
