using System.Collections.Concurrent;
using System.Reflection;
using ECommons.Reflection;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;
using Dellow.Services;
using Dellow.Services.RaceConversion;

namespace Dellow.Integrations;

public sealed class PenumbraIpc : IpcSubscriber, IDisposable
{
    private const string TemporaryModTag = "Snap";
    private readonly AddTemporaryMod _addTempMod;
    private readonly AssignTemporaryCollection _assignTempCollection;
    private readonly CreateTemporaryCollection _createTempCollection;
    private readonly DeleteTemporaryCollection _deleteTempCollection;
    private readonly GetEnabledState _enabled;
    private readonly GetCollectionForObject _getCollectionForObject;
    private readonly GetCollections _getCollections;
    private readonly GetMetaManipulations _getMeta;
    private readonly GetGameObjectResourcePaths _getResourcePaths;
    private readonly GetCurrentModSettings _getModSettings;
    private readonly GetModDirectory _getModDirectory;
    private readonly GetModList _getModList;
    private readonly InstallMod _installMod;
    private readonly EventSubscriber<string> _modAdded;
    private readonly OpenMainWindow _openMainWindow;
    private readonly RedrawObject _redraw;
    private DateTime _collectionCacheStamp = DateTime.MinValue;
    private HashSet<Guid> _persistentCollectionIds = [];
    // Mods that Penumbra still has to install. Only used on the main thread.
    private readonly List<(string Name, Action Installed)> _installing = [];

    public PenumbraIpc() : base("Penumbra")
    {
        _getMeta = new GetMetaManipulations(Svc.PluginInterface);
        _getModSettings = new GetCurrentModSettings(Svc.PluginInterface);
        _getModDirectory = new GetModDirectory(Svc.PluginInterface);
        _getModList = new GetModList(Svc.PluginInterface);
        _installMod = new InstallMod(Svc.PluginInterface);
        _modAdded = ModAdded.Subscriber(Svc.PluginInterface, OnModAdded);
        _openMainWindow = new OpenMainWindow(Svc.PluginInterface);
        _redraw = new RedrawObject(Svc.PluginInterface);
        _addTempMod = new AddTemporaryMod(Svc.PluginInterface);
        _createTempCollection = new CreateTemporaryCollection(Svc.PluginInterface);
        _deleteTempCollection = new DeleteTemporaryCollection(Svc.PluginInterface);
        _assignTempCollection = new AssignTemporaryCollection(Svc.PluginInterface);
        _enabled = new GetEnabledState(Svc.PluginInterface);
        _getResourcePaths = new GetGameObjectResourcePaths(Svc.PluginInterface);
        _getCollections = new GetCollections(Svc.PluginInterface);
        _getCollectionForObject = new GetCollectionForObject(Svc.PluginInterface);
    }

    public Dictionary<string, HashSet<string>> GetGameObjectResourcePaths(int objIdx)
    {
        if (Svc.Framework.IsInFrameworkUpdateThread)
            return GetGameObjectResourcePathsOnFrameworkThread(objIdx);

        return Svc.Framework.RunOnFrameworkThread(() => GetGameObjectResourcePathsOnFrameworkThread(objIdx))
            .GetAwaiter().GetResult();
    }

