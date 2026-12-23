using Dellow.Common;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string MixPopupId = "Mix and Match";

    private readonly SnapshotCombo _mixOutfitCombo;
    private readonly SnapshotCombo _mixCharacterCombo;
    private bool _openMixPopup;
    private bool _mixInProgress;
    private string _mixName = string.Empty;

    private void DrawMixButton()
    {
        var tooltip = _mixInProgress
            ? "Creating the new snapshot..."
            : _snapshotList.Length < 2
                ? "Save at least two snapshots to mix and match them."
                : "Mix and match: combine the outfit of one snapshot with the character of another.";
        if (UiHelpers.IconButton(FontAwesomeIcon.Random, tooltip, default,
                _mixInProgress || _snapshotList.Length < 2))
            _openMixPopup = true;
    }

    private void DrawMixPopup()
    {
        if (_openMixPopup)
        {
            _openMixPopup = false;
            _mixOutfitCombo.SetSelection(null);
            _mixCharacterCombo.SetSelection(
                Array.Find(_snapshotList, item => item.Value.FullName == _selectedSnapshot?.FullName));
            _mixName = string.Empty;
            ImGui.OpenPopup(MixPopupId);
        }

        using var modal = ImRaii.PopupModal(MixPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!modal)
            return;

        var width = 380f * ImGuiHelpers.GlobalScale;
        var outfit = _mixOutfitCombo.Selection?.Value;
        var character = _mixCharacterCombo.Selection?.Value;

        Im.Text("Outfit, accessories and weapons from"u8);
        _mixOutfitCombo.Draw("##MixOutfit", outfit?.Name ?? "Select a Snapshot...", width);

        ImGui.Spacing();
        Im.Text("Face, hair, body and Customize+ from"u8);
        _mixCharacterCombo.Draw("##MixCharacter", character?.Name ?? "Select a Snapshot...", width);

        ImGui.Spacing();
        Im.Text("Name of the new snapshot"u8);
        ImGui.SetNextItemWidth(width);
        Im.Input.Text("##MixName", ref _mixName);

        ImGui.Spacing();
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width))
            Im.TextWrapped(
                "Uses the newest state of both snapshots and changes neither of them. Modded gear fits best when both characters have the same race and gender.");
        ImGui.Separator();

        var problem = GetMixProblem(outfit, character);
        if (UiHelpers.ButtonEx("Create", problem ?? "Create the new snapshot.", new Vector2(120, 0), problem != null))
        {
            CreateMix(outfit!, character!, _mixName.Trim());
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel", new Vector2(120, 0)))
            ImGui.CloseCurrentPopup();
    }

    private string? GetMixProblem(Snapshot? outfit, Snapshot? character)
    {
        if (outfit == null || character == null)
            return "Select both snapshots first.";
        if (outfit.FullName == character.FullName)
            return "Select two different snapshots.";
        return GetNewSnapshotNameProblem(_mixName);
    }

    private string? GetNewSnapshotNameProblem(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return "Enter a name first.";
        if (name != PathSanitizer.SanitizeFileSystemName(name, string.Empty))
            return "The name contains characters that are not allowed in file names.";
        return IsSnapshotNameTaken(name) ? "A snapshot with this name already exists." : null;
    }

    private bool IsSnapshotNameTaken(string name)
        => Array.Exists(_snapshotList, item => string.Equals(item.Value.Name, name, StringComparison.OrdinalIgnoreCase));

    private void CreateMix(Snapshot outfit, Snapshot character, string name)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        _mixInProgress = true;
        _dellow.ExecuteTrackedTask("Mixing snapshots", async task =>
        {
            try
            {
                SnapshotMixResult result;
                using (_snapshotFileService.BlockChanges())
                    result = await SnapshotMixer.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                        outfit.FullName, character.FullName, name, task.Report).ConfigureAwait(false);

                if (result.MissingFileCount > 0)
                    Notify.Warning(
                        $"Created '{name}', but {result.MissingFileCount} mod file(s) were already missing from the originals.");
                else
                    Notify.Success($"Created '{name}'.");
                _dellow.InvokeSnapshotsUpdated();
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not mix the snapshots.\n{ex.Message}");
                PluginLog.Error($"Could not mix '{outfit.FullName}' and '{character.FullName}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _mixInProgress = false);
            }
        });
    }
}
