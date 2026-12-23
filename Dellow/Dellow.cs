using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using ECommons;
using ECommons.Configuration;
using Dellow.Features.Mcdf;
using Dellow.Features.Pcp;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;
using Module = ECommons.Module;

namespace Dellow;

public sealed partial class Dellow : IDalamudPlugin
{
    private const string CommandName = "/dellow";
    private readonly ConcurrentQueue<Action> _mainThreadActions = new();
    private readonly SemaphoreSlim _snapshotRefreshGate = new(1, 1);
    private readonly Luna.ImSharpDalamudContext _imSharpContext;
    private int _disposed;

    public Dellow(IDalamudPluginInterface pluginInterface)
    {
        ECommonsMain.Init(pluginInterface, this, Module.DalamudReflector);

        Log = new Luna.MainLogger(Name);
        _imSharpContext = new Luna.ImSharpDalamudContext(
            Svc.PluginInterface,
            Svc.PluginInterface.UiBuilder,
            Svc.Framework,
            Log
        );

        ImportLegacySettings();
        EzConfig.Migrate<Configuration>();
        Configuration = EzConfig.Init<Configuration>();

        if (string.IsNullOrEmpty(Configuration.WorkingDirectory))
        {
            Configuration.WorkingDirectory = Svc.PluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(Configuration.WorkingDirectory);
            Configuration.Save();
            PluginLog.Information(
                $"Snapshot directory has been defaulted to: {Configuration.WorkingDirectory}"
            );
        }

        IpcManager = new IpcManager();
        ActorService = new ActorService(IpcManager, Configuration);

        SnapshotIndexService = new SnapshotIndexService(Configuration);
        ActiveSnapshotManager = new ActiveSnapshotManager(IpcManager, Configuration);
        GPoseService = new GPoseService(ActiveSnapshotManager);
        ActorSpawner = new ActorSpawner(IpcManager);
        SnapshotFileService = new SnapshotFileService(Configuration, IpcManager, SnapshotIndexService);
        SnapshotApplicationService = new SnapshotApplicationService(IpcManager, ActiveSnapshotManager);

        McdfManager = new McdfManager(Configuration, SnapshotFileService, () => QueueAction(InvokeSnapshotsUpdated));
        PcpManager = new PcpManager(Configuration, SnapshotFileService, () => QueueAction(InvokeSnapshotsUpdated));
        PmpManager = new PmpExportManager(Configuration);
        SnapshotChangedItemService = new SnapshotChangedItemService(Log);
        SnapshotFS = new Luna.BaseFileSystem("DellowSnapshots", Log, false);

        RenameLegacyFiles();
        SnapshotIndexService.RefreshSnapshotIndex();
        RunInitialSnapshotMigration();
        RunStorageCleanup();

        ConfigWindow = new ConfigWindow(this, Configuration, ActiveSnapshotManager, IpcManager);
        MainWindow = new MainWindow(this, ActorService, ActiveSnapshotManager, McdfManager, PcpManager, PmpManager,
            SnapshotChangedItemService, SnapshotApplicationService, SnapshotFileService, SnapshotIndexService,
            IpcManager);
        WindowSystem.AddWindow(ConfigWindow);
        ActorSpreader = new ActorSpreader(IpcManager, ActorService);
        GroupSceneService = new GroupSceneService(Configuration, SnapshotApplicationService, ActorSpreader,
            ActorSpawner, ActorService);
        SceneWindow = new SceneWindow(this, MainWindow, ActorService, ActiveSnapshotManager, GroupSceneService,
            ActorSpreader, SnapshotIndexService, ActorSpawner);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(SceneWindow);

        Svc.Commands.AddHandler(
            CommandName,
            new CommandInfo(OnCommand) { HelpMessage = "Opens main Dellow interface" }
        );

        Svc.PluginInterface.UiBuilder.Draw += DrawUI;
        Svc.PluginInterface.UiBuilder.OpenConfigUi += DrawConfigUI;
        Svc.PluginInterface.UiBuilder.DisableGposeUiHide = true;
        Svc.PluginInterface.UiBuilder.OpenMainUi += ToggleMainUI;
        Svc.ClientState.Logout += OnLogout;
    }

    public string Name => "Dellow";

    public Luna.LunaLogger Log { get; }

    public Configuration Configuration { get; }
    public WindowSystem WindowSystem { get; } = new("Dellow");
    public FileDialogManager FileDialogManager { get; } = new();

    public IIpcManager IpcManager { get; }
    public IActorService ActorService { get; }
    public ISnapshotApplicationService SnapshotApplicationService { get; }
    public ISnapshotIndexService SnapshotIndexService { get; }
    public IActiveSnapshotManager ActiveSnapshotManager { get; }
    public IGPoseService GPoseService { get; }
    public ISnapshotFileService SnapshotFileService { get; }
    public IMcdfManager McdfManager { get; }
    public IPcpManager PcpManager { get; }
    public IPmpExportManager PmpManager { get; }
    public ISnapshotChangedItemService SnapshotChangedItemService { get; }
    public ActorSpawner ActorSpawner { get; }
    public ActorSpreader ActorSpreader { get; }
    public GroupSceneService GroupSceneService { get; }
    public Luna.BaseFileSystem SnapshotFS { get; }

    public string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown";

    internal ConfigWindow ConfigWindow { get; }
    internal MainWindow MainWindow { get; }
    internal SceneWindow SceneWindow { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Revert while Penumbra/Glamourer/C+ IPC is still available. Otherwise
        // temp collections and locks would stick around after disable/update.
        try
        {
            if (ActiveSnapshotManager.HasActiveSnapshots)
            {
                PluginLog.Information("Plugin unloading: reverting active snapshots.");
                ActiveSnapshotManager.RevertAllSnapshots(notify: false);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Error($"Failed to revert active snapshots during unload: {ex}");
        }

        WindowSystem.RemoveAllWindows();
        Svc.Commands.RemoveHandler(CommandName);
        MainWindow.Dispose();
        ConfigWindow.Dispose();
        GPoseService.Dispose();
        (SnapshotChangedItemService as IDisposable)?.Dispose();
        IpcManager.Dispose(); // Dispose IpcManager to clean up plugin tracking
        Svc.ClientState.Logout -= OnLogout;
        Svc.PluginInterface.UiBuilder.Draw -= DrawUI;
        Svc.PluginInterface.UiBuilder.OpenConfigUi -= DrawConfigUI;
        Svc.PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUI;
        Svc.PluginInterface.UiBuilder.DisableGposeUiHide = false;
        _imSharpContext.Dispose();
        ECommonsMain.Dispose();
    }

    private void OnLogout(int type, int code)
    {
        if (ActiveSnapshotManager.HasActiveSnapshots)
            ActiveSnapshotManager.RevertAllSnapshots();
        MainWindow.ClearActorSelection();
    }

}
