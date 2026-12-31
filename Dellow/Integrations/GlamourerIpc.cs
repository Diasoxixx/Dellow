using System.Reflection;
using Glamourer.Api.Enums;
using Glamourer.Api.IpcSubscribers;
using Dellow.Common;
using Dellow.Services;

namespace Dellow.Integrations;

public sealed class GlamourerIpc : IpcSubscriber
{
    private readonly ApplyState _apply;
    private readonly GetStateBase64 _getStateBase64;
    private readonly RevertState _revertState;
    private readonly RevertStateName _revertStateName;
    private readonly RevertToAutomation _revertToAutomation;
    private readonly UnlockState _unlockState;
    private readonly UnlockStateName _unlockStateName;
    private readonly ApiVersion _version;

    private bool _reflectionInitialized;
    private object? _stateManager;
    private object? _designConverter;
    private object? _actorObjectManager;
    private FieldInfo? _actorObjectsField;
    private PropertyInfo? _objectsIndexer;
    private MethodInfo? _getOrCreateMethod;
    private FieldInfo? _combinationField;

    public GlamourerIpc() : base("Glamourer")
    {
        _version = new ApiVersion(Svc.PluginInterface);
        _apply = new ApplyState(Svc.PluginInterface);
        _getStateBase64 = new GetStateBase64(Svc.PluginInterface);
        _revertState = new RevertState(Svc.PluginInterface);
        _revertStateName = new RevertStateName(Svc.PluginInterface);
        _revertToAutomation = new RevertToAutomation(Svc.PluginInterface);
        _unlockState = new UnlockState(Svc.PluginInterface);
        _unlockStateName = new UnlockStateName(Svc.PluginInterface);
    }

