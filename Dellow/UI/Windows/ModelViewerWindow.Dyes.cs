using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that tries on other dyes. </summary>
public sealed partial class ModelViewerWindow
{
    private const string DyePopupId = "ChooseDye";
    private const int DyesPerRow = 12;

    private bool _showsDyes;
    private IReadOnlyList<GameDye>? _gameDyes;
    private string _dyeFilter = string.Empty;

    private void DrawDyes(string? problem)
    {
        using var id = ImRaii.PushId("Dyes");
        DrawHeading("Dyes");
        if (_reader is not { } reader)
        {
            ImGui.TextDisabled("Choose a look first.");
            return;
        }

        if (AlbumUi.Button(_showsDyes ? "Hide the dyes" : "Try other dyes...", FontAwesomeIcon.PaintBrush,
                "See the gear in other colors before you buy a dye. The look only changes if you save it."))
            _showsDyes ^= true;
        if (_adjustments.Dyes.Count > 0)
        {
            ImGui.SameLine();
            if (UiHelpers.IconButton(FontAwesomeIcon.Undo, problem ?? "Take back all dyes that you tried", disabled: problem != null))
                Adjust(_adjustments with { Dyes = [] });
        }

        if (!_showsDyes)
            return;

        try
        {
            _gameDyes ??= GameDye.ReadAll();
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Dyes] The dyes of the game could not be read: {ex}");
            _gameDyes = [];
        }

        var slots = LookDyer.Slots.Where(slot => reader.WornItems.TryGetValue(slot, out var item) && item.Id.Id != 0).ToArray();
        if (slots.Length == 0)
        {
            ImGui.TextDisabled("This look wears nothing that can be dyed.");
            return;
        }

        var design = reader.Files.Look.Design;
        if (slots.Length > 1)
            DrawDyeRow("All pieces", slots, design, problem);
        foreach (var slot in slots)
            DrawDyeRow(reader.WornItems[slot].Name, [slot], design, problem);
        DrawAdjustmentNote("Pieces that cannot be dyed stay the same. Many mods only use the first dye, or none.");
    }

    private void DrawDyeRow(string name, EquipSlot[] slots, JObject design, string? problem)
    {
        using var id = ImRaii.PushId(slots.Length == 1 ? (int)slots[0] : -1);
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var size = ImGui.GetFrameHeight();
        var buttons = (size + spacing) * LookDyer.ChannelCount;
        ImGui.AlignTextToFramePadding();
        var width = ImGui.GetContentRegionAvail().X - buttons;
        var shown = AlbumUi.Shorten(name, width);
        Im.Text(shown);
        if (shown != name)
            Im.Tooltip.OnHover(name);

        ImGui.SameLine(ImGui.GetContentRegionMax().X - buttons + spacing);
        for (var channel = 0; channel < LookDyer.ChannelCount; ++channel)
        {
            if (channel > 0)
                ImGui.SameLine();
            using var channelId = ImRaii.PushId(channel);
            var dyes = slots.Select(slot => GetShownDye(design, slot, channel)).Distinct().ToArray();
            var dye = dyes.Length == 1 ? _gameDyes!.FirstOrDefault(item => item.Id == dyes[0]) : null;
            using (ImRaii.Disabled(problem != null))
                if (DrawDyeButton("##Dye", dye?.Color, size, dyes.Length > 1))
                {
                    _dyeFilter = string.Empty;
                    ImGui.OpenPopup(DyePopupId);
                }

            // What it says and not the color itself, for those who cannot tell them apart.
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? $"{(channel == 0 ? "First" : "Second")} dye: "
                + (dyes.Length > 1 ? "different ones" : dye?.Name ?? "none")
                + (slots.Any(slot => LookDyer.HasAdvancedDyes(design, slot))
                    ? "\nHas advanced dyes from Glamourer. Picking a dye takes them off." : string.Empty));
            DrawDyePopup(slots, channel, dyes.Length == 1 ? dyes[0] : null);
        }
    }

    /// <summary> Also one that was just picked, and is not in the picture yet. </summary>
    private byte GetShownDye(JObject design, EquipSlot slot, int channel)
        => _adjustments.Dyes.FirstOrDefault(dye => dye.Slot == slot && dye.Channel == channel)?.Dye ?? LookDyer.GetDye(design, slot, channel);

    private static bool DrawDyeButton(string label, Vector3? color, float size, bool isMixed = false)
    {
        var topLeft = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.InvisibleButton(label, new Vector2(size));
        var drawList = ImGui.GetWindowDrawList();
        var bottomRight = topLeft + new Vector2(size);
        var rounding = 4f * ImGuiHelpers.GlobalScale;
        if (color is { } filled)
            drawList.AddRectFilled(topLeft, bottomRight, ImGui.GetColorU32(new Vector4(filled, 1f)), rounding);
        else if (isMixed)
            drawList.AddText(topLeft + (new Vector2(size) - ImGui.CalcTextSize("...")) / 2f, ImGui.GetColorU32(DellowTheme.MutedText), "...");
        else
            drawList.AddLine(new Vector2(topLeft.X, bottomRight.Y), new Vector2(bottomRight.X, topLeft.Y), ImGui.GetColorU32(DellowTheme.MutedText));
        drawList.AddRect(topLeft, bottomRight, ImGui.GetColorU32(ImGui.IsItemHovered() ? DellowTheme.Accent : DellowTheme.Line), rounding);
        return isClicked;
    }

    private void DrawDyePopup(EquipSlot[] slots, int channel, byte? current)
    {
        using var popup = ImRaii.Popup(DyePopupId);
        if (!popup)
            return;

        var size = ImGui.GetFrameHeight();
        var spacing = 3f * ImGuiHelpers.GlobalScale;
        var width = (size + spacing) * DyesPerRow - spacing;
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##DyeFilter", "Search a dye...", ref _dyeFilter, 40);
        if (ImGui.Selectable("No dye", current == 0, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
            Pick(0);
        var isPicked = _adjustments.Dyes.Any(dye => dye.Channel == channel && slots.Contains(dye.Slot));
        if (isPicked && ImGui.Selectable("What it had before", false, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
            Adjust(_adjustments with { Dyes = [.. _adjustments.Dyes.Where(dye => dye.Channel != channel || !slots.Contains(dye.Slot))] });

        using var style = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(spacing));
        int? shade = null;
        var column = 0;
        foreach (var dye in _gameDyes!.Where(dye => dye.Name.Contains(_dyeFilter.Trim(), StringComparison.CurrentCultureIgnoreCase)))
        {
            // Each kind of color starts in a new row.
            column = shade == dye.Shade && column + 1 < DyesPerRow ? column + 1 : 0;
            shade = dye.Shade;
            if (column > 0)
                ImGui.SameLine();
            if (DrawDyeButton($"##{dye.Id}", dye.Color, size))
                Pick(dye.Id);
            Im.Tooltip.OnHover(dye.Name);
        }

        return;

        void Pick(byte dye)
        {
            Adjust(_adjustments with
            {
                Dyes = [.. _adjustments.Dyes.Where(old => old.Channel != channel || !slots.Contains(old.Slot)),
                    .. slots.Select(slot => new DyeChoice(slot, channel, dye))]
            });
            ImGui.CloseCurrentPopup();
        }
    }
}
