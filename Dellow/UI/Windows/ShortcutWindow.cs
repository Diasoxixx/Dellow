using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dellow.Services;
using ECommons.Automation;

namespace Dellow.UI.Windows;

/// <summary> A small window with buttons that open other plugins or run a command of the user. </summary>
public sealed class ShortcutWindow : DellowWindow
{
    private const float ButtonWidth = 120f;
    private const float ButtonHeight = 34f;
    private const float InputWidth = 240f;
    private const int MaximumNameLength = 40;
    // The chat of the game takes no more than 500 bytes, with the slash.
    private const int MaximumCommandBytes = 490;
    private const string EditorId = "ShortcutEditor";
    private const string OptionsId = "ShortcutOptions";

    private static readonly (string PluginName, string Name, FontAwesomeIcon Icon)[] Plugins =
    [
        ("Glamourer", "Glamourer", FontAwesomeIcon.Tshirt),
        ("Penumbra", "Penumbra", FontAwesomeIcon.BoxOpen),
        ("CustomizePlus", "Customize+", FontAwesomeIcon.Child)
    ];

    private readonly Dellow _dellow;
    private string _name = string.Empty;
    private string _command = string.Empty;
    /// <summary> The button that is being changed, or null for a new one. </summary>
    private Shortcut? _edited;
    private bool _opensEditor;
    private bool _opensOptions;