    /// <summary> Returns whether Glamourer accepted the state. </summary>
    public bool ApplyState(string? base64, ICharacter obj)
    {
        if (!IsReady() || string.IsNullOrEmpty(base64)) return false;

        try
        {
            PluginLog.Verbose($"Glamourer applying state with lock key {Constants.GlamourerLockKey:X} for {obj.Address:X}");
            var result = _apply.Invoke(base64, obj.ObjectIndex, Constants.GlamourerLockKey);
            if (result is GlamourerApiEc.Success or GlamourerApiEc.NothingDone)
                return true;

            PluginLog.Warning($"Glamourer did not apply the state for object index {obj.ObjectIndex}: {result}");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Failed to apply Glamourer state: {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// Changes the look like the user does it in Glamourer: it is not locked, and it stays until something changes it.
    /// </summary>
    /// <param name="key"> The key if the look is locked with it, which it then stays, or 0. </param>
    public bool ChangeState(string base64, ICharacter obj, uint key)
    {
        if (!IsReady() || string.IsNullOrEmpty(base64)) return false;

        var result = _apply.Invoke(base64, obj.ObjectIndex, key, ApplyFlagEx.DesignDefault);
        if (result is GlamourerApiEc.Success or GlamourerApiEc.NothingDone)
            return true;

        PluginLog.Warning($"Glamourer did not change the look of object index {obj.ObjectIndex}: {result}");
        return false;
    }

    /// <summary>
    /// Does the same as the button of Glamourer that reverts the advanced dyes, which its interface has no function for.
    /// Returns false if that is not possible. Not for a locked look, because it would be unlocked.
    /// </summary>
    public bool ResetAdvancedDyes(ICharacter obj)
    {
        if (!IsReady()) return false;

        try
        {
            if (FindState(obj.ObjectIndex) is not { } state || _combinationField!.GetValue(state) is not 0u)
                return false;

            var reset = _stateManager!.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(method => method.Name == "ResetAdvancedDyes" && method.GetParameters() is { Length: 3 } parameters
                    && parameters[0].ParameterType == state.GetType() && parameters[1].ParameterType.IsEnum
                    && parameters[2].ParameterType == typeof(uint));
            if (reset == null)
                return false;

            reset.Invoke(_stateManager, [state, Enum.Parse(reset.GetParameters()[1].ParameterType, "Manual"), 0u]);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Glamourer did not reset the advanced dyes: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Does the same as pasting a design onto a character in Glamourer, but only with its gear. Its interface marks changes as
    /// those of a plugin, which are not always shown the same way. Returns false if that is not possible.
    /// </summary>
    public bool PasteGear(string base64, ICharacter obj)
    {
        if (!IsReady() || string.IsNullOrEmpty(base64)) return false;

        try
        {
            if (FindState(obj.ObjectIndex) is not { } state || _combinationField!.GetValue(state) is not 0u || _designConverter == null)
                return false;

            var read = _designConverter.GetType().GetMethod("FromBase64", BindingFlags.Instance | BindingFlags.Public,
                [typeof(string), typeof(bool), typeof(bool), typeof(byte).MakeByRefType()]);
            var apply = _stateManager!.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(method => method.Name == "ApplyDesign" && method.GetParameters() is { Length: 3 } parameters
                    && parameters[1].ParameterType == read?.ReturnType);
            var settingsType = apply?.GetParameters()[2].ParameterType;
            var settings = settingsType?.GetField("ManualWithLinks", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
            if (read == null || apply == null || settings == null)
                return false;

            settingsType!.GetProperty("IsFinal")?.SetValue(settings, true);
            const bool withCustomizations = false, withGear = true;
            if (read.Invoke(_designConverter, [base64, withCustomizations, withGear, (byte)0]) is not { } design)
                return false;

            apply.Invoke(_stateManager, [state, design, settings]);
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Glamourer did not take the gear like a pasted design: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Applies a state to a character that only exists for a while. Returns what makes Glamourer forget it, or null if it was
    /// not applied.
    /// </summary>
    public Action? ApplyTemporaryState(string base64, ICharacter obj)
    {
        if (!IsReady() || string.IsNullOrEmpty(base64)) return null;

        var index = (int)obj.ObjectIndex;
        var result = _apply.Invoke(base64, index, Constants.GlamourerLockKey);
        if (result is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
        {
            PluginLog.Warning($"Glamourer did not apply the state for object index {index}: {result}");
            return null;
        }

        var remove = FindStateRemoval(index);
        return () =>
        {
            if (remove?.Invoke() == true || !IsReady())
                return;

            // Without access to the state itself, it can only be emptied while the character is there.
            _revertState.Invoke(index, Constants.GlamourerLockKey);
            _unlockState.Invoke(index, Constants.GlamourerLockKey);
        };
    }

    /// <summary> There is only a function for players in the interface of Glamourer. </summary>
    private Func<bool>? FindStateRemoval(int objectIndex)
    {
        try
        {
            if (FindState(objectIndex) is not { } state)
                return null;

            var manager = _stateManager!;
            var identifier = state.GetType().GetField("Identifier", BindingFlags.Instance | BindingFlags.Public)?.GetValue(state);
            var unlock = state.GetType().GetMethod("Unlock", BindingFlags.Instance | BindingFlags.Public, [typeof(uint)]);
            var delete = identifier == null
                ? null
                : manager.GetType().GetMethod("DeleteState", BindingFlags.Instance | BindingFlags.Public, [identifier.GetType()]);
            if (unlock == null || delete == null)
                return null;

            return () =>
            {
                try
                {
                    unlock.Invoke(state, [Constants.GlamourerLockKey]);
                    delete.Invoke(manager, [identifier]);
                    return true;
                }
                catch (Exception ex)
                {
                    PluginLog.Debug($"Glamourer state removal failed: {ex.Message}");
                    return false;
                }
            };
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Glamourer state reflection failed: {ex.Message}");
            return null;
        }
    }

    public void UnlockState(IGameObject obj)
    {
        if (!IsReady() || obj.Address == IntPtr.Zero) return;

        PluginLog.Information($"Glamourer explicitly unlocking state for object index {obj.ObjectIndex} with key.");
        TryInvoke($"unlock the state of object index {obj.ObjectIndex}",
            () => _unlockState.Invoke(obj.ObjectIndex, Constants.GlamourerLockKey));
    }

    public void RevertToAutomation(IGameObject obj)
    {
        if (!IsReady() || obj.Address == IntPtr.Zero) return;

        PluginLog.Information($"Glamourer reverting to automation for object index {obj.ObjectIndex}.");
        TryInvoke($"revert object index {obj.ObjectIndex} to automation", () => _revertToAutomation.Invoke(obj.ObjectIndex));
    }

    /// <summary>
    /// Glamourer remembers the look of a character that is gone, and keeps it locked. The next one with the same name would
    /// get it again.
    /// </summary>
    public void RevertMissing(string characterName)
    {
        if (!IsReady() || string.IsNullOrEmpty(characterName)) return;

        PluginLog.Information($"Glamourer reverting '{characterName}', who is not there anymore.");
        TryInvoke($"unlock the state of '{characterName}'",
            () => _unlockStateName.Invoke(characterName, Constants.GlamourerLockKey));
        TryInvoke($"revert '{characterName}'", () => _revertStateName.Invoke(characterName, Constants.GlamourerLockKey));
    }

    /// <summary> An error with one character must not keep the others from getting their own look back. </summary>
    private static void TryInvoke(string action, Func<GlamourerApiEc> invoke)
    {
        try
        {
            var result = invoke();
            if (result is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
                PluginLog.Warning($"Glamourer could not {action}: {result}");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Glamourer could not {action}: {ex}");
        }
    }

    public string GetCharacterCustomization(ICharacter c, bool includeLocked = true)
    {
        if (!IsReady()) return string.Empty;

        try
        {
            PluginLog.Debug($"Getting customization for {c.Name} / {c.ObjectIndex}");
            var (code, base64) = _getStateBase64.Invoke(c.ObjectIndex,
                includeLocked ? TryGetLockKey(c.ObjectIndex) : 0);
            if (code == GlamourerApiEc.Success && !string.IsNullOrEmpty(base64))
                return base64;

            PluginLog.Warning($"Glamourer GetStateBase64 returned {code} for {c.Name.TextValue} (index {c.ObjectIndex}). Returning empty string.");
            return string.Empty;
        }
        catch (Exception ex)
        {
            PluginLog.Warning("Glamourer IPC error: " + ex.Message);
            return string.Empty;
        }
    }

    public override bool IsReady()
    {
        // Asking a plugin that is not there costs an error each time.
        if (!IsPluginLoaded())
            return false;

        try
        {
            var version = _version.Invoke();
            return version is { Major: 1, Minor: >= 8 };
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Glamourer] IsReady check failed: {ex.Message}");
            return false;
        }
    }

    protected override void OnPluginStateChanged(bool isAvailable, bool wasAvailable)
    {
        if (isAvailable && !wasAvailable)
            PluginLog.Information("[Glamourer] Plugin loaded/reloaded");
        else if (!isAvailable && wasAvailable)
            PluginLog.Information("[Glamourer] Plugin unloaded");

        if (isAvailable != wasAvailable)
            ResetReflectionState();
    }

    private uint TryGetLockKey(int objectIndex)
    {
        try
        {
            return FindState(objectIndex) is { } state && _combinationField!.GetValue(state) is uint key ? key : 0;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Glamourer lock key reflection failed: {ex.Message}");
            return 0;
        }
    }

    private object? FindState(int objectIndex)
    {
        InitializeReflection();
        if (_objectsIndexer == null || _getOrCreateMethod == null || _combinationField == null)
            return null;

        var objectManager = _actorObjectsField!.GetValue(_actorObjectManager);
        var actor = objectManager == null ? null : _objectsIndexer.GetValue(objectManager, [objectIndex]);
        if (actor == null)
            return null;

        var args = new object?[] { actor, null };
        return _getOrCreateMethod.Invoke(_stateManager, args) is true ? args[1] : null;
    }

    private void InitializeReflection()
    {
        if (_reflectionInitialized) return;
        ResetReflectionState();

        try
        {
            if (!TryGetLoadedPluginInstance("Glamourer", out var plugin))
                return;

            var assembly = plugin.GetType().Assembly;
            var services = plugin.GetType().GetField("_services", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(plugin);
            var provider = services?.GetType().GetProperty("Provider", BindingFlags.Instance | BindingFlags.Public)?.GetValue(services) as IServiceProvider;
            var stateApiType = assembly.GetType("Glamourer.Api.StateApi");
            var stateApi = provider != null && stateApiType != null ? provider.GetService(stateApiType) : null;
            if (stateApi == null || stateApiType == null)
                return;

            _stateManager = stateApiType.GetField("_stateManager", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(stateApi);
            _designConverter = stateApiType.GetField("_converter", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(stateApi);
            _actorObjectManager = stateApiType.GetField("_objects", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(stateApi);
            if (_stateManager == null || _actorObjectManager == null)
                return;

            var actorStateType = assembly.GetType("Glamourer.State.ActorState");
            _actorObjectsField = _actorObjectManager.GetType().GetField("Objects", BindingFlags.Instance | BindingFlags.Public);
            _objectsIndexer = _actorObjectsField?.FieldType.GetProperty("Item", [typeof(int)]);
            _combinationField = actorStateType?.GetField("Combination", BindingFlags.Instance | BindingFlags.Public);
            _getOrCreateMethod = _stateManager.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "GetOrCreate"
                    && m.GetParameters() is { Length: 2 } p
                    && p[1].IsOut && p[1].ParameterType.GetElementType() == actorStateType);

            var ready = _objectsIndexer != null && _getOrCreateMethod != null && _combinationField != null;
            if (!ready)
            {
                PluginLog.Debug("Glamourer lock key reflection incomplete; it will be retried.");
                ResetReflectionState();
                return;
            }

            _reflectionInitialized = true;
            PluginLog.Debug("Glamourer lock key reflection initialized successfully.");
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"Glamourer reflection initialization failed: {ex.Message}");
            ResetReflectionState();
        }
    }

    private void ResetReflectionState()
    {
        _reflectionInitialized = false;
        _stateManager = null;
        _designConverter = null;
        _actorObjectManager = null;
        _actorObjectsField = null;
        _objectsIndexer = null;
        _getOrCreateMethod = null;
        _combinationField = null;
    }
}
