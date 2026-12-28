namespace Dellow.Models;

/// <summary> The window with buttons that open other plugins. </summary>
public sealed class ShortcutSettings
{
    /// <summary> The buttons that the user added, in the order in which they are shown. </summary>
    public List<Shortcut> Own { get; set => field = value ?? []; } = [];

    /// <summary> Whether the window goes away once something was opened with it. </summary>
    public bool ClosesAfterClick { get; set; }
}

/// <summary> A button that runs a chat command. </summary>
public sealed class Shortcut
{
    public string Name { get; set => field = value ?? string.Empty; } = string.Empty;

    /// <summary> The whole command, with the slash. </summary>
    public string Command { get; set => field = value ?? string.Empty; } = string.Empty;
}