    internal ShortcutWindow(Dellow dellow)
        : base("Dellow Shortcuts")
    {
        _dellow = dellow;
        Size = new Vector2(290, 200);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(150, 90),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };
        TitleBarButtons.Add(new TitleBarButton
        {
            Icon = FontAwesomeIcon.Cog,
            IconOffset = new Vector2(2, 1.5f),
            Click = _ => _opensOptions = true,
            ShowTooltip = () => ImGui.SetTooltip("Options")
        });
    }

    private ShortcutSettings Settings
        => _dellow.Configuration.Shortcuts;

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var width = ImGui.GetContentRegionAvail().X;
        var hasBoards = SlappyPlugin.IsAvailable;
        var hasCards = hasBoards && _dellow.BoardHintWindow.IsDeveloper;
        var count = Plugins.Length + Settings.Own.Count + 2 + (hasBoards ? 1 : 0) + (hasCards ? 1 : 0);
        // A wide window gets more buttons in a row, but no holes at the end of the only one.
        var columns = Math.Clamp((int)((width + spacing) / (ButtonWidth * scale + spacing)), 1, count);
        var size = new Vector2(MathF.Floor((width - spacing * (columns - 1)) / columns), ButtonHeight * scale);
        var index = 0;

        var installed = Svc.PluginInterface.InstalledPlugins.Where(plugin => plugin.IsLoaded).ToArray();
        foreach (var (pluginName, name, icon) in Plugins)
        {
            var plugin = Array.Find(installed, plugin => plugin.InternalName.Equals(pluginName, StringComparison.OrdinalIgnoreCase));
            NextButton();
            if (AlbumUi.Button(name, icon, plugin == null ? $"{name} is not installed or turned off." : $"Open {name}", size, disabled: plugin == null))
                Run(() => Open(plugin!));
        }

        NextButton();
        if (AlbumUi.Button("Dellow", FontAwesomeIcon.BookOpen, "Open the album of Dellow", size))
            Run(_dellow.ToggleMainUI);

        if (hasBoards)
        {
            NextButton();
            if (AlbumUi.Button("Board hints", FontAwesomeIcon.Chess, "Show the best next move while you play chess or checkers in Slappy & Grabby", size))
                Run(_dellow.BoardHintWindow.Toggle);
        }

        if (hasCards)
        {
            NextButton();
            if (AlbumUi.Button("Card helper", FontAwesomeIcon.Dice, "Show the best move while you play blackjack or poker in Slappy & Grabby", size))
                Run(_dellow.CardHelperWindow.Toggle);
        }

        // The menu of a button can change the list.
        foreach (var (number, shortcut) in Settings.Own.ToArray().Index())
        {
            NextButton();
            DrawOwn(shortcut, number, size);
        }

        NextButton();
        if (AlbumUi.Button("Add", FontAwesomeIcon.Plus, "Add a button that runs a command, for example to open another plugin", size, AlbumButton.Plain))
            Edit(null);

        // Opened here, because the menu of a button closes everything that belongs to it.
        if (_opensEditor)
            ImGui.OpenPopup(EditorId);
        if (_opensOptions)
            ImGui.OpenPopup(OptionsId);
        DrawEditor();
        DrawOptions();
        _opensEditor = _opensOptions = false;
        return;

        void NextButton()
        {
            if (index++ % columns != 0)
                ImGui.SameLine();
        }
    }

    private void DrawOwn(Shortcut shortcut, int number, Vector2 size)
    {
        var padding = 20f * ImGuiHelpers.GlobalScale;
        if (AlbumUi.Button($"{AlbumUi.Shorten(shortcut.Name, size.X - padding)}##Own{number}", null,
                $"{shortcut.Name}\n{shortcut.Command}\nRight click to change, move or remove it.", size))
            Run(() => RunCommand(shortcut.Command));

        using var menu = ImRaii.ContextPopupItem($"##OwnMenu{number}");
        if (!menu)
            return;

        if (ImGui.MenuItem("Change..."))
            Edit(shortcut);
        if (ImGui.MenuItem("Move forward", string.Empty, false, number > 0))
            Move(number, number - 1);
        if (ImGui.MenuItem("Move back", string.Empty, false, number < Settings.Own.Count - 1))
            Move(number, number + 1);
        if (ImGui.MenuItem("Remove"))
        {
            Settings.Own.Remove(shortcut);
            _dellow.Configuration.Save();
        }
    }

    private void Move(int from, int to)
    {
        (Settings.Own[from], Settings.Own[to]) = (Settings.Own[to], Settings.Own[from]);
        _dellow.Configuration.Save();
    }

    private void Edit(Shortcut? shortcut)
    {
        _edited = shortcut;
        _name = shortcut?.Name ?? string.Empty;
        _command = shortcut?.Command ?? string.Empty;
        _opensEditor = true;
    }

    private void DrawEditor()
    {
        using var popup = ImRaii.Popup(EditorId);
        if (!popup)
            return;

        var width = InputWidth * ImGuiHelpers.GlobalScale;
        ImGui.TextUnformatted(_edited == null ? "New button" : "Change this button");
        if (_opensEditor)
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##ShortcutName", "Name of the button", ref _name, MaximumNameLength);
        var isDone = IsEntered();
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##ShortcutCommand", "Command, such as /xlplugins", ref _command, MaximumCommandBytes);
        isDone |= IsEntered();

        var command = CleanCommand(_command);
        isDone |= AlbumUi.Button(_edited == null ? "Add##Shortcut" : "Save##Shortcut", FontAwesomeIcon.Check,
            command == null ? "Write a command first." : string.Empty, kind: AlbumButton.Primary, disabled: command == null);
        if (!isDone || command == null)
            return;

        var shortcut = _edited ?? new Shortcut();
        shortcut.Command = command;
        shortcut.Name = _name.Trim() is { Length: > 0 } name ? name : command;
        if (_edited == null)
            Settings.Own.Add(shortcut);
        _dellow.Configuration.Save();
        ImGui.CloseCurrentPopup();
    }

    private static bool IsEntered()
        => ImGui.IsItemDeactivated() && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter));

    private void DrawOptions()
    {
        using var popup = ImRaii.Popup(OptionsId);
        if (!popup)
            return;

        var closes = Settings.ClosesAfterClick;
        if (ImGui.Checkbox("Close this window after a click", ref closes))
        {
            Settings.ClosesAfterClick = closes;
            _dellow.Configuration.Save();
        }

        AlbumUi.DrawMessage("/dellow shortcuts opens and closes it.");
    }

    /// <summary> Always with a slash, so that nothing is said in the chat by accident. Null if there is no command. </summary>
    private static string? CleanCommand(string text)
    {
        var command = text.Trim().TrimStart('/').TrimStart();
        return command.Length == 0 ? null : $"/{command}";
    }

    /// <summary> Runs it before the next frame, because other plugins may not expect it while windows are drawn. </summary>
    private void Run(Action action)
    {
        _dellow.QueueAction(action);
        if (Settings.ClosesAfterClick)
            IsOpen = false;
    }

    private static void Open(IExposedPlugin plugin)
    {
        try
        {
            if (plugin.HasMainUi)
                plugin.OpenMainUi();
            else if (plugin.HasConfigUi)
                plugin.OpenConfigUi();
            else
                Notify.Error($"{plugin.Name} has no window to open.");
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not open {plugin.InternalName}: {ex}");
            Notify.Error($"{plugin.Name} could not be opened.");
        }
    }

    private static void RunCommand(string text)
    {
        // The settings file can be changed by hand.
        if (CleanCommand(text) is not { } command)
            return;

        try
        {
            // Commands of plugins first. The game itself knows the others.
            if (!Svc.Commands.ProcessCommand(command))
                Chat.ExecuteCommand(command);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not run {command}: {ex}");
            Notify.Error($"\"{command}\" could not be run.");
        }
    }
}
