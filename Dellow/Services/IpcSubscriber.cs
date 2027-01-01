using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using ECommons.EzIpcManager;
using ECommons.Reflection;

namespace Dellow.Services;

public abstract class IpcSubscriber
{
    // Asking Dalamud takes a while for plugins that are not installed, and this is asked for every single file and person.
    // A plugin that changes is noticed right away, see ForgetLoadedPlugins.
    private const long LoadedLifetimeMs = 1_000;
    // Dalamud looks through all plugins for these.
    private const long MissingLifetimeMs = 5_000;
    private static readonly ConcurrentDictionary<string, (long Time, bool IsLoaded)> LoadedPlugins = new(StringComparer.OrdinalIgnoreCase);

    protected readonly string _identifier;
    protected bool _wasAvailable;
    private volatile bool _isNew;

    public IpcSubscriber(string identifier)
    {
        _identifier = identifier;
        EzIPC.Init(this, identifier, SafeWrapper.AnyException);
        _wasAvailable = IsPluginLoaded();
    }

    protected bool IsPluginLoaded()
    {
        return IsPluginLoaded(_identifier);
    }

    /// <summary> Dalamud has loaded or unloaded a plugin. </summary>
    public static void ForgetLoadedPlugins()
        => LoadedPlugins.Clear();

    protected internal static bool IsPluginLoaded(string identifier)
    {
        var now = Environment.TickCount64;
        if (LoadedPlugins.TryGetValue(identifier, out var known) && now - known.Time < (known.IsLoaded ? LoadedLifetimeMs : MissingLifetimeMs))
            return known.IsLoaded;

        var isLoaded = AskIfPluginIsLoaded(identifier);
        LoadedPlugins[identifier] = (now, isLoaded);
        return isLoaded;
    }

    private static bool AskIfPluginIsLoaded(string identifier)
    {
        var installedPlugin = Svc.PluginInterface.InstalledPlugins
            .Where(plugin => string.Equals(plugin.InternalName, identifier, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(plugin => plugin.IsLoaded)
            .FirstOrDefault();

        if (installedPlugin != null)
            return installedPlugin.IsLoaded;

        return DalamudReflector.TryGetDalamudPlugin(identifier, out _, true, true);
    }

    protected internal static bool TryGetLoadedPluginInstance(string identifier, [NotNullWhen(true)] out object? plugin)
    {
        plugin = null;

        if (!IsPluginLoaded(identifier))
            return false;

        if (!DalamudReflector.TryGetDalamudPlugin(identifier, out var loadedPlugin, true, true))
            return false;

        plugin = loadedPlugin;
        return true;
    }

    public virtual bool IsReady()
    {
        return IsPluginLoaded();
    }

    public virtual void HandlePluginListChanged(IEnumerable<string> affectedPluginNames)
    {
        if (affectedPluginNames.Contains(_identifier))
        {
            var isAvailable = IsReady();
            if (isAvailable != _wasAvailable)
            {
                PluginLog.Information(
                    $"[{_identifier} IPC] Plugin state changed via plugin list event: {_wasAvailable} -> {isAvailable}");
                OnPluginStateChanged(isAvailable, _wasAvailable);
                _wasAvailable = isAvailable;
                _isNew = isAvailable;
            }
            else if (isAvailable)
            {
                // An update can unload and load it before this is called. What was found in the old one is of no use anymore.
                PluginLog.Information($"[{_identifier} IPC] The plugin was loaded again or updated.");
                OnPluginStateChanged(false, true);
                OnPluginStateChanged(true, false);
                _isNew = true;
            }
        }
    }

    /// <summary> Returns true once after the plugin was loaded again, as soon as it can be used. </summary>
    public bool TakeReload()
    {
        if (!_isNew || !IsReady())
            return false;

        _isNew = false;
        return true;
    }

    protected virtual void OnPluginStateChanged(bool isAvailable, bool wasAvailable)
    {
    }
}
