using System.Collections.Concurrent;
using System.Reflection;
using Dalamud.Plugin.Ipc;
using ECommons.Reflection;
using Dellow.Services;

namespace Dellow.Integrations;

public sealed partial class MareIpc : IpcSubscriber
{
    private const string LightlessSyncPluginKey = "LightlessSync";
    private const string SnowcloakPluginKey = "Snowcloak";
    private const string MareSempiternePluginKey = "MareSempiterne";
    private const string LaciSynchroniPluginKey = "LaciSynchroni";
    private const string PlayerSyncDisplayName = "Player Sync";
    private const string MareSynchronosNamespacePrefix = "MareSynchronos";
    private const string LightlessHandledAddressesIpc = "LightlessSync.GetHandledAddresses";
    private const string SnowcloakHandledAddressesIpc = "Snowcloak.GetHandledAddresses";
    private const string PlayerSyncHandledAddressesIpc = "PlayerSync.GetHandledAddresses";
    private const string LaciHandledAddressesIpc = "LaciSynchroni.GetHandledAddresses";

    // Asking Dalamud takes a while for plugins that are not installed, and this is asked for every single file and person.
    // A plugin that changes is noticed right away, see HandlePluginListChanged.
    private const long LoadedLifetimeMs = 1_000;
    private readonly ConcurrentDictionary<string, (long Time, bool IsLoaded)> _loadedPlugins = new();

    private bool _isUiOpen;

    private readonly Dictionary<string, MarePluginInfo> _marePlugins = new()
    {
        { LightlessSyncPluginKey, new MarePluginInfo(LightlessSyncPluginKey, LightlessSyncPluginKey) },
        { SnowcloakPluginKey, new MarePluginInfo(SnowcloakPluginKey, SnowcloakPluginKey) },
        { MareSempiternePluginKey, new MarePluginInfo(PlayerSyncDisplayName, MareSynchronosNamespacePrefix) },
        { LaciSynchroniPluginKey, new MarePluginInfo(LaciSynchroniPluginKey, LaciSynchroniPluginKey) }
    };

    private class MarePluginInfo
    {
        public string PluginName { get; }
        public string NamespacePrefix { get; }
        public bool IsAvailable { get; set; }
        public object? Plugin { get; set; }
        public object? PairManager { get; set; }
        public object? FileCacheManager { get; set; }
        public MethodInfo? FileCacheLookupMethod { get; set; }
        public object? CompressedCopies { get; set; }
        public MethodInfo? CompressedCopyLookupMethod { get; set; }

        public MarePluginInfo(string pluginName, string namespacePrefix)
        {
            PluginName = pluginName;
            NamespacePrefix = namespacePrefix;
        }
    }

    public MareIpc() : base(LightlessSyncPluginKey)
    {
        _lightlessSyncHandledAddresses =
            Svc.PluginInterface.GetIpcSubscriber<List<nint>>(LightlessHandledAddressesIpc);
        _snowcloakSyncHandledAddresses =
            Svc.PluginInterface.GetIpcSubscriber<List<nint>>(SnowcloakHandledAddressesIpc);
        _playerSyncHandledAddresses =
            Svc.PluginInterface.GetIpcSubscriber<List<nint>>(PlayerSyncHandledAddressesIpc);
        _laciSyncHandledAddresses =
            Svc.PluginInterface.GetIpcSubscriber<List<nint>>(LaciHandledAddressesIpc);
    }

    private ICallGateSubscriber<List<nint>>? _lightlessSyncHandledAddresses;
    private ICallGateSubscriber<List<nint>>? _snowcloakSyncHandledAddresses;
    private ICallGateSubscriber<List<nint>>? _playerSyncHandledAddresses;
    private ICallGateSubscriber<List<nint>>? _laciSyncHandledAddresses;

    private bool IsPluginActive(string pluginKey)
    {
        if (!_marePlugins.TryGetValue(pluginKey, out var pluginInfo)) return false;

        pluginInfo.IsAvailable = IsSyncPluginLoaded(pluginKey);
        return pluginInfo.IsAvailable;
    }

    private bool IsSyncPluginLoaded(string pluginKey)
    {
        var now = Environment.TickCount64;
        if (_loadedPlugins.TryGetValue(pluginKey, out var known) && now - known.Time < LoadedLifetimeMs)
            return known.IsLoaded;

        var isLoaded = IsPluginLoaded(pluginKey);
        _loadedPlugins[pluginKey] = (now, isLoaded);
        return isLoaded;
    }

    public override bool IsReady()
    {
        RefreshPluginAvailability();
        return _marePlugins.Values.Any(plugin => plugin.IsAvailable);
    }

