using System.Collections;
using System.Reflection;
using ECommons.Reflection;

namespace Dellow.Integrations;

public sealed partial class MareIpc
{
    public object? GetCharacterData(ICharacter character)
    {
        if (Svc.Framework.IsInFrameworkUpdateThread)
            return GetCharacterDataOnFrameworkThread(character);

        return Svc.Framework.RunOnFrameworkThread(() => GetCharacterDataOnFrameworkThread(character))
            .GetAwaiter().GetResult();
    }

    private object? GetCharacterDataOnFrameworkThread(ICharacter character)
    {
        RefreshPluginAvailability();

        var availablePlugins = _marePlugins.Values.Where(p => p.IsAvailable).ToList();
        if (!availablePlugins.Any())
        {
            PluginLog.Debug($"No Mare plugins available when trying to get data for {character.Name.TextValue}");
            return null;
        }

        InitializeAllPlugins();

        // Someone can be known to several sync plugins, but one that does not show them now may have an old look of them.
        foreach (var marePlugin in availablePlugins.OrderByDescending(plugin => IsShownBy(plugin, character.Address)))
        {
            var pairObject = GetMarePairFromPlugin(character, marePlugin);
            if (pairObject == null) continue;

            var characterData = GetPairCharacterData(pairObject);
            if (characterData != null)
            {
                PluginLog.Debug(
                    $"Successfully retrieved Mare data for {character.Name.TextValue} from {marePlugin.PluginName}");
                return characterData;
            }
        }

        PluginLog.Debug($"No Mare pair found for character {character.Name.TextValue} in any available plugin.");
        return null;
    }

    /// <summary>
    /// Finds out what a sync plugin has for someone near, quickly enough to do it several times a second. Reading the whole
    /// look takes longer and is left to the caller.
    /// </summary>
    /// <param name="look"> Null if there is nothing yet. </param>
    /// <returns> False if no sync plugin tells who this is, so that <see cref="GetCharacterData"/> has to be used. </returns>
    public bool TryGetShownLook(ICharacter character, out ShownLook? look)
    {
        look = null;
        var isKnown = false;
        foreach (var plugin in _marePlugins.Values)
        {
            if (!plugin.IsAvailable || !IsShownBy(plugin, character.Address)
                || !_shownPairs.TryGetValue(plugin, out var pairs) || !pairs.TryGetValue(character.Address, out var pair))
                continue;

            isKnown = true;
            look = GetShownLook(pair);
            if (look != null)
                break;
        }

        return isKnown;
    }

    private static ShownLook? GetShownLook(object pair)
    {
        // Lightless puts the look together each time that it is asked, but only from this.
        if (pair.GetFoP("_inboundDesiredState") is { } state)
            return pair.GetFoP("HasReceivedState") is false ? null : new ShownLook(state, () => GetPairCharacterData(pair));

        // Player Sync only hands out a look, as a copy, once it was put on completely. That is too late if someone leaves
        // before. Neither of these is changed later, apart from the data of other plugins.
        if (pair.GetFoP("DataHandler") is { } handler && (handler.GetFoP("_pendingData") ?? handler.GetFoP("_cachedData")) is { } data)
            return new ShownLook(data, () => data);

        return GetPairCharacterData(pair) is { } other ? new ShownLook(other, () => other) : null;
    }

    private IEnumerable<object> EnumeratePairsFromPlugin(MarePluginInfo pluginInfo)
    {
        if (!pluginInfo.IsAvailable || pluginInfo.PairManager == null)
            yield break;

        var pairManager = pluginInfo.PairManager;

        foreach (var probe in GetPairProbeOrder(pluginInfo))
            foreach (var pair in EnumeratePairsFromResult(InvokePairProbe(pairManager, pluginInfo.PluginName, probe)))
                yield return pair;
    }

    private bool TryEnumeratePairsFromPlugin(MarePluginInfo pluginInfo, out IReadOnlyList<object> pairs)
    {
        var results = new List<object>();
        var successfullyEnumerated = false;
        foreach (var probe in GetPairProbeOrder(pluginInfo))
        {
            var probeResult = InvokePairProbe(pluginInfo.PairManager!, pluginInfo.PluginName, probe);
            if (!CanEnumeratePairs(probeResult))
                continue;

            successfullyEnumerated = true;
            results.AddRange(EnumeratePairsFromResult(probeResult));
        }

        pairs = results;
        return successfullyEnumerated;
    }

    private object? GetMarePairFromPlugin(ICharacter character, MarePluginInfo pluginInfo)
    {
        try
        {
            var candidates = EnumeratePairsFromPlugin(pluginInfo)
                .SelectMany(pair => new[] { pair, pair.GetFoP("Handler") }).OfType<object>().ToArray();
            if (Array.Find(candidates, candidate => GetPairAddress(candidate) == character.Address) is { } exact)
                return exact;

            // People from different worlds can have the same name.
            var named = candidates.Where(candidate => string.Equals(GetPairName(candidate), character.Name.TextValue, StringComparison.Ordinal))
                .ToArray();
            if (named.Select(GetPairAddress).Where(address => address != nint.Zero).Distinct().Count() <= 1)
                return named.FirstOrDefault();
        }
        catch (Exception e)
        {
            PluginLog.Error(
                $"An exception occurred while processing {pluginInfo.PluginName} pairs to find a specific pair.\n{e}");
        }

        return null;
    }

    private static object? GetPairCharacterData(object pairObject)
    {
        var characterData = pairObject.GetFoP("LastReceivedCharacterData");
        if (characterData != null)
            return characterData;

