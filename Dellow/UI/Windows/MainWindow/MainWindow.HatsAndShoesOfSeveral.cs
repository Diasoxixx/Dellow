using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;

namespace Dellow.UI.Windows;

/// <summary> Fixes the hats and shoes of all looks that are chosen in the album. </summary>
public partial class MainWindow
{
    private const string HatsAndShoesPopupId = "HatsAndShoes";

    private bool _fixesHats = true;
    private bool _fixesShoes = true;

    private void DrawHatsAndShoesPopup(Snapshot[] looks)
    {
        using var popup = ImRaii.Popup(HatsAndShoesPopupId);
        if (!popup)
            return;

        var width = 320f * ImGuiHelpers.GlobalScale;
        DellowTheme.DrawTitle($"Fix {looks.Length} looks");
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.Checkbox("Keep hair under the hat", ref _fixesHats);
        Im.Tooltip.OnHover("Presses the hair down so that it does not come through the hat. Looks without a hat stay as they are.");
        ImGui.Checkbox("Set the height of the shoes", ref _fixesShoes);
        Im.Tooltip.OnHover("Measures the soles and writes the height into the shoes, so that the feet do not sink into the floor.\n"
                           + "The plugin Simple Heels reads it and lifts the character.");
        ImGui.TextDisabled("Each look gets a new version. The old one stays in Versions. Looks that need nothing stay the same.");
        var problem = _isChangingLooks ? ChangingLooksText : !_fixesHats && !_fixesShoes ? "Choose what to fix first." : null;
        if (!AlbumUi.Button("Fix them", FontAwesomeIcon.Magic, problem ?? $"Fixes all {looks.Length} looks like this.",
                new Vector2(width, 34f * ImGuiHelpers.GlobalScale), AlbumButton.Primary, problem != null))
            return;

        var (fixesHats, fixesShoes) = (_fixesHats, _fixesShoes);
        ChangeLooks(looks, "Fixing hats and shoes of", "Fixed", path
            => HatAndShoesFixer.CreateAsync(GameRaceData.FromGame(), _snapshotChangedItemService, path, fixesHats, fixesShoes));
        ImGui.CloseCurrentPopup();
    }
}
