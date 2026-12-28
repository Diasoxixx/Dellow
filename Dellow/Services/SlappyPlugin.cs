using Dellow.Services.BoardGames;

namespace Dellow.Services;

/// <summary> Finds the running plugin Slappy and Grabby. Does not keep it alive, so that it can be updated. </summary>
internal sealed class SlappyPlugin
{
    public const string Title = "Slappy & Grabby";
    private const long FindIntervalMs = 2_000;

    private readonly WeakReference<object?> _plugin = new(null);
    private long _nextFind;

    public static bool IsAvailable
        => IpcSubscriber.IsPluginLoaded(SlappyBoardReader.PluginName);

    /// <summary> Null while the plugin is still starting. </summary>
    public object? Find()
    {
        var now = Environment.TickCount64;
        if (_plugin.TryGetTarget(out var plugin) && plugin != null && now < _nextFind)
            return plugin;

        _nextFind = now + FindIntervalMs;
        IpcSubscriber.TryGetLoadedPluginInstance(SlappyBoardReader.PluginName, out plugin);
        _plugin.SetTarget(plugin);
        return plugin;
    }

    /// <summary> The plugin that was found last. </summary>
    public object? Current
        => _plugin.TryGetTarget(out var plugin) ? plugin : null;

    public void Forget()
    {
        _nextFind = 0;
        _plugin.SetTarget(null);
    }
}
