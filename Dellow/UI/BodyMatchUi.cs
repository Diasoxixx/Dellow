using Dellow.Services.Bodies;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;

namespace Dellow.UI;

/// <summary> Shows how gear goes with a body, everywhere in the same way. </summary>
internal static class BodyMatchUi
{
    /// <summary> The parts of an outfit that show skin. </summary>
    public const RaceConversionParts Parts =
        RaceConversionParts.Body | RaceConversionParts.Hands | RaceConversionParts.Legs | RaceConversionParts.Feet;

    private static readonly (RaceConversionParts Part, EquipSlot Slot)[] Slots =
    [
        (RaceConversionParts.Body, EquipSlot.Body), (RaceConversionParts.Hands, EquipSlot.Hands),
        (RaceConversionParts.Legs, EquipSlot.Legs), (RaceConversionParts.Feet, EquipSlot.Feet)
    ];

    private static readonly Vector4 Fits = new(0.49f, 0.83f, 0.55f, 1f);
    private static readonly Vector4 Close = new(0.95f, 0.78f, 0.36f, 1f);
    private static readonly Vector4 WontFit = new(0.96f, 0.45f, 0.42f, 1f);

    /// <summary> The piece that fits the worst counts for the whole outfit. Null if the look has none of the parts. </summary>
    public static BodyMatch? Compare(LookBody look, LookBody wearer, RaceConversionParts parts)
        => BodyMatch.GetWorst(Slots.Where(item => parts.HasFlag(item.Part)).Select(item => look.Pieces.GetValueOrDefault(item.Slot))
            .OfType<GearBody>().Select(piece => BodyMatch.Compare(piece, wearer)));

    public static string GetName(BodyFitness fitness)
        => fitness switch
        {
            BodyFitness.Fits => "Fits",
            BodyFitness.Close => "Close",
            BodyFitness.WontFit => "Won't fit",
            _ => "Can't tell"
        };

    public static string Describe(BodyMatch? match)
        => match == null ? string.Empty : $"{GetName(match.Fitness)}: {match.Reason}";

    public static void DrawLabel(BodyMatch match)
    {
        ImGui.TextColored(GetColor(match.Fitness), GetName(match.Fitness));
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover(match.Reason);
    }

    /// <summary> A small label in the corner of the photo that was just drawn. There is none if nothing is known. </summary>
    public static void DrawBadge(BodyMatch match)
    {
        if (match.Fitness == BodyFitness.Unknown || !ImGui.IsItemVisible())
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var text = GetName(match.Fitness);
        var padding = new Vector2(6f, 2f) * scale;
        var size = ImGui.CalcTextSize(text) + padding * 2f;
        var topLeft = new Vector2(ImGui.GetItemRectMax().X - size.X - 11f * scale, ImGui.GetItemRectMin().Y + 11f * scale);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(topLeft, topLeft + size, ImGui.GetColorU32(GetColor(match.Fitness)), 5f * scale);
        drawList.AddText(topLeft + padding, ImGui.GetColorU32(DellowTheme.Background), text);
    }

    private static Vector4 GetColor(BodyFitness fitness)
        => fitness switch
        {
            BodyFitness.Fits => Fits,
            BodyFitness.Close => Close,
            BodyFitness.WontFit => WontFit,
            _ => DellowTheme.MutedText
        };
}
