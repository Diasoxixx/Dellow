using Dellow.Integrations;
using Dellow.Services.RaceConversion;

namespace Dellow.Services;

public interface IIpcManager : IDisposable
{
    /// <summary> Returns true once after Penumbra was loaded again, which loses all temporary mods. </summary>
    bool TakePenumbraReload();

    /// <summary> Returns true once after Glamourer was loaded again, which loses the looks of all characters. </summary>
    bool TakeGlamourerReload();

    bool PenumbraRemoveTemporaryCollection(Guid collectionId);
    void PenumbraRedraw(int objIdx);
    string PenumbraGetModDirectory();
    /// <summary> What is set for an installed mod in the collection of a character, or null if that is not known. Only for the main thread. </summary>
    /// <param name="folder"> The name of the folder of the mod. </param>
    ModOptionSettings? PenumbraGetModSettings(int objIdx, string folder);
    /// <summary> Whether Penumbra runs, also while its mods are turned off. </summary>
    bool PenumbraIsLoaded();
    /// <summary> Lets Penumbra install a mod. Only for the main thread. </summary>
    /// <param name="installed"> Is called when the mod is there and the file is not needed anymore. </param>
    /// <returns> Whether Penumbra took it. It installs the mod a little later, and tells the user itself if something is wrong with it. </returns>
    bool PenumbraInstallMod(string path, string name, Action installed);

    /// <summary> Shows an installed mod in the window of Penumbra. Returns false if that is not possible. </summary>
    bool PenumbraOpenMod(string folder, string name);

    string GetMetaManipulations(int objIdx);
    Dictionary<string, HashSet<string>> PenumbraGetGameObjectResourcePaths(int objIdx);
    Dictionary<string, string> PenumbraGetCollectionResolvedFiles(int objIdx);

    /// <summary> The same, but only this part has to be on the main thread. Null if there are none. </summary>
    Lazy<Dictionary<string, string>>? PenumbraStartCollectionResolvedFiles(int objIdx);

    bool PenumbraHasTemporaryCollection(int objIdx);

    /// <summary> The collection whose mods a character uses, or null if there is none. </summary>
    Guid? PenumbraGetCollectionId(int objIdx);

    string? PenumbraGetTemporaryCollectionName(int objIdx);
    bool PenumbraSetTempMods(ICharacter character, int? idx, Dictionary<string, string> mods, string manips,
        out Guid collectionId);

    /// <summary> Replaces what <see cref="PenumbraSetTempMods"/> put into a collection. </summary>
    bool PenumbraReplaceTempMods(Guid collectionId, Dictionary<string, string> mods, string manips);

    string GetGlamourerState(ICharacter c);

    /// <summary> Returns an empty string if another plugin locked the state. </summary>
    string GetUnlockedGlamourerState(ICharacter c);

    /// <summary> Returns whether Glamourer accepted the state. </summary>
    bool ApplyGlamourerState(string? base64, ICharacter c);

    /// <summary> Changes the look like the user does it in Glamourer, without locking it. </summary>
    /// <param name="key"> The key if the look is locked already, or 0. </param>
    bool ChangeGlamourerState(string base64, ICharacter c, uint key);
    bool ResetGlamourerAdvancedDyes(ICharacter c);
    bool PasteGlamourerGear(string base64, ICharacter c);

    /// <summary>
    /// Applies a state to a character that only exists for a while. Returns what makes Glamourer forget it, which also works
    /// after the character is gone, or null if it was not applied.
    /// </summary>
    Action? ApplyTemporaryGlamourerState(string base64, ICharacter c);

    void UnlockGlamourerState(IGameObject c);
    void RevertGlamourerToAutomation(IGameObject c);

    /// <summary> Takes back the state of a character that is not in the game anymore. </summary>
    void RevertMissingGlamourerState(string characterName);

    bool IsCustomizePlusAvailable();
    string GetCustomizePlusScale(ICharacter c);
    Guid? SetCustomizePlusScale(IntPtr address, string scale);
    void RevertCustomizePlusScale(Guid profileId);
    void ClearCustomizePlusTemporaryProfile(int objIdx);

    /// <summary> Adds a profile to the ones of the user, in front of the others. Returns false if it was there already. </summary>
    bool AddCustomizePlusProfileToPlayer(string profileJson, string name);
    string? GetBrioActorName(IGameObject actor);
    bool CanSpawnBrioActors();
    IGameObject? SpawnBrioActor();
    bool MoveBrioActor(IGameObject actor, Vector3 offset, Quaternion? turn = null);
    void SetUiOpen(bool isOpen);
    List<ICharacter> GetMarePairedPlayers();
    object? GetCharacterDataFromMare(ICharacter character);

    /// <summary> Quick enough for several times a second. </summary>
    /// <param name="look"> Null if no sync plugin has something for them yet. </param>
    /// <returns> False if <see cref="GetCharacterDataFromMare"/> has to be used to find that out. </returns>
    bool TryGetShownLook(ICharacter character, out ShownLook? look);

    /// <summary> Finds the sync plugins ahead of time. Can be called on any thread. </summary>
    void PrepareMare();

    /// <summary> Everyone who is synced now. Quicker than asking for each person. </summary>
    IReadOnlySet<nint> GetMarePairedAddresses();

    string? GetMareFileCachePath(string hash);
    string? GetMareCompressedCopy(string hash);
    Dictionary<string, bool> GetPluginStatus();
    Dictionary<string, bool> GetMarePluginStatus();
    bool IsMarePairedAddress(nint address);
    bool IsLightlessAddress(nint address);
    bool IsPlayerSyncAddress(nint address);
    bool IsSnowcloakAddress(nint address);
    bool IsLaciAddress(nint address);
}
