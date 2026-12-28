using Dellow.Common;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const string MixPopupId = "Mix and Match";

    // The files of a look have about 50 more letters behind its folder.
    private const int MaximumLookNameLength = 100;

    private readonly SnapshotCombo _mixOutfitCombo;
    private readonly SnapshotCombo _mixCharacterCombo;
    private (SubRace Clan, bool Female)? _mixOutfitRace;
    private (SubRace Clan, bool Female)? _mixCharacterRace;
    private RaceConversionParts _mixParts = RaceConversionParts.Outfit;
    private bool _mixFit = true;
    private bool _openMixPopup;
    private bool _mixInProgress;
    private string _mixName = string.Empty;

    private void DrawMixButton()
    {
        var tooltip = _mixInProgress
            ? "Creating the new look..."
            : _snapshotList.Length < 2
                ? "Save at least two looks to mix and match them."
                : "Quick mix: combine the outfit of one look with the character of another, without 3D.";
        if (AlbumUi.IconButton(FontAwesomeIcon.Random, tooltip, disabled: _mixInProgress || _snapshotList.Length < 2))
            _openMixPopup = true;
    }

    private void DrawMixPopup()
    {
        if (_openMixPopup)
        {
            _openMixPopup = false;
            // Two looks that are chosen in the album are the ones to mix.
            var chosen = GetChosenLooks();
            var characterPath = chosen.Length == 2 ? chosen[0].FullName : _selectedSnapshot?.FullName;
            _mixOutfitCombo.SetSelection(chosen.Length == 2
                ? Array.Find(_snapshotList, item => item.Value.FullName == chosen[1].FullName)
                : null);
            _mixCharacterCombo.SetSelection(Array.Find(_snapshotList, item => item.Value.FullName == characterPath));
            _mixParts = RaceConversionParts.Outfit;
            _mixName = string.Empty;
            ImGui.OpenPopup(MixPopupId);
        }

        using var modal = ImRaii.PopupModal(MixPopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!modal)
            return;

        var width = 380f * ImGuiHelpers.GlobalScale;
        var outfit = _mixOutfitCombo.Selection?.Value;
        var character = _mixCharacterCombo.Selection?.Value;

        Im.Text("Outfit from"u8);
        _mixOutfitCombo.Draw("##MixOutfit", outfit?.Name ?? "Select a Look...", width);
        DrawMixParts();

        ImGui.Spacing();
        if (AlbumUi.Button("Swap", FontAwesomeIcon.ExchangeAlt, "Take the outfit from the other look instead."))
        {
            var outfitSelection = _mixOutfitCombo.Selection;
            _mixOutfitCombo.SetSelection(_mixCharacterCombo.Selection);
            _mixCharacterCombo.SetSelection(outfitSelection);
            (outfit, character) = (character, outfit);
        }

        ImGui.Spacing();
        Im.Text("Face, hair, body and Customize+ from"u8);
        _mixCharacterCombo.Draw("##MixCharacter", character?.Name ?? "Select a Look...", width);

        ImGui.Spacing();
        Im.Text("Name of the new look"u8);
        ImGui.SetNextItemWidth(width);
        Im.Input.Text("##MixName", ref _mixName);
        if (_mixName.Length == 0 && outfit != null && character != null)
        {
            var suggestion = GetFreeLookName($"{character.Name} in {outfit.Name}");
            if (ImGui.Selectable(AlbumUi.Shorten($"Use \"{suggestion}\"", width), false, ImGuiSelectableFlags.DontClosePopups,
                    new Vector2(width, 0f)))
                _mixName = suggestion;
        }

        if (UseDifferentMixRaces())
        {
            ImGui.Checkbox("Fit the outfit to the race of the character", ref _mixFit);
            Im.Tooltip.OnHover(
                "The two characters have a different race or gender. This reshapes the modded gear and accessories, so that they fit and show on the character. Small gaps or clipping are possible.");
        }

        DrawMixBodyMatch(outfit, character, width);
        DrawResultOptions();

        ImGui.Spacing();
        using (ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width))
            Im.TextWrapped(
                "The character keeps their own version of what is not selected. Uses the newest state of both looks and changes neither of them.");
        ImGui.Separator();

        var problem = GetMixProblem(outfit, character);
        var buttonSize = new Vector2(120f * ImGuiHelpers.GlobalScale, 0f);
        if (UiHelpers.ButtonEx("Create", problem ?? "Create the new look.", buttonSize, problem != null))
        {
            CreateMix(outfit!, character!, _mixName.Trim());
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (Im.Button("Cancel", buttonSize))
            ImGui.CloseCurrentPopup();
    }

    private void DrawMixParts()
    {
        DrawPart("Head", RaceConversionParts.Head, "Head gear and glasses");
        ImGui.SameLine();
        DrawPart("Body", RaceConversionParts.Body);
        ImGui.SameLine();
        DrawPart("Hands", RaceConversionParts.Hands);
        ImGui.SameLine();
        DrawPart("Legs", RaceConversionParts.Legs);
        ImGui.SameLine();
        DrawPart("Feet", RaceConversionParts.Feet);
        DrawPart("Accessories", RaceConversionParts.Accessories);
        ImGui.SameLine();
        DrawPart("Weapons", RaceConversionParts.Weapons);
        return;

        void DrawPart(string name, RaceConversionParts part, string? tooltip = null)
        {
            var isSelected = _mixParts.HasFlag(part);
            if (ImGui.Checkbox(name, ref isSelected))
                _mixParts ^= part;
            if (tooltip != null)
                Im.Tooltip.OnHover(tooltip);
        }
    }

    private bool UseDifferentMixRaces()
        => _mixOutfitRace is { } outfit && _mixCharacterRace is { } character
                                        && SnapshotRaceConverter.GetGenderRace(outfit.Clan, outfit.Female)
                                        != SnapshotRaceConverter.GetGenderRace(character.Clan, character.Female);

    private string? GetMixProblem(Snapshot? outfit, Snapshot? character)
    {
        if (outfit == null || character == null)
            return "Select both looks first.";
        if (outfit.FullName == character.FullName)
            return "Select two different looks.";
        if (_mixParts == RaceConversionParts.None)
            return "Select at least one piece of the outfit.";
        return GetNewSnapshotNameProblem(_mixName);
    }

    internal string? GetNewSnapshotNameProblem(string name)
    {
        name = name.Trim();
        if (name.Length == 0)
            return "Enter a name first.";
        if (name != PathSanitizer.SanitizeFileSystemName(name, string.Empty))
            return "The name contains characters that are not allowed in file names.";
        if (name.Length > MaximumLookNameLength)
            return $"The name is too long. It can have up to {MaximumLookNameLength} letters.";
        return IsListedOrFound(name, KnownFolders.Exists(GetNewLookPath(name), false)) ? "A look with this name already exists." : null;
    }

    /// <summary> Names that are made from others get longer each time, and Windows refuses folders with very long ones. </summary>
    private static string ShortenLookName(string name)
        // Leaves room for a number.
        => name.Length <= MaximumLookNameLength - 5 ? name
            : name[..(MaximumLookNameLength - (char.IsHighSurrogate(name[MaximumLookNameLength - 6]) ? 6 : 5))].TrimEnd(' ', '.');

    /// <summary> Asks the disk right now, so it is not for every frame. </summary>
    private bool IsSnapshotNameTaken(string name)
        => IsListedOrFound(name, Directory.Exists(GetNewLookPath(name)));

    /// <param name="isFound"> Whether its folder is there. One that was saved just now is not in the list yet. </param>
    private bool IsListedOrFound(string name, bool isFound)
        => isFound || Array.Exists(_snapshotList, item => string.Equals(item.Value.Name, name, StringComparison.OrdinalIgnoreCase));

    private string GetNewLookPath(string name)
        => Path.Combine(_dellow.Configuration.WorkingDirectory, name);

    private void CreateMix(Snapshot outfit, Snapshot character, string name)
    {
        var workingDirectory = _dellow.Configuration.WorkingDirectory;
        var parts = _mixParts;
        // Weapons are the same for all races.
        var fit = _mixFit && UseDifferentMixRaces() && parts != RaceConversionParts.Weapons;
        var skeletons = _dellow.CreateSkeletonLibrary();
        var useResult = PrepareResult();
        _mixInProgress = true;
        _dellow.ExecuteTrackedTask("Mixing looks", async task =>
        {
            try
            {
                using (_snapshotFileService.BlockChanges())
                    if (fit)
                        NotifyConverted(name, await SnapshotRaceConverter.CreateAsync(GameRaceData.FromGame(),
                            workingDirectory, outfit.FullName, name,
                            new RaceConversionOptions(default, default, character.FullName, parts), skeletons, task.Report)
                            .ConfigureAwait(false));
                    else
                        NotifyMixed(name, await SnapshotMixer.CreateAsync(GameRaceData.FromGame(), workingDirectory,
                            outfit.FullName, character.FullName, name, parts, skeletons, task.Report).ConfigureAwait(false));

                _dellow.InvokeSnapshotsUpdated();
                useResult(Path.Combine(workingDirectory, name));
            }
            catch (Exception ex)
            {
                Notify.Error($"Could not mix the looks.\n{ex.Message}");
                PluginLog.Error($"Could not mix '{outfit.FullName}' and '{character.FullName}': {ex}");
            }
            finally
            {
                _dellow.QueueAction(() => _mixInProgress = false);
            }
        });
    }

    private static void NotifyMixed(string name, SnapshotMixResult result)
    {
        if (result.MissingFileCount > 0)
            Notify.Warning(
                $"Created '{name}', but {result.MissingFileCount} mod file(s) were already missing from the originals.");
        else
            Notify.Success($"Created '{name}'.");
    }
}
