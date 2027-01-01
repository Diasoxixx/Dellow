using Dalamud.Interface.Windowing;
using Dellow.Features.Mcdf;
using Dellow.Features.Pcp;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using Dalamud.Plugin.Services;

namespace Dellow.UI.Windows;

public partial class MainWindow : DellowWindow, IDisposable
{
    private readonly IActiveSnapshotManager _activeSnapshotManager;
    private readonly IActorService _actorService;
    private readonly IIpcManager _ipcManager;
    private readonly IMcdfManager _mcdfManager;
    private readonly IPcpManager _pcpManager;
    private readonly IPmpExportManager _pmpExportManager;
    private readonly ISnapshotChangedItemService _snapshotChangedItemService;
    private readonly Dellow _dellow;
    private readonly ISnapshotApplicationService _snapshotApplicationService;
    private readonly SnapshotCombo _snapshotCombo;
    private readonly ISnapshotFileService _snapshotFileService;
    private readonly ISnapshotIndexService _snapshotIndexService;
    private readonly PmpCategoryIconDrawer _pmpCategoryIcons = new();

    private CustomizeHistory _customizeHistory = new();

    private GlamourerHistory _glamourerHistory = new();
    private HistoryEntryBase? _historyEntryToDelete;

    private HistoryEntryBase? _historyEntryToRename;

    private readonly HistoryEntryCombo<GlamourerHistoryEntry> _pcpGlamourerCombo;
    private readonly HistoryEntryCombo<CustomizeHistoryEntry> _pcpCustomizeCombo;
    private readonly HistoryEntryCombo<GlamourerHistoryEntry> _pmpHistoryCombo;

    private GlamourerHistoryEntry? PcpSelectedGlamourerEntry
        => _pcpGlamourerCombo.Selection;

    private CustomizeHistoryEntry? PcpSelectedCustomizeEntry
        => _pcpCustomizeCombo.Selection;

    private string? PmpSelectedFileMapId
        => _pmpHistoryCombo.Selection?.FileMapId;

    private string? PmpSelectedGlamourerBase64
        => _pmpHistoryCombo.Selection?.GlamourerString;

    private string _pcpPlayerNameOverride = string.Empty;
    private int? _pcpSelectedWorldIdOverride;
    private SnapshotChangedItemSet? _pmpChangedItems;
    private readonly Dictionary<string, bool> _pmpItemSelection = new(StringComparer.OrdinalIgnoreCase);
    private bool _pmpIsBuilding;
    private int _pmpBuildToken;
    private int _historyLoadVersion;
    private int _snapshotRefreshVersion;
    private bool _historyDeleteInProgress;
    private bool _isSnapshotLoadInProgress;
    private bool _pmpNeedsRebuild;
    private string? _pmpBuildError;
    private HistorySortMode _historySortMode = HistorySortMode.DateNewestFirst;
    private bool _isRenamingSnapshot;
    private bool _lastIsOpenState;
    private bool _openDeleteSnapshotPopup;
    private bool _openRenameActorPopup;
    private Snapshot? _selectedSnapshot;

    /// <summary> Selected as soon as the looks were read again. </summary>
    private string? _pathToSelect;

    internal Snapshot? SelectedSnapshot
        => _friendExport is { Copy: null } export ? export.Previous : _selectedSnapshot;

    /// <summary> Also while the look of a friend is open instead of it. </summary>
    private Snapshot? SelectedAlbumLook
        => _friendExport == null ? _selectedSnapshot : _friendExport.Previous;

    private SnapshotInfo? _selectedSnapshotInfo;

    /// <summary> Why the selected look could not be read. </summary>
    private string? _selectedSnapshotError;

    private Luna.IFileSystemData<Snapshot>[] _snapshotList = Array.Empty<Luna.IFileSystemData<Snapshot>>();

    internal IReadOnlyList<Luna.IFileSystemData<Snapshot>> Snapshots
        => _snapshotList;

    internal SnapshotPreviewCache PreviewCache
        => _previewCache;

