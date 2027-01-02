using Dalamud.Interface.Colors;
using Dellow.Services.Glow;
using Dellow.Services.World;

namespace Dellow.UI.Windows;

/// <summary> Who of the other players is seen, and the effect around those who target the own character. </summary>
public sealed class VisibilityWindow : DellowWindow
{
    private const float ControlWidth = 200f;

    private static readonly (GlowStyle Style, string Name)[] GlowStyles =
    [
        (GlowStyle.Hearts, "Hearts (cute)"),
        (GlowStyle.Paws, "Cat paws (cute)"),
        (GlowStyle.Butterflies, "Butterflies (cute)"),
        (GlowStyle.MagicCircle, "Magic circle (cool)"),
        (GlowStyle.Spirals, "Spirals of light (cool)")
    ];

    private readonly Dellow _dellow;

    internal VisibilityWindow(Dellow dellow)
        : base("Dellow Visibility (experimental)###DellowVisibility", ImGuiWindowFlags.AlwaysAutoResize)
        => _dellow = dellow;

    private Configuration Configuration
        => _dellow.Configuration;

    public override void Draw()
    {
        DrawCrowd();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        DrawGlow();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        if (AlbumUi.Button("Who targeted me...", FontAwesomeIcon.List, "Opens the list of everyone who targeted you. Point at a name to see an arrow above that person.\n"
                                                                      + "You can also write /dellow targets in the chat."))
            _dellow.TargeterWindow.IsOpen = true;
        ImGui.SameLine();
        if (AlbumUi.Button("Emotes on me...", FontAwesomeIcon.Heart, "Opens the list of the emotes that others used on you, and lets you answer with the same one.\n"
                                                                     + "You can also write /dellow emotes in the chat."))
            _dellow.TargeterWindow.ShowEmotes();
    }

    private void DrawCrowd()
    {
        var hider = _dellow.CrowdHider;
        var hides = Configuration.HidesCrowd;
        if (ImGui.Checkbox("Hide other players", ref hides))
            hider.SetOn(hides);

        Im.Tooltip.OnHover("They disappear together with their minions, mounts and pets. Only you see this.\n"
                           + "In duties, everyone is shown.\nYou can also write /dellow crowd in the chat.");
        // Always there, as the window would change its size otherwise.
        ImGui.SameLine();
        if (hider.Problem is { } problem)
            ImGui.TextColored(ImGuiColors.DalamudYellow, problem);
        else
            ImGui.TextDisabled(!hides ? "Off" : Targeters.IsInDuty ? "Everyone is shown in duties" : $"{hider.HiddenPeople} hidden right now");

        using var d = ImRaii.Disabled(!hides);
        ImGui.Spacing();
        ImGui.TextUnformatted("Keep these visible:");
        using var indent = ImRaii.PushIndent();
        var crowd = Configuration.Crowd;
        DrawSwitch("People who target me", "Someone who is hidden appears as soon as they target you.", crowd.KeepsTargeters, isOn => crowd.KeepsTargeters = isOn);
        DrawSwitch("People I am synced with", "Everyone near whom your sync plugin shows you.", crowd.KeepsSynced, isOn => crowd.KeepsSynced = isOn);
        DrawSwitch("Friends", "Everyone in your friend list.", crowd.KeepsFriends, isOn => crowd.KeepsFriends = isOn);
        DrawSwitch("Free company members",
            "Everyone with the tag and the home world of your free company.\n"
            + "On other worlds there are no tags. Open the member list of your free company once after you log in,\nand Dellow knows them there, too.",
            crowd.KeepsFreeCompany, isOn => crowd.KeepsFreeCompany = isOn);
        DrawSwitch("Party and alliance", "The people in your party, also outside of duties.", crowd.KeepsParty, isOn => crowd.KeepsParty = isOn);

        ImGui.Spacing();
        var stay = crowd.StaySeconds;
        ImGui.SetNextItemWidth(ControlWidth * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt("Hide again after", ref stay, 0, 60, "%d seconds", ImGuiSliderFlags.AlwaysClamp))
            crowd.StaySeconds = stay;
        if (ImGui.IsItemDeactivatedAfterEdit())
            Configuration.Save();
        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, "How long someone stays after they stop targeting you.");
    }

    private void DrawSwitch(string name, string tooltip, bool isOn, Action<bool> set)
    {
        if (ImGui.Checkbox(name, ref isOn))
        {
            set(isOn);
            Configuration.Save();
        }

        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, tooltip);
    }

    private void DrawPercent(string name, string tooltip, int value, int lowest, int highest, Action<int> set)
    {
        ImGui.SetNextItemWidth(ControlWidth * ImGuiHelpers.GlobalScale);
        if (ImGui.SliderInt(name, ref value, lowest, highest, "%d%%", ImGuiSliderFlags.AlwaysClamp))
            set(value);
        if (ImGui.IsItemDeactivatedAfterEdit())
            Configuration.Save();
        Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, tooltip);
    }

    private void DrawGlow()
    {
        var settings = Configuration.TargeterGlow;
        DrawSwitch("Show a 3D effect around people who target me",
            "Only you see it. It works with and without hiding the others.\n"
            + "It stays when you hide the interface of the game. It is not shown in duties, cutscenes and GPose.\n"
            + "Behind a wall, it is weaker.\nYou can also write /dellow glow in the chat.",
            settings.IsOn, isOn => settings.IsOn = isOn);

        using var indent = ImRaii.PushIndent();
        ImGui.SetNextItemWidth(ControlWidth * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("##GlowStyle", Array.Find(GlowStyles, item => item.Style == settings.Style).Name))
        {
            if (combo)
                foreach (var (style, name) in GlowStyles)
                    if (ImGui.Selectable(name, style == settings.Style))
                    {
                        settings.Style = style;
                        Configuration.Save();
                        _dellow.TargeterGlow.Preview();
                    }
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Try it on me", FontAwesomeIcon.Magic, "Shows it around your own character for a few seconds."))
            _dellow.TargeterGlow.Preview();

        var color = settings.Color ?? GlowPainter.GetColors(settings.Style).Main;
        if (ImGui.ColorEdit3("Color##Glow", ref color, ImGuiColorEditFlags.NoInputs))
        {
            settings.Color = color;
            Configuration.Save();
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Color of the style", FontAwesomeIcon.Undo, "Go back to the colors that belong to the effect.", disabled: settings.Color == null))
        {
            settings.Color = null;
            Configuration.Save();
        }

        DrawPercent("Opacity", "How strongly you see the effect and its arrow. Less lets you see more of the person behind it.",
            settings.Opacity, GlowSettings.MinimumOpacity, 100, value => settings.Opacity = value);
        using (ImRaii.Disabled(settings.IsArrowOnly))
            DrawPercent("Particles", "How many small things fly around the person, such as hearts, paws or sparks.\n100% is the usual number, and 0% leaves them out.",
                settings.Density, 0, GlowSettings.MaximumDensity, value => settings.Density = value);
        DrawSwitch("Only an arrow above the head", "Leaves out everything around the person. The arrow has the color of the effect.",
            settings.IsArrowOnly, isOnly => settings.IsArrowOnly = isOnly);
        DrawSwitch("Not while I target them, too",
            "The effect disappears from someone as soon as you target them back, and returns when you target someone else.\n"
            + "It still shows when you point at them in a list.",
            settings.HidesWhenTargetedBack, hides => settings.HidesWhenTargetedBack = hides);
    }
}
