using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace Dellow.Services.SnapshotManager;

public class GPoseService : IGPoseService
{
    private readonly IActiveSnapshotManager _activeSnapshotManager;
    private Hook<ExitGPoseDelegate>? _exitGPoseHook;
    private bool _initialized;
    private bool _wasInGpose;

    public GPoseService(IActiveSnapshotManager activeSnapshotManager)
    {
        _activeSnapshotManager = activeSnapshotManager;
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        _exitGPoseHook?.Dispose();
    }

    public event Action? GPoseExited;

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!_initialized) Initialize();

        var isInGpose = PluginUtil.IsInGpose();
        if (isInGpose && !_wasInGpose)
        {
            PluginLog.Debug("GPose entered.");
            OnGPoseEntered();
        }

        _wasInGpose = isInGpose;
    }

    private void OnGPoseEntered()
    {
        _activeSnapshotManager.OnGPoseEntered();
    }

    private unsafe void Initialize()
    {
        if (_initialized)
            return;

        try
        {
            var framework = Framework.Instance();
            var uiModule = framework == null ? null : framework->UIModule;
            if (uiModule == null)
                return;

            // Set first, because an error would only be repeated in every frame.
            _initialized = true;
            var exitGPoseAddress = (IntPtr)uiModule->VirtualTable->ExitGPose;
            _exitGPoseHook = Svc.Hook.HookFromAddress<ExitGPoseDelegate>(
                exitGPoseAddress,
                ExitGPoseDetour
            );
            _exitGPoseHook.Enable();
            PluginLog.Debug("GPoseService initialized with ExitGPose hook.");
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Failed to initialize GPoseService hook: {ex}");
        }
    }

    private unsafe void ExitGPoseDetour(UIModule* uiModule)
    {
        try
        {
            PluginLog.Debug("GPose exit detected via hook. Running automatic revert logic.");
            _activeSnapshotManager.RevertAllSnapshotsOnGposeExit();
            OnGPoseExited();
            GPoseExited?.Invoke();
        }
        catch (Exception ex)
        {
            // The game would crash, or GPose would stay open.
            PluginLog.Error($"Failed to revert looks when GPose was closed: {ex}");
        }

        _exitGPoseHook!.Original(uiModule);
    }

    private void OnGPoseExited()
    {
        _activeSnapshotManager.OnGPoseExited();
    }

    private unsafe delegate void ExitGPoseDelegate(UIModule* uiModule);
}