    public Dictionary<string, bool> GetMarePluginStatus()
    {
        RefreshPluginAvailability();
        return _marePlugins.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.IsAvailable);
    }

    public void SetUiOpen(bool isOpen)
    {
        if (_isUiOpen == isOpen) return;
        _isUiOpen = isOpen;

        PluginLog.Debug($"UI {(isOpen ? "opened" : "closed")}");
    }

    private void InitializeAllPlugins()
    {
        foreach (var kvp in _marePlugins)
        {
            var pluginName = kvp.Key;
            var pluginInfo = kvp.Value;

            if (pluginInfo.Plugin != null) continue; // Already initialized

            if (!IsSyncPluginLoaded(pluginName) || !TryGetLoadedPluginInstance(pluginName, out var marePlugin))
            {
                pluginInfo.IsAvailable = false;
                continue;
            }

            try
            {
                if (GetPluginServiceProvider(marePlugin) is not { } serviceProvider)
                {
                    PluginLog.Warning($"[Mare IPC] Could not get Services for {pluginName}. Plugin may still be loading.");
                    pluginInfo.IsAvailable = false;
                    continue;
                }

                var pairManagerType = marePlugin.GetType().Assembly
                    .GetType($"{pluginInfo.NamespacePrefix}.PlayerData.Pairs.PairManager");
                if (pairManagerType != null)
                {
                    pluginInfo.PairManager = serviceProvider.GetService(pairManagerType);
                    if (pluginInfo.PairManager == null)
                        PluginLog.Warning($"[Mare IPC] Could not get PairManager service for {pluginName}.");
                }

                var fileCacheManagerType = marePlugin.GetType().Assembly
                    .GetType($"{pluginInfo.NamespacePrefix}.FileCache.FileCacheManager");
                if (fileCacheManagerType != null)
                {
                    pluginInfo.FileCacheManager = serviceProvider.GetService(fileCacheManagerType);
                    if (pluginInfo.FileCacheManager != null)
                    {
                        pluginInfo.FileCacheLookupMethod = FindFileCacheLookupMethod(fileCacheManagerType);

                        if (pluginInfo.FileCacheLookupMethod == null)
                            PluginLog.Warning(
                                $"[Mare IPC] Could not find a usable file cache lookup method in FileCacheManager for {pluginName}.");
                    }
                }

                // Only Player Sync has this.
                if (marePlugin.GetType().Assembly.GetType(CompressedCopiesTypeName) is { } copiesType)
                {
                    pluginInfo.CompressedCopies = serviceProvider.GetService(copiesType);
                    pluginInfo.CompressedCopyLookupMethod = FindCompressedCopyLookupMethod(copiesType);
                }

                // Last, because others can ask for files at the same time and would take it for finished.
                pluginInfo.IsAvailable = true;
                pluginInfo.Plugin = marePlugin;
                PluginLog.Information($"[Mare IPC] {pluginName} initialization complete.");
            }
            catch (Exception e)
            {
                PluginLog.Error($"[Mare IPC] An exception occurred during {pluginName} initialization: {e}");
                pluginInfo.IsAvailable = false;
                pluginInfo.Plugin = null;
            }
        }
    }

    public override void HandlePluginListChanged(IEnumerable<string> affectedPluginNames)
    {
        _loadedPlugins.Clear();
        foreach (var name in affectedPluginNames)
        {
            if (_marePlugins.TryGetValue(name, out var info))
            {
                PluginLog.Debug($"[Mare IPC] Managed plugin {name} was affected. Resetting cache.");
                ResetPluginInfo(info);
            }
        }

        if (affectedPluginNames.Intersect(_marePlugins.Keys).Any())
        {
            var isAvailable = IsReady();
            if (isAvailable != _wasAvailable)
            {
                PluginLog.Information(
                    $"[{string.Join("/", _marePlugins.Keys)} IPC] A managed plugin's state changed via plugin list event: {_wasAvailable} -> {isAvailable}");
                _wasAvailable = isAvailable;
            }
        }
    }

    protected override void OnPluginStateChanged(bool isAvailable, bool wasAvailable)
    {
        PluginLog.Information($"[Mare IPC] Plugin state changed: {wasAvailable} -> {isAvailable}. Resetting cache.");

        foreach (var pluginInfo in _marePlugins.Values)
        {
            ResetPluginInfo(pluginInfo);
        }
    }

    private void ResetPluginInfo(MarePluginInfo pluginInfo)
    {
        pluginInfo.IsAvailable = false;
        pluginInfo.Plugin = null;
        pluginInfo.PairManager = null;
        pluginInfo.FileCacheManager = null;
        pluginInfo.FileCacheLookupMethod = null;
        pluginInfo.CompressedCopies = null;
        pluginInfo.CompressedCopyLookupMethod = null;
        _recentAddresses.Clear();
        _shownPairs.Clear();
    }

    private void RefreshPluginAvailability()
    {
        foreach (var (pluginKey, pluginInfo) in _marePlugins)
            pluginInfo.IsAvailable = IsSyncPluginLoaded(pluginKey);
    }

    private static IServiceProvider? GetPluginServiceProvider(object plugin)
    {
        var host = plugin.GetFoP("_host");
        if (host?.GetFoP("Services") is IServiceProvider serviceProvider)
            return serviceProvider;

        // Lightless wraps its host behind the plugin lifecycle object.
        var lifecycle = plugin.GetFoP("_lifecycle");
        host = lifecycle?.GetFoP("_host");
        return host?.GetFoP("Services") as IServiceProvider;
    }
}
