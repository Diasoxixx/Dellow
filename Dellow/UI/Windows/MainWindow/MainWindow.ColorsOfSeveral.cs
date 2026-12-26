using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Dyes all looks that are chosen in the album with the same color set. </summary>
public partial class MainWindow
{
    private const string DyeChosenPopupId = "DyeChosenLooks";

    private ColorSetList? _colorSetList;
    private ColorSet? _chosenColorSet;
    private PictureColorPicker? _pictureColors;
    private LookColorPicker? _lookColors;
    // The ones of another look, which are not kept.
    private ColorSet? _otherLookColors;
    // Whether to use the colors of the picture instead of a set that is kept.
    private bool _usesPictureColors;

    private void DrawDyeChosenPopup(Snapshot[] looks)
    {
        _colorSetList ??= new ColorSetList(_dellow.Configuration);
        _colorSetList.Update();
        _pictureColors ??= new PictureColorPicker(_dellow, () => _dellow.ModelViewerWindow.GameDyes);
        if (_pictureColors.TakeNew())
        {
            _usesPictureColors = true;
            ImGui.OpenPopup(DyeChosenPopupId);
        }

        _lookColors ??= new LookColorPicker(_dellow, _snapshotChangedItemService, () => this);
        if (_lookColors.TakeNew() is { } lookColors)
            (_otherLookColors, _chosenColorSet, _usesPictureColors) = (lookColors, lookColors, false);

        // Also when it opens again after the picture was chosen. The mouse can be anywhere then.
        ImGui.SetNextWindowPos(ImGui.GetItemRectMin() - new Vector2(0f, 4f * ImGuiHelpers.GlobalScale), ImGuiCond.Appearing, Vector2.UnitY);
        using var popup = ImRaii.Popup(DyeChosenPopupId);
        if (!popup)
            return;

        var width = ColorSetList.Width * ImGuiHelpers.GlobalScale;
        DellowTheme.DrawTitle($"Color {looks.Length} looks");
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
        var sets = _dellow.Configuration.ColorSets;
        if (_chosenColorSet != null && _chosenColorSet != _otherLookColors && !sets.Contains(_chosenColorSet))
            _chosenColorSet = null;
        if (sets.Count == 0)
            ImGui.TextDisabled("You do not keep any colors yet. To keep some, open a look on the 3D page, and press \"Color sets...\" below its dyes.");
        else if (_colorSetList.Draw(_dellow.ModelViewerWindow.GameDyes, _usesPictureColors ? null : _chosenColorSet) is { } clicked)
            (_chosenColorSet, _usesPictureColors) = (clicked, false);

        ImGui.Separator();
        _lookColors.Draw("Dyes each piece of them like the same piece of another look.");
        if (_otherLookColors is { } other)
        {
            var usesOther = !_usesPictureColors && _chosenColorSet == other;
            if (ImGui.RadioButton(AlbumUi.Shorten($"Colors of {other.ShownName}", width - ImGui.GetFrameHeightWithSpacing()), usesOther))
                (_chosenColorSet, _usesPictureColors) = (other, false);
            Im.Tooltip.OnHover(ColorSetList.Describe(other, _dellow.ModelViewerWindow.GameDyes));
        }

        if (_pictureColors.Draw("Dyes all of them in the main colors of a picture, such as a drawing, a flower or a photo.\nWhat is in the middle of it counts more than its edge."))
            _usesPictureColors = true;
        // For every piece that a look can have, so that all of them get the same colors in the same places.
        var pictureSet = _pictureColors.CreateSet(LookDyer.Slots);
        if (pictureSet != null && ImGui.Checkbox("Use the colors of the picture", ref _usesPictureColors) && !_usesPictureColors)
            _chosenColorSet ??= sets.FirstOrDefault();
        ImGui.Separator();
        var colors = _usesPictureColors && pictureSet != null ? pictureSet : _chosenColorSet;
        ImGui.TextDisabled("Each look gets a new version. The old one stays in Versions. Pieces that the colors were not made for stay the same.");
        var problem = _isChangingLooks ? ChangingLooksText : colors == null ? "Choose the colors first." : null;
        if (!AlbumUi.Button("Use them", FontAwesomeIcon.PaintBrush, problem ?? $"Dyes all {looks.Length} looks like this.",
                new Vector2(width, 34f * ImGuiHelpers.GlobalScale), AlbumButton.Primary, problem != null))
            return;

        DyeLooks(looks, colors!);
        ImGui.CloseCurrentPopup();
    }

    private void DyeLooks(Snapshot[] looks, ColorSet set)
    {
        // The user can rename or change it in the meantime.
        var description = $"Colors: {set.ShownName}";
        ChangeLooks(looks, "Dyeing", "Dyed", async path =>
        {
            var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _snapshotChangedItemService, path).ConfigureAwait(false);
            var look = reader.Files.Look;
            var choices = set.GetChoices(look.Design, LookDyer.GetWornSlots(reader.WornItems));
            return choices.Count == 0
                ? ChangedLook.Unchanged
                : new ChangedLook(new OutfitLabLook(look with { Design = LookDyer.Apply(look.Design, choices) }, new NewFiles(), []), description, []);
        });
    }
}
