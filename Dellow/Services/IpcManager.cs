using Dalamud.Plugin;
using Dellow.Integrations;
using Dellow.Services.RaceConversion;

namespace Dellow.Services;

public class IpcManager : IIpcManager, IDisposable
{
    private readonly List<IpcSubscriber> _allSubscribers;
    private readonly BrioIpc _brio;
    private readonly CustomizePlusIpc _customize;
    private readonly GlamourerIpc _glamourer;
    private readonly MareIpc _mare;
    private readonly PenumbraIpc _penumbra;
    // Looks can still be loading in the background when the plugin is unloaded. Nobody would take back what they put on then.
    private volatile bool _isDisposed;

    public IpcManager()
    {
        _penumbra = new PenumbraIpc();
        _glamourer = new GlamourerIpc();
        _customize = new CustomizePlusIpc();
        _brio = new BrioIpc();
        _mare = new MareIpc();

        _allSubscribers = new List<IpcSubscriber> { _penumbra, _glamourer, _customize, _brio, _mare };

        Svc.PluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        PluginLog.Information("[IpcManager] Subscribed to plugin list change events");
    }

    public bool TakePenumbraReload()
        => _penumbra.TakeReload();

    public bool TakeGlamourerReload()
        => _glamourer.TakeReload();

    // Penumbra passthroughs
    public bool PenumbraRemoveTemporaryCollection(Guid collectionId)
    {
        return _penumbra.RemoveTemporaryCollection(collectionId);
    }

    public void PenumbraRedraw(int objIdx)
    {
        _penumbra.Redraw(objIdx);
    }

    public string PenumbraGetModDirectory()
    {
        return _penumbra.GetModDirectory();
    }

    public ModOptionSettings? PenumbraGetModSettings(int objIdx, string folder)
        => _penumbra.GetModSettings(objIdx, folder);

    public bool PenumbraIsLoaded()
        => _penumbra.IsLoaded;

    public bool PenumbraInstallMod(string path, string name, Action installed)
        => !_isDisposed && _penumbra.InstallMod(path, name, installed);

    public bool PenumbraOpenMod(string folder, string name)
    {
        return _penumbra.OpenMod(folder, name);
    }

    public string GetMetaManipulations(int objIdx)
    {
        return _penumbra.GetMetaManipulations(objIdx);
    }

    public Dictionary<string, HashSet<string>> PenumbraGetGameObjectResourcePaths(int objIdx)
    {
        return _penumbra.GetGameObjectResourcePaths(objIdx);
    }

    public Dictionary<string, string> PenumbraGetCollectionResolvedFiles(int objIdx)
    {
        return _penumbra.GetCollectionResolvedFiles(objIdx);
    }

    public Lazy<Dictionary<string, string>>? PenumbraStartCollectionResolvedFiles(int objIdx)
    {
        return _penumbra.StartCollectionResolvedFiles(objIdx);
    }

    public bool PenumbraHasTemporaryCollection(int objIdx)
    {
        return _penumbra.HasTemporaryCollection(objIdx);
    }

    public Guid? PenumbraGetCollectionId(int objIdx)
    {
        return _penumbra.GetCollectionId(objIdx);
    }

    public string? PenumbraGetTemporaryCollectionName(int objIdx)
    {
        return _penumbra.GetTemporaryCollectionName(objIdx);
    }

    public bool PenumbraSetTempMods(ICharacter character, int? idx, Dictionary<string, string> mods, string manips,
        out Guid collectionId)
    {
        collectionId = Guid.Empty;
        return !_isDisposed && _penumbra.SetTemporaryMods(character, idx, mods, manips, out collectionId);
    }

    public bool PenumbraReplaceTempMods(Guid collectionId, Dictionary<string, string> mods, string manips)
    {
        return _penumbra.ReplaceTemporaryMods(collectionId, mods, manips);
    }

    // Glamourer passthroughs
    public string GetGlamourerState(ICharacter c)
    {
        return _glamourer.GetCharacterCustomization(c);
    }

    public string GetUnlockedGlamourerState(ICharacter c)
    {
        return _glamourer.GetCharacterCustomization(c, false);
    }

    public bool ApplyGlamourerState(string? base64, ICharacter c)
    {
        return !_isDisposed && _glamourer.ApplyState(base64, c);
    }

    public bool ChangeGlamourerState(string base64, ICharacter c, uint key)
    {
        return !_isDisposed && _glamourer.ChangeState(base64, c, key);
    }

    public bool ResetGlamourerAdvancedDyes(ICharacter c)
    {
        return !_isDisposed && _glamourer.ResetAdvancedDyes(c);
    }

    public bool PasteGlamourerGear(string base64, ICharacter c)
    {
        return !_isDisposed && _glamourer.PasteGear(base64, c);
    }

