namespace Dellow;

public enum NotificationLevel
{
    All,
    ProblemsOnly,
    None
}

/// <summary>
/// The notifications of Dellow, which can be turned off. Being in the namespace of Dellow, this comes before the class of
/// ECommons with the same name. What is not shown is written into the log.
/// </summary>
internal static class Notify
{
    /// <summary> Null shows all of them. </summary>
    public static Configuration? Configuration { get; set; }

    public static bool Shows(bool isProblem)
        => Configuration?.Notifications switch
        {
            NotificationLevel.ProblemsOnly => isProblem,
            NotificationLevel.None => false,
            _ => true
        };

    public static void Success(string text)
    {
        if (Shows(false))
            ECommons.ImGuiMethods.Notify.Success(text);
        else
            Log(text);
    }

    public static void Info(string text)
    {
        if (Shows(false))
            ECommons.ImGuiMethods.Notify.Info(text);
        else
            Log(text);
    }

    public static void Warning(string text)
    {
        if (Shows(true))
            ECommons.ImGuiMethods.Notify.Warning(text);
        else
            Log(text);
    }

    public static void Error(string text)
    {
        if (Shows(true))
            ECommons.ImGuiMethods.Notify.Error(text);
        else
            Log(text);
    }

    private static void Log(string text)
        => PluginLog.Information($"[Notification] {text}");
}