        characterData = InvokeParameterlessMethod(pairObject, "GetCopyOfPairCharacterData");
        if (characterData != null)
            return characterData;

        var handler = pairObject.GetFoP("Handler");
        if (handler == null || ReferenceEquals(handler, pairObject))
            return null;

        return handler.GetFoP("LastReceivedCharacterData")
               ?? InvokeParameterlessMethod(handler, "GetCopyOfPairCharacterData");
    }

    private static object? InvokeParameterlessMethod(object target, string methodName)
    {
        try
        {
            var method = target.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            return method?.Invoke(target, null);
        }
        catch (Exception e)
        {
            PluginLog.Debug($"[Mare IPC] Failed to invoke {methodName} on {target.GetType().Name}: {e.Message}");
            return null;
        }
    }

    private bool IsShownBy(MarePluginInfo plugin, nint address)
        => (_marePlugins.First(other => other.Value == plugin).Key switch
        {
            LightlessSyncPluginKey => GetCurrentLightlessAddresses(),
            SnowcloakPluginKey => GetCurrentSnowcloakAddresses(),
            MareSempiternePluginKey => GetCurrentPlayerSyncAddresses(),
            LaciSynchroniPluginKey => GetCurrentLaciAddresses(),
            _ => []
        }).Contains(address);

    private static IEnumerable<string> GetPairProbeOrder(MarePluginInfo pluginInfo)
    {
        return pluginInfo.NamespacePrefix switch
        {
            LightlessSyncPluginKey => ["EnumeratePairs"],
            SnowcloakPluginKey => ["GetOnlineUserPairs", "_allClientPairs"],
            // Laci is multi-server: its parameterless probe spans every connected server.
            LaciSynchroniPluginKey => ["GetOnlineUserPairsAcrossAllServers", "_allClientPairs"],
            MareSynchronosNamespacePrefix => ["GetOnlineUserPairs", "_allClientPairs"],
            _ => ["GetOnlineUserPairs", "GetAllPairObjects", "EnumeratePairs", "_allClientPairs"]
        };
    }

    private static object? InvokePairProbe(object pairManager, string pluginName, string probeName)
    {
        return probeName == "_allClientPairs"
            ? GetAllClientPairsField(pairManager, pluginName)
            : InvokePairManagerMethod(pairManager, probeName);
    }

    private static bool CanEnumeratePairs(object? pairsContainer)
        => pairsContainer is IDictionary || pairsContainer is IEnumerable and not string;

    private static nint GetPairAddress(object pairObject)
    {
        var directAddress = GetAddressFromObject(pairObject);
        if (directAddress != nint.Zero)
            return directAddress;

        // Snowcloak keeps the address on the pair's private cached handler.
        foreach (var memberName in new[] { "CachedPlayer", "Handler" })
        {
            var handler = pairObject.GetFoP(memberName);
            if (handler == null || ReferenceEquals(handler, pairObject))
                continue;

            var handlerAddress = GetAddressFromObject(handler);
            if (handlerAddress != nint.Zero)
                return handlerAddress;
        }

        return nint.Zero;
    }

    private static nint GetAddressFromObject(object pairObject)
    {
        foreach (var propertyName in new[] { "PlayerCharacter", "Address" })
        {
            var addrObj = pairObject.GetFoP(propertyName);
            if (addrObj is nint ptr)
                return ptr;
            if (addrObj is IntPtr iptr)
                return iptr;
        }

        return nint.Zero;
    }

    private static string? GetPairName(object pairObject)
    {
        if (pairObject.GetFoP("PlayerName") is string playerName)
            return playerName;

        try
        {
            var getPlayerName = pairObject.GetType().GetMethod("GetPlayerName",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            return getPlayerName?.Invoke(pairObject, null) as string;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsVisibleConnectedPairObject(object pairObject)
    {
        return pairObject.GetFoP("IsVisible") is true && IsConnectedPairObject(pairObject);
    }

    private static bool IsConnectedPairObject(object pairObject)
    {
        if (pairObject.GetFoP("IsPaired") is bool isPaired)
            return isPaired;

        try
        {
            var method = pairObject.GetType().GetMethod("HasAnyConnection",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);

            return method?.Invoke(pairObject, null) is true;
        }
        catch
        {
            return false;
        }
    }

    private static object? InvokePairManagerMethod(object pairManager, string methodName)
    {
        try
        {
            var method = pairManager.GetType().GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null);
            return method?.Invoke(pairManager, null);
        }
        catch
        {
            return null;
        }
    }

    private static object? GetAllClientPairsField(object pairManager, string pluginName)
    {
        try
        {
            var field = pairManager.GetType().GetField("_allClientPairs",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return field?.GetValue(pairManager);
        }
        catch (Exception e)
        {
            PluginLog.Debug(
                $"[Mare IPC] Failed to inspect _allClientPairs for {pluginName}: {e.Message}");
            return null;
        }
    }

    private static IEnumerable<object> EnumeratePairsFromResult(object? pairsContainer)
    {
        if (pairsContainer == null) yield break;

        if (pairsContainer is IDictionary dict)
        {
            foreach (var value in dict.Values)
                if (value != null)
                    yield return value;
            yield break;
        }

        if (pairsContainer is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                if (item == null) continue;

                if (item is DictionaryEntry entry)
                {
                    if (entry.Value != null)
                        yield return entry.Value;
                    continue;
                }

                var valueProp = item.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
                if (valueProp != null && valueProp.GetIndexParameters().Length == 0)
                {
                    var value = valueProp.GetValue(item);
                    if (value != null)
                    {
                        yield return value;
                        continue;
                    }
                }

                yield return item;
            }
        }
    }
}
