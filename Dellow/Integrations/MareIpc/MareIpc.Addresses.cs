using System.Collections.Concurrent;
using Dalamud.Plugin.Ipc;
using ECommons.GameFunctions;

namespace Dellow.Integrations;

public sealed partial class MareIpc
{
    // Shorter than the time between two updates of the list of people.
    private const long AddressLifetimeMs = 100;
    private readonly ConcurrentDictionary<string, (long Time, HashSet<nint> Addresses)> _recentAddresses = new();
    private readonly ConcurrentDictionary<MarePluginInfo, Dictionary<nint, object>> _shownPairs = new();

    public List<ICharacter> GetPairedPlayers()
    {
        if (!_isUiOpen || !IsReady()) return new List<ICharacter>();

        var pairedAddresses = GetCurrentPairedAddresses();

        if (pairedAddresses.Count == 0)
            return [];

        // Once through the list, and not once for each of them.
        var result = Svc.Objects
            .Where(obj => pairedAddresses.Contains(obj.Address))
            .OfType<ICharacter>()
            .Where(c => c.IsValid() && c.IsCharacterVisible())
            .ToList();

        return result;
    }

    public bool IsHandledAddress(nint address)
    {
        var pairedAddresses = GetCurrentPairedAddresses();
        return pairedAddresses.Contains(address);
    }

    public HashSet<nint> GetCurrentPairedAddresses()
    {
        var pairedAddresses = new HashSet<nint>();

        RefreshPluginAvailability();

        foreach (var addr in GetCurrentLightlessAddresses())
            pairedAddresses.Add(addr);

        foreach (var addr in GetCurrentSnowcloakAddresses())
            pairedAddresses.Add(addr);

        foreach (var addr in GetCurrentPlayerSyncAddresses())
            pairedAddresses.Add(addr);

        foreach (var addr in GetCurrentLaciAddresses())
            pairedAddresses.Add(addr);

        return pairedAddresses;
    }

    public bool IsAddressHandledByLightless(nint address)
    {
        return GetCurrentLightlessAddresses().Contains(address);
    }

    public bool IsAddressHandledBySnowcloak(nint address)
    {
        return GetCurrentSnowcloakAddresses().Contains(address);
    }

    public bool IsAddressHandledByPlayerSync(nint address)
    {
        if (!IsPluginActive(MareSempiternePluginKey)) return false;

        try
        {
            return GetCurrentPlayerSyncAddresses().Contains(address);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Failed Player Sync address check: {ex.Message}");
        }

        return false;
    }

    public bool IsAddressHandledByLaci(nint address)
    {
        if (!IsPluginActive(LaciSynchroniPluginKey)) return false;

        try
        {
            return GetCurrentLaciAddresses().Contains(address);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Failed Laci Synchroni address check: {ex.Message}");
        }

        return false;
    }

    /// <summary> The list of people asks for each of them, and going through all pairs every time makes the game stutter. </summary>
    private HashSet<nint> GetRecentAddresses(string pluginKey, Func<HashSet<nint>> read)
    {
        var now = Environment.TickCount64;
        if (_recentAddresses.TryGetValue(pluginKey, out var recent) && now - recent.Time < AddressLifetimeMs)
            return recent.Addresses;

        var addresses = read();
        _recentAddresses[pluginKey] = (now, addresses);
        return addresses;
    }

    private HashSet<nint> GetCurrentLaciAddresses()
        => GetRecentAddresses(LaciSynchroniPluginKey, ReadLaciAddresses);

    private HashSet<nint> ReadLaciAddresses()
    {
        if (!IsPluginActive(LaciSynchroniPluginKey))
            return [];

        var handledAddresses = GetHandledAddressesFromIpc(_laciSyncHandledAddresses, "LaciSynchroni");
        var visibleAddresses = _marePlugins.TryGetValue(LaciSynchroniPluginKey, out var laciPlugin)
            ? GetVisiblePairedAddressesViaPairs(laciPlugin)
            : null;

        if (visibleAddresses != null)
        {
            if (handledAddresses != null)
                visibleAddresses.IntersectWith(handledAddresses);

            return visibleAddresses;
        }

        return handledAddresses ?? [];
    }

    private HashSet<nint> GetCurrentLightlessAddresses()
        => GetRecentAddresses(LightlessSyncPluginKey, ReadLightlessAddresses);

