using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Windowing;

namespace Dellow.UI;

/// <summary> The dark pink look of all Dellow windows, no matter which style is set in Dalamud. </summary>
internal static class DellowTheme
{
    public static readonly Vector4 Background = FromHex(0x1A1319);
    public static readonly Vector4 Panel = FromHex(0x251B23);
    public static readonly Vector4 Control = FromHex(0x3A2934);
    public static readonly Vector4 ControlHovered = FromHex(0x4A3542);
    public static readonly Vector4 Line = FromHex(0x4D3644);
    public static readonly Vector4 Text = FromHex(0xF8E9EF);
    public static readonly Vector4 MutedText = FromHex(0xC3A3B1);
    public static readonly Vector4 Accent = FromHex(0xF07FA8);
    public static readonly Vector4 AccentHovered = FromHex(0xF79BBC);
    public static readonly Vector4 AccentActive = FromHex(0xD96A93);
    public static readonly Vector4 AccentText = FromHex(0x33091A);
    public static readonly Vector4 Selected = FromHex(0x5A3045);

    private const float TitleSize = 23f;

    private static readonly (ImGuiCol Slot, Vector4 Color)[] Colors =
    [
        (ImGuiCol.Text, Text),
        (ImGuiCol.TextDisabled, MutedText),
        (ImGuiCol.WindowBg, Background),
        (ImGuiCol.ChildBg, Vector4.Zero),
        (ImGuiCol.PopupBg, Panel),
        (ImGuiCol.Border, Line),
        (ImGuiCol.BorderShadow, Vector4.Zero),
        (ImGuiCol.FrameBg, Control),
        (ImGuiCol.FrameBgHovered, ControlHovered),
        (ImGuiCol.FrameBgActive, ControlHovered),
        (ImGuiCol.TitleBg, Panel),
        (ImGuiCol.TitleBgActive, Panel),
        (ImGuiCol.TitleBgCollapsed, Panel),
        (ImGuiCol.MenuBarBg, Panel),
        (ImGuiCol.ScrollbarBg, Vector4.Zero),
        (ImGuiCol.ScrollbarGrab, Line),
        (ImGuiCol.ScrollbarGrabHovered, Selected),
        (ImGuiCol.ScrollbarGrabActive, AccentActive),
        (ImGuiCol.CheckMark, Accent),
        (ImGuiCol.SliderGrab, Accent),
        (ImGuiCol.SliderGrabActive, AccentHovered),
        (ImGuiCol.Button, Control),
        (ImGuiCol.ButtonHovered, Selected),
        (ImGuiCol.ButtonActive, AccentActive),
        (ImGuiCol.Header, Selected),
        (ImGuiCol.HeaderHovered, ControlHovered),
        (ImGuiCol.HeaderActive, AccentActive),
        (ImGuiCol.Separator, Line),
        (ImGuiCol.SeparatorHovered, Accent),
        (ImGuiCol.SeparatorActive, Accent),
        (ImGuiCol.ResizeGrip, Line),
        (ImGuiCol.ResizeGripHovered, Accent),
        (ImGuiCol.ResizeGripActive, AccentActive),
        (ImGuiCol.Tab, Control),
        (ImGuiCol.TabHovered, AccentActive),
        (ImGuiCol.TabActive, Selected),
        (ImGuiCol.TabUnfocused, Control),
        (ImGuiCol.TabUnfocusedActive, Selected),
        (ImGuiCol.TableHeaderBg, Control),
        (ImGuiCol.TableBorderStrong, Line),
        (ImGuiCol.TableBorderLight, Line),
        (ImGuiCol.TableRowBg, Vector4.Zero),
        (ImGuiCol.TableRowBgAlt, Control with { W = 0.35f }),
        (ImGuiCol.TextSelectedBg, AccentActive with { W = 0.5f }),
        (ImGuiCol.NavHighlight, Accent),
        (ImGuiCol.ModalWindowDimBg, new Vector4(0f, 0f, 0f, 0.55f))
    ];

    // In pixels at the normal size of the interface.
    private static readonly (ImGuiStyleVar Variable, float Value)[] Sizes =
    [
        (ImGuiStyleVar.WindowRounding, 12f),
        (ImGuiStyleVar.ChildRounding, 12f),
        (ImGuiStyleVar.PopupRounding, 8f),
        (ImGuiStyleVar.FrameRounding, 10f),
        (ImGuiStyleVar.GrabRounding, 8f),
        (ImGuiStyleVar.TabRounding, 8f),
        (ImGuiStyleVar.ScrollbarRounding, 8f),
        (ImGuiStyleVar.ScrollbarSize, 12f),
        (ImGuiStyleVar.GrabMinSize, 14f),
        (ImGuiStyleVar.WindowBorderSize, 1f),
        (ImGuiStyleVar.PopupBorderSize, 1f),
        (ImGuiStyleVar.ChildBorderSize, 1f),
        (ImGuiStyleVar.FrameBorderSize, 0f)
    ];

    private static readonly (ImGuiStyleVar Variable, Vector2 Value)[] Spacings =
    [
        (ImGuiStyleVar.WindowPadding, new Vector2(12f, 12f)),
        (ImGuiStyleVar.FramePadding, new Vector2(8f, 5f)),
        (ImGuiStyleVar.ItemSpacing, new Vector2(8f, 7f)),
        (ImGuiStyleVar.ItemInnerSpacing, new Vector2(6f, 5f)),
        (ImGuiStyleVar.CellPadding, new Vector2(5f, 4f))
    ];

    private static IFontHandle? _titleFont;

    public static void Push()
    {
        var scale = ImGuiHelpers.GlobalScale;
        foreach (var (slot, color) in Colors)
            ImGui.PushStyleColor(slot, color);
        foreach (var (variable, value) in Sizes)
            ImGui.PushStyleVar(variable, value * scale);
        foreach (var (variable, value) in Spacings)
            ImGui.PushStyleVar(variable, value * scale);
    }

    public static void Pop()
    {
        ImGui.PopStyleVar(Sizes.Length + Spacings.Length);
        ImGui.PopStyleColor(Colors.Length);
    }

    public static void LoadFonts()
        => _titleFont = Svc.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(
            build => build.OnPreBuild(toolkit => toolkit.AddDalamudDefaultFont(TitleSize)));

    public static void Dispose()
    {
        _titleFont?.Dispose();
        _titleFont = null;
    }

    /// <summary> Draws a heading. Uses the normal font until the large one is ready. </summary>
    public static void DrawTitle(string text)
    {
        using var _ = _titleFont is { Available: true } font ? font.Push() : null;
        ImGui.TextUnformatted(text);
    }

    public static Vector2 GetTitleSize(string text)
    {
        using var _ = _titleFont is { Available: true } font ? font.Push() : null;
        return ImGui.CalcTextSize(text);
    }

    private static Vector4 FromHex(uint color)
        => new((color >> 16 & 0xFF) / 255f, (color >> 8 & 0xFF) / 255f, (color & 0xFF) / 255f, 1f);
}

/// <summary> A window with the look of Dellow, including its title bar. </summary>
public abstract class DellowWindow(string name, ImGuiWindowFlags flags = ImGuiWindowFlags.None) : Window(name, flags)
{
    public override void PreDraw()
    {
        base.PreDraw();
        DellowTheme.Push();
    }

    public override void PostDraw()
    {
        DellowTheme.Pop();
        base.PostDraw();
    }
}
