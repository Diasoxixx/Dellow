using Dalamud.Game.ClientState.Keys;
using ECommons.Configuration;

namespace Dellow;

public class Configuration
{
    public string WorkingDirectory { get; set; } = string.Empty;
    public bool DisableAutomaticRevert { get; set; }
    public bool AllowOutsideGpose { get; set; }
    public bool UseLiveSnapshotData { get; set; }
    public bool UsePenumbraIpcResourcePaths { get; set; }
    public bool IncludeVisibleTempCollectionActors { get; set; }
    public bool DeleteUniqueFilesWithGlamourerHistoryEntry { get; set; }
    /// <summary> Whether looks of the album get photos without a click. </summary>
    public bool TakePictureWhenSaving { get; set; } = true;
    /// <summary> The same for looks of friends. Null if only one setting for both was ever chosen. </summary>
    public bool? TakePictureOfFriends { get; set; }
    public bool ReplacePictureWhenSaving { get; set; }
    public bool TakesPicturesOfFriends()
        => TakePictureOfFriends ?? TakePictureWhenSaving;

    public bool TakesSidesOfAlbum()
        => TakePictureWhenSaving && Photo.AddsSidesToAlbum;

    /// <summary> Whether what the own character wears is saved without a click. </summary>
    public bool SaveOwnLooks { get; set; }
    public bool RebuildTogglesInPmp { get; set; } = true;
    public bool UseInstalledModsInPmp { get; set; } = true;
    /// <summary> Off at first, since mods with other versions of the gear look as if they had gear that nobody chose. </summary>
    public bool AddOtherSavesToPmp { get; set; }
    public bool ShowHiddenPartsInPmp { get; set; }
    public bool SplitPiecesInPmp { get; set; }
    public bool AutomaticBackups { get; set; }
    public int AutomaticBackupCopies { get; set; } = 3;
    public string AutomaticBackupDirectory { get; set; } = string.Empty;
    /// <summary> Whether Dellow writes down which files synced players wear. </summary>
    public bool RememberSyncedLooks { get; set; }
    /// <summary> The names with home worlds of the people whose looks are not written down. </summary>
    public HashSet<string> SyncedPeopleToSkip
    {
        get;
        set => field = new HashSet<string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary> Whether looks of friends are forgotten when their files do not come. </summary>
    public bool ForgetIncompleteSyncedLooks { get; set; }
    public DateTime ForgetIncompleteSyncedLooksSinceUtc { get; set; }
    public int ForgetIncompleteSyncedLooksMinutes { get; set; } = 60;
    /// <summary> From how many missing files on a look is forgotten. Only files that can be seen count. </summary>
    public int ForgetIncompleteSyncedLooksFiles { get; set; } = 5;
    /// <summary> Whether each look of a friend has a photo of its own on the Friends page, instead of one for each friend. </summary>
    public bool SeparatesFriendLooks { get; set; }
    /// <summary> Whether the windows of Dellow are still there while the user hides the interface of the game. </summary>
    public bool StaysWhenGameUiIsHidden { get; set; } = true;
    /// <summary> Which notifications of Dellow are shown. </summary>
    public NotificationLevel Notifications { get; set; }
    /// <summary> The looks of friends with a heart, by the name of the person and of the folder of the look. </summary>
    public HashSet<string> FavoriteSyncedLooks
    {
        get;
        set => field = new HashSet<string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary> The names that the user gave to looks of friends, by the same key. </summary>
    public Dictionary<string, string> SyncedLookNames
    {
        get;
        set => field = new Dictionary<string, string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary> Where the sync plugins keep their files, if they do not tell it themselves. </summary>
    public List<string> SyncFolders { get; set; } = [];
    public SnapshotSortMode SnapshotSortMode { get; set; } = SnapshotSortMode.NameAscending;
    /// <summary> The names of the snapshots with a heart. </summary>
    public HashSet<string> FavoriteSnapshots
    {
        get;
        // The set that is read from the file would not find a name with other capital letters, unlike Windows.
        set => field = new HashSet<string>(value ?? [], StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);
    public List<GroupScene> GroupScenes { get; set; } = new();
    /// <summary> The names of the looks that the own characters put on with a job or at a place, see <see cref="Services.JobLookNames"/>
    /// and <see cref="Services.LookPlaces"/>. </summary>
    public Dictionary<string, string> JobLooks { get; set; } = [];
    /// <summary> Whether the looks for jobs and places are not put on for now. </summary>
    public bool PausesJobLooks { get; set; }
    /// <summary> After how many minutes another look of the same job or place is put on, or zero to keep the first one. </summary>
    public int JobLookMinutes { get; set; }
    /// <summary> The dyes that the user keeps for other looks. </summary>
    public List<Services.LookTools.ColorSet> ColorSets { get; set => field = value ?? []; } = [];
    /// <summary> Outfits of the Mix page that the user did not save as looks. </summary>
    public List<Services.OutfitLab.KeptOutfit> KeptOutfits { get; set => field = value ?? []; } = [];
    /// <summary> The colors of the last look card. </summary>
    public Services.LookCards.LookCardStyle LookCardStyle { get; set; }
    public bool SpawnMissingSceneActors { get; set; } = true;
    public bool SpreadOutSceneActors { get; set; } = true;
    /// <summary> Whether actors go to where they stood when the scene was saved. </summary>
    public bool RestoreScenePlaces { get; set; } = true;
    public RaceConversionSettings RaceConversion { get; set; } = new();
    public ViewerBackgroundSettings ViewerBackground { get; set; } = new();
    public Services.ModelViewer.PhotoPreferences Photo { get; set; } = new();
    /// <summary> Whether other players are hidden, apart from those in <see cref="Crowd"/>. </summary>
    public bool HidesCrowd { get; set; }
    public Services.World.CrowdSettings Crowd { get; set => field = value ?? new Services.World.CrowdSettings(); } = new();
    /// <summary> Whether there is a list of who targeted the own character. The list itself is not saved. </summary>
    public bool RemembersTargeters { get; set; } = true;
    /// <summary> Whether there is a list of the emotes that others used on the own character. It is not saved, either. </summary>
    public bool RemembersEmotes { get; set; } = true;
    /// <summary> The effect around people who target the own character. </summary>
    public Services.Glow.GlowSettings TargeterGlow { get; set => field = value ?? new Services.Glow.GlowSettings(); } = new();
    public WorldWeatherSettings WorldWeather { get; set => field = value ?? new WorldWeatherSettings(); } = new();
    /// <summary> Whether a hint for a board game only tells the piece at first, and the whole move after a click. </summary>
    public bool BoardHintsOnlyShowPiece { get; set; }
    /// <summary> Whether hints for board games are also drawn on the board of the other plugin. </summary>
    public bool BoardHintsShowOnBoard { get; set; } = true;
    /// <summary> Whether hints for chess are drawn like a coach does it, with arrows for the reasons and for what comes next. </summary>
    public bool BoardHintsCoach { get; set; }
    /// <summary> Whether the summary opens when a game of chess or checkers is over. </summary>
    public bool BoardSummaryOpensAlone { get; set; } = true;
    /// <summary> Whether a panel next to the hints for chess explains the move. </summary>
    public bool BoardHintsPanel { get; set; }
    /// <summary> Whether the best move of the other player is shown while it is their turn. </summary>
    public bool BoardHintsShowOther { get; set; }
    /// <summary> Whether there are hints for games of chess that others play nearby, while the user does not play. </summary>
    public bool BoardHintsWatchOthers { get; set; }
    /// <summary> Whether the help for a game opens when the user sits down to it, and closes when they leave. </summary>
    public bool GameHelperOpensAlone { get; set; }
    /// <summary> Whether hints for chess come from Stockfish once it was downloaded. </summary>
    public bool BoardHintsUseStockfish { get; set; } = true;
    /// <summary> Whether hints for chess play for a draw once the game is lost, for example with a stalemate. </summary>
    public bool BoardHintsGoForDraw { get; set; } = true;
    /// <summary> How the hints for chess with Stockfish and for checkers play. </summary>
    public Services.BoardGames.PlayStyle BoardPlayStyle { get; set => field = Enum.IsDefined(value) ? value : default; }
    /// <summary> Only the developer has the right one, see <see cref="Services.BoardGames.DeveloperKey"/>. </summary>
    public string DeveloperKey { get; set => field = value ?? string.Empty; } = string.Empty;
    /// <summary> How long a hint for a board game may take, in seconds. </summary>
    public float BoardHintSeconds { get; set => field = float.IsFinite(value) ? Math.Clamp(value, 0.5f, 60f) : 1.5f; } = 1.5f;
    /// <summary> Whether the card helper marks the button to press on the screen. </summary>
    public bool CardHelperMarksButtons { get; set; } = true;
    /// <summary> Whether the card helper lists every move with what it wins on average. </summary>
    public bool CardHelperShowsNumbers { get; set; }
    /// <summary> Whether the pool helper draws on the table where the balls will roll. </summary>
    public bool PoolHelperShowsLines { get; set; } = true;
    /// <summary> Whether it also draws the ways that do not matter for the aim. </summary>
    public bool PoolHelperShowsAllLines { get; set; }
    /// <summary> Whether the user aims and hits, so that the pool helper looks for easy shots. </summary>
    public bool PoolHelperIsForHand { get; set; }
    /// <summary> Whether the pool helper looks for shots with spin that put in several balls at a time. </summary>
    public bool PoolHelperWantsTricks { get; set; } = true;
    /// <summary> Takes the shot at the pool table. <see cref="VirtualKey.NO_KEY"/> for none. </summary>
    public VirtualKey PoolHelperKey { get; set; } = VirtualKey.G;
    /// <summary> Whether the pool helper turns the aim of the user to the exact direction. </summary>
    public bool PoolHelperCorrectsAim { get; set; } = true;
    public ShortcutSettings Shortcuts { get; set => field = value ?? new ShortcutSettings(); } = new();
    /// <summary> Whether exported mods are installed in Penumbra right away, instead of being saved as files. </summary>
    public bool ExportsIntoPenumbra { get; set; }
    /// <summary> Where mods go that are saved without asking for a place. Empty until a folder is chosen. </summary>
    public string ModFolder { get; set => field = value ?? string.Empty; } = string.Empty;
    /// <summary> The kinds of parts that are folded up where parts of a look are chosen for a mod. </summary>
    public HashSet<string> FoldedPartGroups { get; set => field = value ?? []; } = [];
    public UI.FileDialogPreferences FileDialogs { get; set; } = new();
    /// <summary> Only turned off after the game went down while it read a pose for the viewer. </summary>
    public bool ViewerStartsWithAnimation { get; set; } = true;
    /// <summary> Whether the viewer shows what appears around the character in some emotes. </summary>
    public bool ViewerShowsEffects { get; set; } = true;
    public bool ViewerListsOnlyModdedPoses { get; set; }
    public bool ViewerListsOnlyPosesAndEmotes { get; set; }
    /// <summary> Only read, for the first start after an update. A <see cref="Services.ModelViewer.CrashNote"/> says it now. </summary>
    public bool ViewerIsReadingPose { get; set; }
    /// <summary> Whether the game itself draws the character in the viewer, where that works. </summary>
    public bool ViewerUsesGameGraphics { get; set; } = true;
    /// <summary> Whether anti-aliasing and depth of field of the game are off while it draws in the viewer. </summary>
    public bool ViewerTurnsOffSmoothing { get; set; } = true;
    /// <summary> What these settings of the game were before, by name. Empty when they are not changed. </summary>
    public Dictionary<string, uint> ChangedGameSettings { get; set; } = [];
    /// <summary> Only read, for the first start after an update. A <see cref="Services.ModelViewer.CrashNote"/> says it now. </summary>
    public bool ViewerIsStartingGameGraphics { get; set; }
    /// <summary> Set after that happened, until game graphics are turned on again. </summary>
    public bool ViewerGameGraphicsFailed { get; set; }

    /// <summary> Like <see cref="IsValid"/>, for what is drawn in every frame. It does not wait for the disk, so it can be a few seconds old. </summary>
    [JsonIgnore]
    public bool HasLookFolder
        => !string.IsNullOrEmpty(WorkingDirectory) && KnownFolders.Exists(WorkingDirectory);

    /// <summary> Whether the folder of the looks is there right now. </summary>
    public bool IsValid()
    {
        return !string.IsNullOrEmpty(WorkingDirectory) && Directory.Exists(WorkingDirectory);
    }

    // Long enough that dragging a slider writes the file only once.
    private const long SaveDelayMs = 500;
    private const long LongestSaveDelayMs = 3000;
    private readonly object _saveLock = new();
    // When something was changed that is not in the file yet, or zero.
    private long _firstChange;
    private long _lastChange;

    /// <summary> Writes the settings a moment later, together with other changes. Can be called from any thread. </summary>
    public void Save()
    {
        lock (_saveLock)
        {
            _lastChange = Environment.TickCount64;
            if (_firstChange == 0)
                _firstChange = _lastChange;
        }
    }

    /// <summary> For what has to be in the file before the game could close. Only for the main thread. </summary>
    public void SaveNow()
    {
        lock (_saveLock)
            _firstChange = 0;
        EzConfig.Save();
    }

    /// <summary> Called every frame, and with <paramref name="isClosing"/> when nothing comes after it. </summary>
    internal void SaveIfDue(bool isClosing = false)
    {
        lock (_saveLock)
        {
            var now = Environment.TickCount64;
            if (_firstChange == 0 || (!isClosing && now - _lastChange < SaveDelayMs && now - _firstChange < LongestSaveDelayMs))
                return;
        }

        try
        {
            SaveNow();
        }
        catch (Exception ex)
        {
            PluginLog.Error($"The settings could not be saved: {ex}");
        }
    }
}