    private HashSet<nint> ReadLightlessAddresses()
    {
        var handledAddresses = GetHandledAddressesFromIpc(_lightlessSyncHandledAddresses, "LightlessSync");
        var visibleAddresses = _marePlugins.TryGetValue(LightlessSyncPluginKey, out var lightlessPlugin)
            ? GetVisiblePairedAddressesViaPairs(lightlessPlugin)
            : null;

        if (visibleAddresses != null)
        {
            if (handledAddresses != null)
                visibleAddresses.IntersectWith(handledAddresses);

            return visibleAddresses;
        }

        return handledAddresses ?? [];
    }

    private HashSet<nint> GetCurrentPlayerSyncAddresses()
        => GetRecentAddresses(MareSempiternePluginKey, ReadPlayerSyncAddresses);

    private HashSet<nint> ReadPlayerSyncAddresses()
    {
        if (!IsPluginActive(MareSempiternePluginKey))
            return [];

        var handledAddresses = GetHandledAddressesFromIpc(_playerSyncHandledAddresses, "PlayerSync");
        var visibleAddresses = _marePlugins.TryGetValue(MareSempiternePluginKey, out var playerSyncPlugin)
            ? GetVisiblePairedAddressesViaPairs(playerSyncPlugin)
            : null;

        if (visibleAddresses != null)
        {
            if (handledAddresses != null)
                visibleAddresses.IntersectWith(handledAddresses);

            return visibleAddresses;
        }

        return handledAddresses ?? [];
    }

    private HashSet<nint> GetCurrentSnowcloakAddresses()
        => GetRecentAddresses(SnowcloakPluginKey, ReadSnowcloakAddresses);

    private HashSet<nint> ReadSnowcloakAddresses()
    {
        if (!IsPluginActive(SnowcloakPluginKey))
            return [];

        var handledAddresses = GetHandledAddressesFromIpc(_snowcloakSyncHandledAddresses, "Snowcloak");
        var visibleAddresses = _marePlugins.TryGetValue(SnowcloakPluginKey, out var snowcloakPlugin)
            ? GetVisiblePairedAddressesViaPairs(snowcloakPlugin)
            : null;

        if (visibleAddresses != null)
        {
            if (handledAddresses != null)
                visibleAddresses.IntersectWith(handledAddresses);

            return visibleAddresses;
        }

        return handledAddresses ?? [];
    }

    private static HashSet<nint>? GetHandledAddressesFromIpc(ICallGateSubscriber<List<nint>>? subscriber, string pluginName)
    {
        if (subscriber?.HasFunction != true)
            return null;

        try
        {
            return InvokeHandledAddresses(subscriber).Where(addr => addr != nint.Zero).ToHashSet();
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Failed to get {pluginName} handled addresses: {ex.Message}");
            return null;
        }
    }

    private static List<nint> InvokeHandledAddresses(ICallGateSubscriber<List<nint>> subscriber)
    {
        if (Svc.Framework.IsInFrameworkUpdateThread)
            return subscriber.InvokeFunc();

        return Svc.Framework.RunOnFrameworkThread(() => subscriber.InvokeFunc()).GetAwaiter().GetResult();
    }

    /// <summary> Also remembers whom each address belongs to, see <see cref="TryGetShownLook"/>. </summary>
    private HashSet<nint>? GetVisiblePairedAddressesViaPairs(MarePluginInfo pluginInfo)
    {
        _shownPairs.TryRemove(pluginInfo, out _);
        try
        {
            if (!pluginInfo.IsAvailable)
                return null;

            if (pluginInfo.Plugin == null || pluginInfo.PairManager == null)
                InitializeAllPlugins();

            if (pluginInfo.PairManager == null)
                return null;

            if (!TryEnumeratePairsFromPlugin(pluginInfo, out var pairs))
                return null;

            var results = new Dictionary<nint, object>();
            foreach (var pair in pairs)
            {
                if (!IsVisibleConnectedPairObject(pair))
                    continue;

                var addr = GetPairAddress(pair);
                if (addr != nint.Zero)
                    results.TryAdd(addr, pair);
            }

            _shownPairs[pluginInfo] = results;
            return results.Keys.ToHashSet();
        }
        catch (Exception e)
        {
            PluginLog.Debug($"[Mare IPC] Visible paired reflection failed for {pluginInfo.PluginName}: {e.Message}");
            return null;
        }
    }

}
