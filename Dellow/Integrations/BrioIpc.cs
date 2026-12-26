using System.Reflection;
using Dalamud.Plugin.Ipc;
using Dellow.Services;

namespace Dellow.Integrations;

public sealed class BrioIpc : IpcSubscriber
{
    // Signatures from the Brio.API package, version 3.
    private readonly ICallGateSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)> _getModelTransform =
        Svc.PluginInterface.GetIpcSubscriber<IGameObject, (Vector3?, Quaternion?, Vector3?)>(
            "Brio.GetModelTransform.V3");
    private readonly ICallGateSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool> _setModelTransform =
        Svc.PluginInterface.GetIpcSubscriber<IGameObject, Vector3?, Quaternion?, Vector3?, bool, bool>(
            "Brio.SetModelTransform.V3");
    private readonly ICallGateSubscriber<ulong, bool, bool, IGameObject?> _spawnActor =
        Svc.PluginInterface.GetIpcSubscriber<ulong, bool, bool, IGameObject?>("Brio.SpawnActor.V3");
    private FieldInfo? _brioActorEntityRawNameField;
    private Type? _brioActorEntityType;
    private ConstructorInfo? _brioEntityIdConstructor;
    private Type? _brioEntityIdType;
    private object? _brioEntityManagerInstance;
    private Type? _brioEntityManagerType;
    private Type? _brioEntityType;
    private MethodInfo? _brioGetServiceMethod;
    private bool _brioSearched;
    private FieldInfo? _brioServicesField;
    private MethodInfo? _brioTryGetEntityMethod;

    public BrioIpc() : base("Brio")
    {
    }

    public string? GetActorName(IGameObject actor)
    {
        if (!IsReady()) return null;

        InitializeBrioIpc();

        if (_brioEntityManagerInstance == null) return null;

        try
        {
            var entityIdString = $"actor_{actor.Address}";
            var entityId = _brioEntityIdConstructor!.Invoke(new object[] { entityIdString });

            var parameters = new[] { entityId, null };
            var result = (bool)_brioTryGetEntityMethod!.Invoke(_brioEntityManagerInstance, parameters)!;

            if (!result) return null;

            var brioEntity = parameters[1];
            if (brioEntity == null || !_brioActorEntityType!.IsInstanceOfType(brioEntity)) return null;

            var rawName = _brioActorEntityRawNameField!.GetValue(brioEntity) as string;
            return string.IsNullOrEmpty(rawName) ? null : rawName;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Error during Brio GetActorName reflection: {ex.Message}");
            return null;
        }
    }

    public bool CanSpawnActors
        => _spawnActor.HasFunction;

    /// <summary> Spawns an actor in GPose at the position of the own character. It takes a moment until it is shown. </summary>
    public IGameObject? SpawnActor()
    {
        // Brio's SpawnFlags.Default, which copies the position. Dalamud converts the number to the enum.
        const ulong defaultFlags = 4;
        if (!IsReady()) return null;

        try
        {
            return _spawnActor.InvokeFunc(defaultFlags, false, false);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Brio IPC] Could not spawn an actor: {ex}");
            return null;
        }
    }

    /// <summary> Moves the shown model of an actor in GPose. The scale stays as it is. </summary>
    /// <param name="turn"> How much to turn it in the world, or null to leave the rotation as it is. </param>
    public bool MoveActor(IGameObject actor, Vector3 offset, Quaternion? turn = null)
    {
        if (!IsReady()) return false;

        try
        {
            var (position, rotation, _) = _getModelTransform.InvokeFunc(actor);
            return position != null && _setModelTransform.InvokeFunc(actor, position + offset, turn * rotation, null, false);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Brio IPC] Could not move the actor at index {actor.ObjectIndex}: {ex.Message}");
            return false;
        }
    }

    private void InitializeBrioIpc()
    {
        if (_brioSearched) return;

        PluginLog.Debug("[Brio IPC] Starting initialization...");

        try
        {
            if (!TryGetLoadedPluginInstance("Brio", out var brioPlugin))
                return;

            var brioAssembly = brioPlugin.GetType().Assembly;

            _brioServicesField = brioAssembly.GetType("Brio.Brio")
                ?.GetField("_services", BindingFlags.NonPublic | BindingFlags.Static);

            var serviceProvider = _brioServicesField?.GetValue(null);
            if (serviceProvider == null) return;

            _brioGetServiceMethod = serviceProvider.GetType().GetMethod("GetService", new[] { typeof(Type) });
            _brioEntityManagerType = brioAssembly.GetType("Brio.Entities.EntityManager");

            if (_brioGetServiceMethod == null || _brioEntityManagerType == null)
            {
                PluginLog.Error("[Brio IPC] Could not find critical reflection members. Brio may have updated.");
                _brioSearched = true;
                return;
            }

            _brioEntityManagerInstance =
                _brioGetServiceMethod.Invoke(serviceProvider, new object[] { _brioEntityManagerType });
            if (_brioEntityManagerInstance == null) return;

            _brioEntityIdType = brioAssembly.GetType("Brio.Entities.Core.EntityId");
            _brioEntityType = brioAssembly.GetType("Brio.Entities.Core.Entity");
            _brioActorEntityType = brioAssembly.GetType("Brio.Entities.Actor.ActorEntity");

            if (_brioEntityIdType == null || _brioEntityType == null || _brioActorEntityType == null)
            {
                PluginLog.Error(
                    "[Brio IPC] Could not find one or more required Brio entity types. Brio may have updated.");
                ResetBrioIpcState();
                _brioSearched = true;
                return;
            }

            _brioEntityIdConstructor = _brioEntityIdType.GetConstructor(new[] { typeof(string) });
            _brioTryGetEntityMethod = _brioEntityManagerType.GetMethod("TryGetEntity",
                new[] { _brioEntityIdType, _brioEntityType.MakeByRefType() });
            _brioActorEntityRawNameField = _brioActorEntityType.GetField("RawName");

            if (_brioEntityIdConstructor == null || _brioTryGetEntityMethod == null ||
                _brioActorEntityRawNameField == null)
            {
                PluginLog.Error("[Brio IPC] Could not find one or more required Brio members. Brio may have updated.");
                ResetBrioIpcState();
                _brioSearched = true;
                return;
            }

            PluginLog.Information("Brio IPC initialized successfully.");
            _brioSearched = true;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Brio IPC] An exception occurred during initialization:\n{ex}");
            ResetBrioIpcState();
            _brioSearched = true;
        }
    }

    protected override void OnPluginStateChanged(bool isAvailable, bool wasAvailable)
    {
        PluginLog.Information($"[Brio IPC] Plugin state changed: {wasAvailable} -> {isAvailable}. Resetting cache.");
        ResetBrioIpcState();
        _brioSearched = false; // Allow re-initialization
    }

    private void ResetBrioIpcState()
    {
        _brioServicesField = null;
        _brioGetServiceMethod = null;
        _brioEntityManagerType = null;
        _brioEntityManagerInstance = null;
        _brioEntityIdConstructor = null;
        _brioTryGetEntityMethod = null;
        _brioActorEntityRawNameField = null;
        _brioActorEntityType = null;
        _brioEntityIdType = null;
        _brioEntityType = null;
    }
}
