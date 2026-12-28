using Dellow.Services.LookTools;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that keeps the dyes of a look for other ones. </summary>
public sealed partial class ModelViewerWindow
{
    private const string ColorSetsPopupId = "ColorSets";

    private ColorSetList? _colorSetList;
    private PictureColorPicker? _pictureColors;
    private LookColorPicker? _lookColors;
    // The dyes that are shown, and what they were read from. The whole design has to be copied for this.
    private (JObject? Design, IReadOnlyList<DyeChoice>? Dyes, ColorSet? Set) _shownColors;

    /// <summary> All dyes of the game. Empty if they could not be read. </summary>
    internal IReadOnlyList<GameDye> GameDyes
    {
        get
        {
            if (_gameDyes != null)
                return _gameDyes;

            try
            {
                return _gameDyes = GameDye.ReadAll();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Dyes] The dyes of the game could not be read: {ex}");
                return _gameDyes = [];
            }
        }
    }

    private void DrawColorSets(JObject design, EquipSlot[] slots, string? problem)
    {
        if (AlbumUi.Button("Color sets...", FontAwesomeIcon.Palette, "Keep the dyes of this look, or use the ones that you kept, or the colors of another look or a picture."))
            ImGui.OpenPopup(ColorSetsPopupId);
        var below = ImGui.GetItemRectMin() with { Y = ImGui.GetItemRectMax().Y + 4f * ImGuiHelpers.GlobalScale };
        _pictureColors ??= new PictureColorPicker(_dellow, () => GameDyes);
        if (problem == null && _pictureColors.TakeNew())
        {
            UsePictureColors();
            ImGui.OpenPopup(ColorSetsPopupId);
        }

        _lookColors ??= new LookColorPicker(_dellow, _changedItemService, () => _mainWindow);
        if (problem == null && _lookColors.TakeNew() is { } lookColors)
            UseColorSet(lookColors, design, slots);

        _colorSetList ??= new ColorSetList(_dellow.Configuration);
        _colorSetList.Update();
        ImGui.SetNextWindowPos(below, ImGuiCond.Appearing);
        using var popup = ImRaii.Popup(ColorSetsPopupId);
        if (!popup)
            return;

        var sets = _dellow.Configuration.ColorSets;
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + ColorSetList.Width * ImGuiHelpers.GlobalScale);
        ImGui.TextDisabled(sets.Count == 0
            ? "You do not keep any colors yet. Keep the ones of this look, and use them on another one."
            : problem ?? "Click to try the colors on this look.");
        if (sets.Count > 0 && _colorSetList.Draw(GameDyes, problem: problem) is { } chosen)
            UseColorSet(chosen, design, slots);

        ImGui.Separator();
        _lookColors.Draw("Dyes each piece like the same piece of another look of your album.", _snapshotPath, problem);
        if (_pictureColors.Draw("Dyes this look in the main colors of a picture, such as a drawing, a flower or a photo.\nWhat is in the middle of it counts more than its edge.", problem))
            UsePictureColors();
        ImGui.Separator();
        if (!ReferenceEquals(_shownColors.Design, design) || !ReferenceEquals(_shownColors.Dyes, _adjustments.Dyes))
            _shownColors = (design, _adjustments.Dyes, ColorSet.Create(string.Empty, LookDyer.Apply(design, _adjustments.Dyes), slots));
        // A new one each time, as it can be kept and get another name.
        var current = _shownColors.Set is { } shown
            ? new ColorSet { Name = _snapshotPath is { } path ? Path.GetFileName(path) : string.Empty, Dyes = new Dictionary<EquipSlot, DyePair>(shown.Dyes) }
            : null;
        // The name of the picture says more than the one of the look.
        if (current != null && _pictureColors.CreateSet(slots) is { } picked && current.HasSameDyes(picked))
            current.Name = picked.Name;
        var keepProblem = current == null ? "Nothing on this look has a dye of the game."
            : sets.FirstOrDefault(current.HasSameDyes) is { } same ? $"You keep these colors already: {same.ShownName}"
            : null;
        if (!AlbumUi.Button("Keep the colors of this look", FontAwesomeIcon.Plus,
                keepProblem ?? "The dyes that you see now. Advanced dyes from Glamourer cannot be kept, because they only fit the same mod.",
                disabled: keepProblem != null))
            return;

        sets.Add(current!);
        _dellow.Configuration.Save();
        return;

        void UsePictureColors()
        {
            if (_pictureColors.CreateSet(slots) is { } colors)
                UseColorSet(colors, design, slots);
        }
    }

    private void UseColorSet(ColorSet set, JObject design, EquipSlot[] slots)
        => Adjust(_adjustments with
        {
            Dyes = [.. _adjustments.Dyes.Where(dye => !set.Dyes.ContainsKey(dye.Slot)), .. set.GetChoices(design, slots)]
        });
}
