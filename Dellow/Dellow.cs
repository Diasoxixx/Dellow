using Dellow.Services.GameView;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using ECommons;
using ECommons.Configuration;
using Dellow.Features.Mcdf;
using Dellow.Features.Pcp;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services;
using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;
using Dellow.Services.World;
using Dellow.UI.Windows;
using Module = ECommons.Module;

namespace Dellow;

public sealed partial class Dellow : IDalamudPlugin
{
    private const string CommandName = "/dellow";
    private const string ShortCommandName = "/dell";
    private const string VisibilityCommandName = "/plook";
    private readonly ConcurrentQueue<Action> _mainThreadActions = new();
    private readonly SemaphoreSlim _snapshotRefreshGate = new(1, 1);
    private readonly Luna.ImSharpDalamudContext _imSharpContext;
    private int _disposed;

    public Dellow(IDalamudPluginInterface pluginInterface)
    {
        ECommonsMain.Init(pluginInterface, this, Module.DalamudReflector);
        LoadOwnLibraries(pluginInterface);

        Log = new Luna.MainLogger(Name);
        _imSharpContext = new Luna.ImSharpDalamudContext(
            Svc.PluginInterface,
            Svc.PluginInterface.UiBuilder,
            Svc.Framework,
            Log
        );

        ImportLegacySettings();
        Configuration = LoadSettings();

        if (string.IsNullOrEmpty(Configuration.WorkingDirectory))
        {
            Configuration.WorkingDirectory = Svc.PluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(Configuration.WorkingDirectory);
            Configuration.SaveNow();
            PluginLog.Information(
                $"Snapshot directory has been defaulted to: {Configuration.WorkingDirectory}"
            );
        }

        IpcManager = new IpcManager();
        ActorService = new ActorService(IpcManager, Configuration);

        SnapshotIndexService = new SnapshotIndexService(Configuration);
        ActiveSnapshotManager = new ActiveSnapshotManager(IpcManager, Configuration);
        GPoseService = new GPoseService(ActiveSnapshotManager);
        SnapshotFileService = new SnapshotFileService(Configuration, IpcManager, SnapshotIndexService,
            ActiveSnapshotManager.GetFilesInUse);

        FileDialogManager = new FileDialogs(this);
        ModExport = new ModExport(this);
        SnapshotChangedItemService = new SnapshotChangedItemService(Log);
        SnapshotApplicationService = new SnapshotApplicationService(IpcManager, ActiveSnapshotManager,
            Configuration, SnapshotChangedItemService);
        var completer = new LookCompleter(SnapshotChangedItemService, () => Configuration.WorkingDirectory, IpcManager.PenumbraGetModDirectory,
            IpcManager.GetMareFileCachePath);
        LookCompleter.Shared = completer;
        FoundFiles.Clean(false);
        McdfManager = new McdfManager(Configuration, SnapshotFileService, () => QueueAction(InvokeSnapshotsUpdated), completer);
        PcpManager = new PcpManager(Configuration, SnapshotFileService, SnapshotChangedItemService, () => QueueAction(InvokeSnapshotsUpdated), completer);
        LookBodies = new LookBodies(this, SnapshotChangedItemService);
        SnapshotsUpdated += LookBodies.Update;
        PmpManager = new PmpExportManager(Configuration, SnapshotChangedItemService, IpcManager.PenumbraGetModDirectory, completer);
        SnapshotFS = new Luna.BaseFileSystem("DellowSnapshots", Log, false);

        RenameLegacyFiles();
        SnapshotIndexService.RefreshSnapshotIndex();
        RunInitialSnapshotMigration();
        RunStorageCleanup();

        Notify.Configuration = Configuration;
        WorldWeather = new WorldWeather(Configuration);
        TargeterWatch = new TargeterWatch(this);
        EmoteWatch = new EmoteWatch(this);
        CrowdHider = new CrowdHider(this);
        TargeterGlow = new UI.TargeterGlow(this);
        DellowTheme.LoadFonts();
        ConfigWindow = new ConfigWindow(this, Configuration, ActiveSnapshotManager, IpcManager);
        MainWindow = new MainWindow(this, ActorService, ActiveSnapshotManager, McdfManager, PcpManager, PmpManager,
            SnapshotChangedItemService, SnapshotApplicationService, SnapshotFileService, SnapshotIndexService,
            IpcManager);
        WindowSystem.AddWindow(ConfigWindow);
        var actorSpreader = new ActorSpreader(IpcManager, ActorService);
        GroupSceneService = new GroupSceneService(Configuration, SnapshotApplicationService, actorSpreader,
            IpcManager, ActorService);
        SyncedLooks = new SyncedLookStore(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "SyncedLooks"));
        KeptPictures = new KeptPictures(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "Pictures"));
        SyncedFiles = new SyncedFileFinder(() => Configuration.SyncFolders.ToArray(), IpcManager.GetMareFileCachePath,
            IpcManager.GetMareCompressedCopy);
        ExecuteBackgroundTask(() =>
        {
            SyncedLooks.Load();
            return Task.CompletedTask;
        });
        ReshapedGear.Load(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "ReshapedGear.json"));
        ExecuteBackgroundTask(() =>
        {
            FileHashes.Load(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "FileHashes.bin"));
            return Task.CompletedTask;
        });
        ShaderCache.Folder = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "Shaders");
        ExecuteBackgroundTask(() =>
        {
            ShaderCache.Clean();
            return Task.CompletedTask;
        });
        SyncedLookPhotographer = new SyncedLookPhotographer(this, SyncedLooks, SyncedFiles);
        SyncedLookRecorder = new SyncedLookRecorder(this, SyncedLooks, SyncedFiles, SyncedLookPhotographer);
        SyncedLookForgetter = new SyncedLookForgetter(SyncedLooks, SyncedFiles,
            () => AskAboutFriendLooks(() => MainWindow.CanCheckFriendLooks() ? MainWindow.GetForgetSettings() : null),
            entries => AskAboutFriendLooks(() => MainWindow.GetForgettableFriendLooks(entries)),
            entries => QueueAction(() => MainWindow.OnFriendLooksForgotten(entries)));
        ExecuteBackgroundTask(SyncedLookForgetter.RunAsync);
        SceneWindow = new SceneWindow(this, MainWindow, ActorService, ActiveSnapshotManager, GroupSceneService,
            actorSpreader, SnapshotIndexService, IpcManager);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(SceneWindow);
        WeatherWindow = new WeatherWindow(this);
        WindowSystem.AddWindow(WeatherWindow);
        ShortcutWindow = new ShortcutWindow(this);
        WindowSystem.AddWindow(ShortcutWindow);
        VisibilityWindow = new VisibilityWindow(this);
        WindowSystem.AddWindow(VisibilityWindow);
        TargeterWindow = new TargeterWindow(this);
        WindowSystem.AddWindow(TargeterWindow);
        TailMixWindow = new TailMixWindow(this);
        WindowSystem.AddWindow(TailMixWindow);
        BoardHintWindow = new BoardHintWindow(this);
        GameSummaryWindow = new GameSummaryWindow(this);
        WindowSystem.AddWindow(GameSummaryWindow);
        WindowSystem.AddWindow(BoardHintWindow);
        WindowSystem.AddWindow(new BoardPanelWindow(this, BoardHintWindow));
        CardHelperWindow = new CardHelperWindow(this);
        WindowSystem.AddWindow(CardHelperWindow);
        PoolHelperWindow = new PoolHelperWindow(this);
        WindowSystem.AddWindow(PoolHelperWindow);
        RaceHelperWindow = new RaceHelperWindow(this);
        WindowSystem.AddWindow(RaceHelperWindow);
        GameHelper = new UI.GameHelper(Configuration, BoardHintWindow, CardHelperWindow, PoolHelperWindow, RaceHelperWindow);
        ModelViewerWindow = new ModelViewerWindow(this, MainWindow, SnapshotChangedItemService);
        // They are still changed if the game went down while it drew in the viewer.
        if (Configuration.ChangedGameSettings.Count > 0)
            Svc.Framework.RunOnTick(() => new GameViewSettings(Configuration).Update(false), TimeSpan.FromSeconds(5));
        WindowSystem.AddWindow(ModelViewerWindow);

        Svc.Commands.AddHandler(
            CommandName,
            new CommandInfo(OnCommand)
            {
                HelpMessage = $"Opens the Dellow window. \"{CommandName} config\" opens the settings, and \"{CommandName} shortcuts\" a small window with buttons for other plugins. "
                              + $"\"{CommandName} chess\" gives hints for chess and checkers in Slappy & Grabby. "
                              + $"These can be used in macros:\n{MainWindow.CommandHelp}"
            }
        );
        Svc.Commands.AddHandler(
            ShortCommandName,
            new CommandInfo(OnCommand) { HelpMessage = $"Short for {CommandName}" }
        );
        // Another plugin can have it already, and then its command stays.
        Svc.Commands.AddHandler(
            VisibilityCommandName,
            new CommandInfo(OnVisibilityCommand) { HelpMessage = VisibilityCommandHelp }
        );

        _codePreparer = new CodePreparer(Svc.ClientState.IsLoggedIn, IpcManager.PrepareMare);
        Svc.PluginInterface.UiBuilder.Draw += DrawUI;
        Svc.PluginInterface.UiBuilder.OpenConfigUi += DrawConfigUI;
        Svc.PluginInterface.UiBuilder.DisableGposeUiHide = true;
        // The effect around people stays, and the windows follow their own setting, see HidesWindows.
        Svc.PluginInterface.UiBuilder.DisableUserUiHide = true;
        Svc.PluginInterface.UiBuilder.OpenMainUi += ToggleMainUI;
        Svc.ClientState.Logout += OnLogout;
    }

    /// <summary>
    /// The libraries would only be loaded when they are used for the first time. By then, the folder of a test version can
    /// already be moved or have a newer version in it.
    /// </summary>
    private static void LoadOwnLibraries(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            if (AssemblyLoadContext.GetLoadContext(typeof(Dellow).Assembly) is not { } context
                || pluginInterface.AssemblyLocation.DirectoryName is not { } folder)
                return;

            foreach (var file in Directory.EnumerateFiles(folder, "*.dll"))
                try
                {
                    context.LoadFromAssemblyName(new AssemblyName(Path.GetFileNameWithoutExtension(file)));
                }
                catch (Exception ex)
                {
                    PluginLog.Verbose($"Could not load {Path.GetFileName(file)} early: {ex.Message}");
                }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not load the libraries early: {ex}");
        }
    }

    public string Name => "Dellow";

    public Luna.LunaLogger Log { get; }

    public Configuration Configuration { get; }
    public WindowSystem WindowSystem { get; } = new("Dellow");
    internal FileDialogs FileDialogManager { get; }
    private readonly CodePreparer? _codePreparer;

    /// <summary> Whether the sync plugins can be asked without a stutter. </summary>
    internal bool CanAskSyncPlugins
        => _codePreparer?.IsSyncReady == true;

    /// <summary> Where exported mods go. </summary>
    internal ModExport ModExport { get; }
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
    public GroupSceneService GroupSceneService { get; }
    public Luna.BaseFileSystem SnapshotFS { get; }

    public string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "Unknown";

    internal SyncedLookStore SyncedLooks { get; }
    internal KeptPictures KeptPictures { get; }
    internal SyncedFileFinder SyncedFiles { get; }
    internal SyncedLookRecorder SyncedLookRecorder { get; }
    internal SyncedLookPhotographer SyncedLookPhotographer { get; }
    internal SyncedLookForgetter SyncedLookForgetter { get; }
    internal LookBodies LookBodies { get; }
    internal ConfigWindow ConfigWindow { get; }
    internal MainWindow MainWindow { get; }
    internal SceneWindow SceneWindow { get; }
    internal WorldWeather WorldWeather { get; }
    internal CrowdHider CrowdHider { get; }
    internal UI.TargeterGlow TargeterGlow { get; }
    internal WeatherWindow WeatherWindow { get; }
    internal ShortcutWindow ShortcutWindow { get; }
    internal VisibilityWindow VisibilityWindow { get; }
    internal TargeterWatch TargeterWatch { get; }
    internal EmoteWatch EmoteWatch { get; }
    internal TargeterWindow TargeterWindow { get; }
    internal TailMixWindow TailMixWindow { get; }
    internal BoardHintWindow BoardHintWindow { get; }
    internal GameSummaryWindow GameSummaryWindow { get; }
    internal CardHelperWindow CardHelperWindow { get; }
    internal PoolHelperWindow PoolHelperWindow { get; }
    internal RaceHelperWindow RaceHelperWindow { get; }
    internal UI.GameHelper GameHelper { get; }
    internal ModelViewerWindow ModelViewerWindow { get; }

    /// <summary> Has the modded skeletons of all looks and installed mods. </summary>
    internal SkeletonLibrary CreateSkeletonLibrary()
        => new(Configuration.WorkingDirectory, IpcManager.PenumbraGetModDirectory());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        ActiveSnapshotManager.IsClosing = true;
        // Again at the end, but something in between could go wrong.
        Configuration.SaveIfDue(true);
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

        CrowdHider.Dispose();
        TargeterWatch.Dispose();
        EmoteWatch.Dispose();
        TargeterWindow.Dispose();
        WorldWeather.Dispose();
        StopSelfTest();
        _codePreparer?.Dispose();
        FileDialogManager.Dispose();
        SyncedLookRecorder.Dispose();
        SyncedLookPhotographer.Dispose();
        SyncedLookForgetter.Dispose();
        WindowSystem.RemoveAllWindows();
        Svc.Commands.RemoveHandler(CommandName);
        Svc.Commands.RemoveHandler(ShortCommandName);
        Svc.Commands.RemoveHandler(VisibilityCommandName);
        GameHelper.Dispose();
        BoardHintWindow.Dispose();
        GameSummaryWindow.Dispose();
        CardHelperWindow.Dispose();
        PoolHelperWindow.Dispose();
        RaceHelperWindow.Dispose();
        ModelViewerWindow.Dispose();
        MainWindow.Dispose();
        MainWindow.ForgetUnsavedLook();
        DellowTheme.Dispose();
        ConfigWindow.Dispose();
        FoundFiles.Clean(true);
        GPoseService.Dispose();
        (SnapshotChangedItemService as IDisposable)?.Dispose();
        IpcManager.Dispose(); // Dispose IpcManager to clean up plugin tracking
        Svc.ClientState.Logout -= OnLogout;
        Svc.PluginInterface.UiBuilder.Draw -= DrawUI;
        // A picture that is still shown stays in memory, because this can be in the middle of a frame.
        Svc.PluginInterface.UiBuilder.OpenConfigUi -= DrawConfigUI;
        Svc.PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUI;
        Svc.PluginInterface.UiBuilder.DisableGposeUiHide = false;
        Svc.PluginInterface.UiBuilder.DisableUserUiHide = false;
        _imSharpContext.Dispose();
        Configuration.SaveIfDue(true);
        ECommonsMain.Dispose();
    }

    private void OnLogout(int type, int code)
    {
        if (ActiveSnapshotManager.HasActiveSnapshots)
            ActiveSnapshotManager.RevertAllSnapshots();
        MainWindow.ClearActorSelection();
    }

}