    private string _tempHistoryEntryName = string.Empty;
    private string _tempSnapshotName = string.Empty;
    private string _tempSourceActorName = string.Empty;
    private int _tempSourceWorldId;
    private WorldSelector _pcpWorldSelector = new("##pcpWorld");
    private WorldSelector _renameSourceWorldSelector = new("##renameSourceWorld");

    public MainWindow(Dellow dellow, IActorService actorService, IActiveSnapshotManager activeSnapshotManager,
        IMcdfManager mcdfManager, IPcpManager pcpManager,
        IPmpExportManager pmpExportManager, ISnapshotChangedItemService snapshotChangedItemService,
        ISnapshotApplicationService snapshotApplicationService, ISnapshotFileService snapshotFileService,
        ISnapshotIndexService snapshotIndexService, IIpcManager ipcManager)
        : base(
            $"Dellow v{dellow.Version}###DellowAlbum",
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse
        )
    {
        Size = new Vector2(1320, 760);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(1000, 560),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        _dellow = dellow;
        _actorService = actorService;
        _activeSnapshotManager = activeSnapshotManager;
        _mcdfManager = mcdfManager;
        _pcpManager = pcpManager;
        _pmpExportManager = pmpExportManager;
        _snapshotChangedItemService = snapshotChangedItemService;
        _snapshotApplicationService = snapshotApplicationService;
        _snapshotFileService = snapshotFileService;
        _lateLookFiles = new LateLookFiles(snapshotFileService, OnLookCompleted);
        _snapshotIndexService = snapshotIndexService;
        _ipcManager = ipcManager;
        _snapshotCombo = new SnapshotCombo(() => _snapshotList, _previewCache);
        _snapshotCombo.SelectionChanged += OnSnapshotSelectionChanged;

        _mixOutfitCombo = new SnapshotCombo(() => _snapshotList, _previewCache);
        _mixOutfitCombo.SelectionChanged += (_, selection)
            => ReadRace(_mixOutfitCombo, selection, race => _mixOutfitRace = race);
        _mixCharacterCombo = new SnapshotCombo(() => _snapshotList, _previewCache);
        _mixCharacterCombo.SelectionChanged += (_, selection)
            => ReadRace(_mixCharacterCombo, selection, race => _mixCharacterRace = race);
        _raceWearerCombo = new SnapshotCombo(() => _snapshotList, _previewCache);
        _raceWearerCombo.SelectionChanged += (_, selection)
            => ReadRace(_raceWearerCombo, selection, race => _raceWearer = race, isUnreadable => _raceWearerIsUnreadable = isUnreadable);
        _raceVersionCombo = new HistoryEntryCombo<GlamourerHistoryEntry>(() => _raceHistory == null ? [] : _raceHistory.Entries);
        _raceVersionCombo.SelectionChanged += ReadRaceSource;

        _pcpGlamourerCombo = new HistoryEntryCombo<GlamourerHistoryEntry>(
            () => _glamourerHistory.Entries, "Use latest entry");
        _pcpCustomizeCombo = new HistoryEntryCombo<CustomizeHistoryEntry>(
            () => _customizeHistory.Entries, "Use the one of the design");

        _pmpHistoryCombo = new HistoryEntryCombo<GlamourerHistoryEntry>(() => _glamourerHistory.Entries);
        _pmpHistoryCombo.SelectionChanged += _ => _pmpNeedsRebuild = true;

        _pcpWorldSelector.EmptyName = "Use look's world";
        _pcpWorldSelector.DisplayCurrent = false;
        _renameSourceWorldSelector.EmptyName = "No world / clear";
        _renameSourceWorldSelector.DisplayCurrent = false;

        LoadSnapshots();

        Svc.Framework.Update += OnFrameworkUpdate;

        TitleBarButtons.Add(
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Cog,
                IconOffset = new Vector2(2, 1.5f),
                Click = _ => _dellow.DrawConfigUI(),
                ShowTooltip = () => ImGui.SetTooltip("Dellow Settings")
            }
        );
        TitleBarButtons.Add(
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.ThLarge,
                IconOffset = new Vector2(2, 1.5f),
                Click = _ => _dellow.ShortcutWindow.Toggle(),
                ShowTooltip = () => ImGui.SetTooltip("Shortcuts to other plugins")
            }
        );
        TitleBarButtons.Add(
            new TitleBarButton
            {
                Icon = FontAwesomeIcon.Eye,
                IconOffset = new Vector2(2, 1.5f),
                Click = _ => _dellow.VisibilityWindow.Toggle(),
                ShowTooltip = () => ImGui.SetTooltip("Hide or highlight other players")
            }
        );

        _dellow.SnapshotsUpdated += OnSnapshotsChanged;
        _dellow.GPoseService.GPoseExited += ClearActorSelection;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        CancelModSearch();
        _lateLookFiles.Dispose();
        _pmpCategoryIcons.Dispose();
        _previewCache.Dispose();
        _photoViewPreview?.Dispose();
        _cardPicture?.Dispose();
        _dellow.GPoseService.GPoseExited -= ClearActorSelection;
        _dellow.SnapshotsUpdated -= OnSnapshotsChanged;
    }

    public override void Update()
    {
        if (_lastIsOpenState != IsOpen)
        {
            _lastIsOpenState = IsOpen;
            _ipcManager.SetUiOpen(IsOpen);
            if (IsOpen)
            {
                _actorCacheDirty = true;
                _actorFilterDirty = true;
                _selectedActorStateDirty = true;
                _nextActorCacheRefreshTick = 0;
                _nextSelectedActorRefreshTick = 0;
            }
        }

        base.Update();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        _photoViewPreview?.Update();
        if (!IsOpen)
            return;

        RefreshSelectableActorsCacheIfNeeded();
        SelectOwnActorIfNeeded();
        RebuildFilteredActorRowsIfNeeded();
        UpdateSelectedActorStateIfNeeded();
    }

    public override void OnClose()
        => _dellow.ModelViewerWindow.LeavePage();

    public override void Draw()
    {
        HandlePopups();
        DrawNavigation();
        LeaveFriendExport();
        if (_page != AlbumPage.Race)
            _friendRaceLooks = [];
        DrawFriendCopyBar();

        var bottomBarHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.Y;
        var height = ImGui.GetContentRegionAvail().Y - bottomBarHeight;
        AlbumUi.DrawSinglePage(new Vector2(PeoplePanelWidth * ImGuiHelpers.GlobalScale, height), DrawPeoplePanel, "People");
        ImGui.SameLine();
        var bookSize = new Vector2(ImGui.GetContentRegionAvail().X, height);
        switch (_page)
        {
            case AlbumPage.Album:
                AlbumUi.DrawBook(bookSize, DrawAlbumPage, DrawLookPage);
                break;
            case AlbumPage.Mix:
                DrawMixPages(bookSize);
                break;
            case AlbumPage.Race:
                PrepareRacePages();
                AlbumUi.DrawBook(bookSize, DrawRacePage, DrawRaceResultPage);
                break;
            case AlbumPage.Viewer:
                DrawViewerPages(bookSize);
                break;
            case AlbumPage.Scenes:
                AlbumUi.DrawSinglePage(bookSize, DrawScenesPage);
                break;
            case AlbumPage.Friends:
                AlbumUi.DrawBook(bookSize, DrawFriendsPage, DrawFriendLookPage);
                break;
            case AlbumPage.Weather:
                AlbumUi.DrawSinglePage(bookSize, DrawWeatherPage);
                break;
            case AlbumPage.Export:
                AlbumUi.DrawBook(bookSize, DrawModPackPage, DrawCharacterExportPage);
                break;
        }

        DrawLargePhoto();
        MainWindowBottomBar.Draw(_dellow, _activeSnapshotManager, GetWearingText(), GetWayToShowWorn(), GetWayBack(), GetWayToKeep());
    }
}