    public Action? ApplyTemporaryGlamourerState(string base64, ICharacter c)
    {
        return _glamourer.ApplyTemporaryState(base64, c);
    }

    public void UnlockGlamourerState(IGameObject c)
    {
        _glamourer.UnlockState(c);
    }

    public void RevertGlamourerToAutomation(IGameObject c)
    {
        _glamourer.RevertToAutomation(c);
    }

    public void RevertMissingGlamourerState(string characterName)
    {
        _glamourer.RevertMissing(characterName);
    }

    // CustomizePlus passthroughs
    public bool IsCustomizePlusAvailable()
    {
        return _customize.IsReady();
    }

    public string GetCustomizePlusScale(ICharacter c)
    {
        return _customize.GetScaleFromCharacter(c);
    }

    public Guid? SetCustomizePlusScale(IntPtr address, string scale)
    {
        return _isDisposed ? null : _customize.SetScale(address, scale);
    }

    public bool AddCustomizePlusProfileToPlayer(string profileJson, string name)
    {
        return _customize.AddProfileToPlayer(profileJson, name);
    }

    public void RevertCustomizePlusScale(Guid profileId)
    {
        _customize.Revert(profileId);
    }

    public void ClearCustomizePlusTemporaryProfile(int objIdx)
    {
        if (objIdx < 0 || objIdx > ushort.MaxValue)
            return;

        _customize.DeleteTemporaryProfileOnCharacter((ushort)objIdx);
    }

    // Brio passthroughs
    public string? GetBrioActorName(IGameObject actor)
    {
        return _brio.GetActorName(actor);
    }

    public bool CanSpawnBrioActors()
    {
        return _brio.CanSpawnActors;
    }

    public IGameObject? SpawnBrioActor()
    {
        return _isDisposed ? null : _brio.SpawnActor();
    }

    public bool MoveBrioActor(IGameObject actor, Vector3 offset, Quaternion? turn = null)
    {
        return _brio.MoveActor(actor, offset, turn);
    }

    // Mare passthroughs
    public void SetUiOpen(bool isOpen)
    {
        _mare.SetUiOpen(isOpen);
    }

    public List<ICharacter> GetMarePairedPlayers()
    {
        return _mare.GetPairedPlayers();
    }

    public object? GetCharacterDataFromMare(ICharacter character)
    {
        return _mare.GetCharacterData(character);
    }

    public bool TryGetShownLook(ICharacter character, out ShownLook? look)
        => _mare.TryGetShownLook(character, out look);

    public void PrepareMare()
        => _mare.Prepare();

    public IReadOnlySet<nint> GetMarePairedAddresses()
        => _mare.GetCurrentPairedAddresses();

    public string? GetMareFileCachePath(string hash)
    {
        return _mare.GetFileCachePath(hash);
    }

    public string? GetMareCompressedCopy(string hash)
    {
        return _mare.GetCompressedCopy(hash);
    }

    public Dictionary<string, bool> GetPluginStatus()
    {
        return new Dictionary<string, bool>
        {
            { "Penumbra", _penumbra.IsReady() },
            { "Glamourer", _glamourer.IsReady() },
            { "CustomizePlus", _customize.IsReady() },
            { "Brio", _brio.IsReady() }
        };
    }

    public Dictionary<string, bool> GetMarePluginStatus()
    {
        return _mare.GetMarePluginStatus();
    }

    public bool IsMarePairedAddress(nint address)
    {
        return _mare.IsHandledAddress(address);
    }

    public bool IsLightlessAddress(nint address)
    {
        return _mare.IsAddressHandledByLightless(address);
    }

    public bool IsPlayerSyncAddress(nint address)
    {
        return _mare.IsAddressHandledByPlayerSync(address);
    }

    public bool IsSnowcloakAddress(nint address)
    {
        return _mare.IsAddressHandledBySnowcloak(address);
    }

    public bool IsLaciAddress(nint address)
    {
        return _mare.IsAddressHandledByLaci(address);
    }


    public void Dispose()
    {
        _isDisposed = true;
        try
        {
            Svc.PluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
            PluginLog.Debug("[IpcManager] Successfully unsubscribed from plugin list change events");
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[IpcManager] Error unsubscribing from plugin list changes: {ex.Message}");
        }

        _penumbra.Dispose();
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        try
        {
            PluginLog.Debug(
                $"[IpcManager] Plugin list changed: {args.Kind}, affected plugins: {string.Join(", ", args.AffectedInternalNames)}");

            IpcSubscriber.ForgetLoadedPlugins();
            foreach (var subscriber in _allSubscribers) subscriber.HandlePluginListChanged(args.AffectedInternalNames);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[IpcManager] Error handling plugin list change: {ex}");
        }
    }
}