    private Dictionary<string, HashSet<string>> GetGameObjectResourcePathsOnFrameworkThread(int objIdx)
    {
        if (!IsReady()) return new Dictionary<string, HashSet<string>>();

        try
        {
            var result = _getResourcePaths.Invoke((ushort)objIdx);
            var capturedPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (resolvedPath, gamePaths) in result.FirstOrDefault()
                                                       ?? new Dictionary<string, HashSet<string>>())
            {
                if (!capturedPaths.TryGetValue(resolvedPath, out var capturedGamePaths))
                {
                    capturedGamePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    capturedPaths[resolvedPath] = capturedGamePaths;
                }

                capturedGamePaths.UnionWith(gamePaths);
            }

            return capturedPaths;
        }
        catch (Exception e)
        {
            PluginLog.Error($"Error getting Penumbra resource paths for object index {objIdx}:\n{e}");
            return new Dictionary<string, HashSet<string>>();
        }
    }

    public Dictionary<string, string> GetCollectionResolvedFiles(int objIdx)
    {
        var files = Svc.Framework.IsInFrameworkUpdateThread
            ? StartCollectionResolvedFiles(objIdx)
            : Svc.Framework.RunOnFrameworkThread(() => StartCollectionResolvedFiles(objIdx)).GetAwaiter().GetResult();
        return files?.Value ?? new Dictionary<string, string>();
    }

    /// <summary>
    /// Notes which files a collection has right now. Only this has to be on the main thread. Making a list of them can take a while,
    /// and happens where the value is asked for.
    /// </summary>
    /// <returns> Null if the collection cannot be read or has no files. </returns>
    public Lazy<Dictionary<string, string>>? StartCollectionResolvedFiles(int objIdx)
    {
        if (!IsReady()) return null;

        try
        {
            return TryGetResolvedFilesForObject(objIdx) is { } resolvedFiles ? StartConvertingResolvedFiles(resolvedFiles) : null;
        }
        catch (Exception e)
        {
            PluginLog.Error($"Error getting Penumbra collection cache for object index {objIdx}:\n{e}");
            return null;
        }
    }

    public bool HasTemporaryCollection(int objIdx)
    {
        return GetTemporaryCollectionName(objIdx) != null;
    }

    public Guid? GetCollectionId(int objIdx)
    {
        if (!IsReady()) return null;

        try
        {
            var (valid, _, effectiveCollection) = _getCollectionForObject.Invoke(objIdx);
            return valid ? effectiveCollection.Id : null;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[Penumbra] Failed to get the collection of object index {objIdx}: {ex.Message}");
            return null;
        }
    }

    public string? GetTemporaryCollectionName(int objIdx)
    {
        if (!IsReady()) return null;

        try
        {
            var (valid, _, effectiveCollection) = _getCollectionForObject.Invoke(objIdx);
            if (!valid) return null;
            if (effectiveCollection.Id == Guid.Empty) return null;

            var persistentIds = GetPersistentCollectionIds();
            if (persistentIds.Count == 0) return null;
            if (persistentIds.Contains(effectiveCollection.Id)) return null;

            return effectiveCollection.Name;
        }
        catch (Exception e)
        {
            PluginLog.Error($"Error checking Penumbra collection for object index {objIdx}:\n{e}");
            return null;
        }
    }

    /// <summary> Returns whether the collection is gone. Also works while the mods are turned off in Penumbra. </summary>
    public bool RemoveTemporaryCollection(Guid collection)
    {
        // Penumbra only has them in memory, so nothing is left of them after it was unloaded.
        if (!IsPluginLoaded()) return true;

        PluginLog.Information($"[Penumbra] Deleting temporary collection {collection}");
        if (!TryDeleteCollection(collection, out var ret))
        {
            PluginLog.Warning($"[Penumbra] Failed to delete temporary collection {collection}: {ret}");
            return false;
        }

        PluginLog.Debug("[Penumbra] DeleteTemporaryCollection returned: " + ret);
        return true;
    }

    public void Redraw(int objIdx)
    {
        if (!IsReady()) return;

        try
        {
            _redraw.Invoke(objIdx);
        }
        catch (Exception ex)
        {
            // Whoever asks for it still has to remember or take back the look.
            PluginLog.Error($"[Penumbra] Failed to redraw object index {objIdx}: {ex}");
        }
    }

    /// <summary> Where Penumbra keeps the installed mods. Empty if Penumbra is not available. </summary>
    public string GetModDirectory()
    {
        try
        {
            return IsReady() ? _getModDirectory.Invoke() : string.Empty;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Penumbra] The folder of the mods could not be read: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary> What is set for a mod in the collection of a character, or null if that is not known. </summary>
    /// <param name="folder"> The name of the folder of the mod. </param>
    public ModOptionSettings? GetModSettings(int objIdx, string folder)
    {
        if (GetCollectionId(objIdx) is not { } collection)
            return null;

        try
        {
            var (result, settings) = _getModSettings.Invoke(collection, folder);
            return result == PenumbraApiEc.Success && settings is { } known ? new ModOptionSettings(known.Item1, known.Item3) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[Penumbra] The settings of '{folder}' could not be read: {ex.Message}");
            return null;
        }
    }

    /// <summary> Whether Penumbra runs, also while its mods are turned off. </summary>
    public bool IsLoaded
        => IsPluginLoaded();

    /// <summary> Lets Penumbra install a mod, which it does a little later. Only for the main thread. </summary>
    /// <param name="installed"> Is called when the mod is there and the file is not needed anymore. </param>
    /// <returns> Whether Penumbra took it. </returns>
    public bool InstallMod(string path, string name, Action installed)
    {
        if (!IsPluginLoaded())
            return false;

        try
        {
            var result = _installMod.Invoke(path);
            if (result == PenumbraApiEc.Success)
            {
                _installing.Add((name, installed));
                return true;
            }

            PluginLog.Error($"[Penumbra] The mod '{name}' was not taken: {result}");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Penumbra] The mod '{name}' was not taken: {ex}");
        }

        return false;
    }

    private void OnModAdded(string directory)
    {
        if (_installing.Count == 0)
            return;

        try
        {
            if (!_getModList.Invoke().TryGetValue(directory, out var name))
                return;

            // Mods are installed one after the other, so the first one with this name is the one.
            var index = _installing.FindIndex(mod => mod.Name == name);
            if (index < 0)
                return;

            var installed = _installing[index].Installed;
            _installing.RemoveAt(index);
            installed();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Penumbra] Could not look up the new mod: {ex.Message}");
        }
    }

    /// <summary> Penumbra forgets mods that it did not install before it was unloaded, so nobody needs their files anymore. </summary>
    private void ForgetInstalling()
    {
        foreach (var (_, installed) in _installing)
            installed();
        _installing.Clear();
    }

    /// <summary> Stops listening to Penumbra. </summary>
    public void Dispose()
        => _modAdded.Dispose();

    /// <summary> Shows an installed mod in the window of Penumbra. Returns false if that is not possible. </summary>
    public bool OpenMod(string folder, string name)
    {
        try
        {
            return IsReady() && _openMainWindow.Invoke(TabType.Mods, folder, name) == PenumbraApiEc.Success;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Penumbra could not show the mod '{name}': {ex.Message}");
            return false;
        }
    }

    public string GetMetaManipulations(int objIdx)
    {
        return IsReady() ? _getMeta.Invoke(objIdx) : string.Empty;
    }

    public bool SetTemporaryMods(ICharacter character, int? idx, Dictionary<string, string> mods, string manips,
        out Guid collectionId)
    {
        collectionId = Guid.Empty;
        if (!IsReady() || idx == null) return false;

        var collection = Guid.Empty;
        try
        {
            var name = $"Snap_{character.Name.TextValue}_{idx.Value}";
            var result = _createTempCollection.Invoke("Dellow", name, out collection);
            PluginLog.Verbose($"Created temp collection: {result}, GUID: {collection}");

            if (result != PenumbraApiEc.Success)
            {
                PluginLog.Error($"Failed to create temporary collection: {result}");
                return false;
            }

            var addModResult = _addTempMod.Invoke(TemporaryModTag, collection, mods, manips, 0);
            PluginLog.Verbose("Set temp mods result: " + addModResult);
            if (addModResult != PenumbraApiEc.Success)
            {
                PluginLog.Error($"Failed to add temporary mod: {addModResult}");
                TryDeleteCollection(collection, out _);
                return false;
            }

            var assign = PenumbraWindowCollections.IsWindowCharacter(idx.Value)
                ? AssignToWindowCharacter(collection, idx.Value)
                : _assignTempCollection.Invoke(collection, idx.Value);
            PluginLog.Verbose("Assigned temp collection: " + assign);
            if (assign != PenumbraApiEc.Success)
            {
                PluginLog.Error($"Failed to assign temporary collection: {assign}");
                TryDeleteCollection(collection, out _);
                return false;
            }

            collectionId = collection;
            return true;
        }
        catch (Exception ex)
        {
            if (collection != Guid.Empty)
                TryDeleteCollection(collection, out _);
            PluginLog.Error($"Failed to apply Penumbra temporary collection: {ex}");
            return false;
        }
    }

    /// <summary> Penumbra has one temporary mod for each tag, so adding it again replaces it. </summary>
    public bool ReplaceTemporaryMods(Guid collection, Dictionary<string, string> mods, string manips)
    {
        if (!IsReady()) return false;

        try
        {
            var result = _addTempMod.Invoke(TemporaryModTag, collection, mods, manips, 0);
            if (result == PenumbraApiEc.Success)
                return true;

            PluginLog.Error($"Failed to replace the temporary mod: {result}");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Failed to replace the temporary mod: {ex}");
        }

        return false;
    }

    private PenumbraApiEc AssignToWindowCharacter(Guid collectionId, int objectIndex)
    {
        if (!TryGetCollectionManager(out var manager, out _) || manager?.GetFoP("Temp") is not { } temporaryCollections
                                                             || !TryInvokeCollectionById(temporaryCollections, "CollectionById",
                                                                 collectionId, out var collection))
            return PenumbraApiEc.CollectionMissing;

        if (!PenumbraWindowCollections.Assign(temporaryCollections, collection!, objectIndex))
            return PenumbraApiEc.UnknownError;

        // Penumbra remembers the collection of each character until it is told that some collection is new.
        if (_createTempCollection.Invoke("Dellow", "Dellow 3D viewer", out var newCollection) == PenumbraApiEc.Success)
            TryDeleteCollection(newCollection, out _);
        return PenumbraApiEc.Success;
    }

    private bool TryDeleteCollection(Guid collection, out PenumbraApiEc result)
    {
        try
        {
            result = _deleteTempCollection.Invoke(collection);
            return result is PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing;
        }
        catch (Exception ex)
        {
            result = PenumbraApiEc.UnknownError;
            PluginLog.Error($"[Penumbra] Failed to delete temporary collection {collection}: {ex}");
            return false;
        }
    }

    public override bool IsReady()
    {
        // Asking a plugin that is not there costs an error each time.
        if (!IsPluginLoaded())
            return false;

        try
        {
            return _enabled.Invoke();
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Penumbra] IsReady check failed: {ex.Message}");
            return false;
        }
    }

    protected override void OnPluginStateChanged(bool isAvailable, bool wasAvailable)
    {
        if (!isAvailable && wasAvailable)
        {
            PluginLog.Information("[Penumbra] Plugin unloaded, clearing collection cache");
            _persistentCollectionIds.Clear();
            _collectionCacheStamp = DateTime.MinValue;
            Svc.Framework.RunOnFrameworkThread(ForgetInstalling);
        }
        else if (isAvailable && !wasAvailable)
        {
            PluginLog.Information("[Penumbra] Plugin loaded/reloaded");
        }
    }

    private HashSet<Guid> GetPersistentCollectionIds()
    {
        if (_collectionCacheStamp != DateTime.MinValue &&
            DateTime.UtcNow - _collectionCacheStamp < TimeSpan.FromSeconds(2))
        {
            return _persistentCollectionIds;
        }

        try
        {
            _persistentCollectionIds = _getCollections.Invoke().Keys.ToHashSet();
            _collectionCacheStamp = DateTime.UtcNow;
        }
        catch (Exception e)
        {
            PluginLog.Error($"Error getting Penumbra collections:\n{e}");
            _persistentCollectionIds.Clear();
            _collectionCacheStamp = DateTime.MinValue;
        }

        return _persistentCollectionIds;
    }

    private object? TryGetResolvedFilesForObject(int objIdx)
    {
        var (valid, _, effectiveCollection) = _getCollectionForObject.Invoke(objIdx);
        if (!valid || effectiveCollection.Id == Guid.Empty)
            return null;

        if (!TryGetCollectionManager(out var collectionManager, out _))
            return null;
        if (collectionManager == null)
            return null;

        var collection = TryGetCollectionById(collectionManager, effectiveCollection.Id);
        if (collection == null)
            return null;

        return collection.GetFoP("ResolvedFiles")
               ?? collection.GetType()
                   .GetProperty("ResolvedFiles", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                   ?.GetValue(collection);
    }

    private bool TryGetCollectionManager(out object? collectionManager, out Assembly? penumbraAssembly)
    {
        collectionManager = null;
        penumbraAssembly = null;

        if (!TryGetLoadedPluginInstance("Penumbra", out var plugin))
            return false;

        penumbraAssembly = plugin.GetType().Assembly;
        var services = plugin.GetFoP("_services");
        if (services == null)
        {
            PluginLog.Warning("[Penumbra] Could not access _services for collection cache reflection.");
            return false;
        }

        var getService = services.GetType().GetMethod("GetService", BindingFlags.Instance | BindingFlags.Public);
        var collectionManagerType = penumbraAssembly.GetType("Penumbra.Collections.Manager.CollectionManager");
        if (getService == null || collectionManagerType == null)
        {
            PluginLog.Warning("[Penumbra] Could not resolve CollectionManager for collection cache reflection.");
            return false;
        }

        collectionManager = getService.MakeGenericMethod(collectionManagerType).Invoke(services, null);
        return collectionManager != null;
    }

    private static object? TryGetCollectionById(object collectionManager, Guid id)
    {
        var storage = collectionManager.GetFoP("Storage");
        if (storage != null && TryInvokeCollectionById(storage, "ById", id, out var collection))
            return collection;

        var tempCollections = collectionManager.GetFoP("Temp");
        if (tempCollections != null && TryInvokeCollectionById(tempCollections, "CollectionById", id, out collection))
            return collection;

        return null;
    }

    private static bool TryInvokeCollectionById(object holder, string methodName, Guid id, out object? collection)
    {
        collection = null;
        var method = holder.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public);
        if (method == null) return false;

        var args = new object?[] { id, null };
        var result = method.Invoke(holder, args);
        if (result is bool success && success)
        {
            collection = args[1];
            return collection != null;
        }

        return false;
    }

    /// <summary>
    /// Reads the collection in the types of Penumbra, which Dellow only knows while it runs. There can be tens of thousands of files,
    /// so asking for each property on its own would take too long.
    /// </summary>
    private static Lazy<Dictionary<string, string>>? StartConvertingResolvedFiles(object resolvedFiles)
    {
        var types = resolvedFiles.GetType().GetInterfaces()
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>)).Select(type => type.GetGenericArguments()[0])
            .First(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)).GetGenericArguments();
        var getPath = types[1].GetProperty("Path")?.GetMethod ?? throw new MissingMemberException(types[1].FullName, "Path");
        return (Lazy<Dictionary<string, string>>?)typeof(PenumbraIpc).GetMethod(nameof(StartConverting), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(types[0], types[1], getPath.ReturnType).Invoke(null, [resolvedFiles, getPath]);
    }

    private delegate TValue Getter<TOwner, out TValue>(ref TOwner owner)
        where TOwner : struct;

    private static Lazy<Dictionary<string, string>>? StartConverting<TKey, TFile, TPath>(IEnumerable<KeyValuePair<TKey, TFile>> resolvedFiles, MethodInfo pathGetter)
        where TKey : notnull
        where TFile : struct
    {
        var getPath = pathGetter.CreateDelegate<Getter<TFile, TPath>>();
        // Everything in the copy stays as it is, also if Penumbra changes the collection in the meantime.
        var files = resolvedFiles is ConcurrentDictionary<TKey, TFile> dictionary ? dictionary.ToArray() : resolvedFiles.ToArray();
        return files.Length == 0
            ? null
            : new Lazy<Dictionary<string, string>>(() =>
            {
                var result = new Dictionary<string, string>(files.Length, StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in files)
                {
                    var file = value;
                    if (key.ToString() is { Length: > 0 } gamePath && getPath(ref file)?.ToString() is { Length: > 0 } filePath)
                        result[gamePath] = filePath;
                }

                return result;
            });
    }
}
