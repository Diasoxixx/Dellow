namespace Dellow.Services.SyncedLooks;

/// <summary>
/// Decides what to do for one person: when their look is read and written down, when its files are looked for, and when it can
/// get a picture. Can be used from any thread. Times are in milliseconds.
/// </summary>
internal sealed class SyncedLookWatch
{
    // People try on several things in a row. What they only had on for a moment is forgotten again.
    internal const long MinimumWornMs = 8_000;
    // Someone who is drawn again is gone for a moment.
    internal const long MinimumAwayMs = 3_000;
    // Some sync plugins do not tell whether something changed, so that the whole look has to be read to find out.
    internal const long ReadAgainMs = 2_000;
    // While a look is loading, its files come one after the other.
    internal const long SearchAgainMs = 2_000;
    // Files that did not come for so long are not looked for all the time.
    internal const long LongestPauseMs = 600_000;
    // Asking the sync plugins for a lot of files takes a moment.
    internal const long AskAgainMs = 15_000;
    // What does not come in this time does not come at all, and the look gets its picture without it.
    internal const long NothingComesMs = 60_000;
    // The character is drawn again after it got other clothes.
    internal const long DrawingMs = 1_500;
    internal const long CheckClothesMs = 250;
    internal const long LongestClothesPauseMs = 8_000;
    private const int EarlierLooksToKeep = 4;

    private readonly object _lock = new();
    private readonly List<SyncedLook> _earlier = [];
    private long _lastSeen;
    private long _noLookSince;
    private object? _version;
    private long _readAt;
    private bool _hadNothingNew;
    private bool _isReading;
    private WornLook? _worn;

    /// <summary> The person is near. </summary>
    /// <param name="hasLook"> Whether the sync plugin has a look for them. </param>
    /// <returns> For how long there was no look. </returns>
    public long SetSeen(bool hasLook, long now)
    {
        lock (_lock)
        {
            if (hasLook || _lastSeen == 0 || now - _lastSeen >= MinimumAwayMs)
                _noLookSince = now;
            _lastSeen = now;
            return now - _noLookSince;
        }
    }

    /// <summary> Whether the look has to be read now. Then <see cref="FinishReading"/> has to be called afterwards. </summary>
    /// <param name="version"> Another object when the look has changed. </param>
    public bool TryStartReading(object version, long now)
    {
        lock (_lock)
        {
            if (_isReading)
                return false;

            var isDue = _worn is { } worn && now - _readAt >= ReadAgainMs && now - worn.SavedAt >= LongestPauseMs;
            if (!isDue && (ReferenceEquals(version, _version) || (_hadNothingNew && now - _readAt < ReadAgainMs)))
                return false;

            (_isReading, _version, _readAt) = (true, version, now);
            return true;
        }
    }

    /// <param name="isRead"> False if it has to be tried again. </param>
    public void FinishReading(bool isRead)
    {
        lock (_lock)
        {
            _isReading = false;
            if (isRead)
                return;

            _version = null;
            _hadNothingNew = true;
        }
    }

    /// <summary> Whether a look that was read has to be written down. </summary>
    /// <param name="id"> The same for as long as the same is worn. </param>
    /// <param name="content"> Changes with everything that is known about the look. </param>
    public bool ShouldSave(string id, string content, long now)
    {
        lock (_lock)
        {
            var isNew = _worn is not { } worn || worn.Id != id || worn.Content != content;
            _hadNothingNew = !isNew;
            return isNew || now - _worn!.SavedAt >= LongestPauseMs;
        }
    }

    /// <summary> A look was written down. </summary>
    /// <returns> The folder of the last look if it was only tried on, or null. </returns>
    public string? SetSaved(string id, string content, SavedSyncedLook saved, SyncedLook look, long now)
    {
        lock (_lock)
        {
            string? triedOn = null;
            if (_worn is { } last && last.Id != id)
            {
                if (last.IsNew && now - last.Since < MinimumWornMs)
                    triedOn = last.Folder;
                _earlier.Insert(0, last.Look);
                if (_earlier.Count > EarlierLooksToKeep)
                    _earlier.RemoveAt(EarlierLooksToKeep);
                _worn = null;
            }

            _worn ??= new WornLook(id, saved.Entry.Folder, saved.IsNew, now);
            // Emotes can add files, but the clothes are still the same.
            _worn.Look = look.WithFiles(saved.Look.Places, saved.Look.Substitutes);
            _worn.SavedAt = now;
            _worn.NextSearch = now;
            if (_worn.Content != content)
                (_worn.Content, _worn.Pause, _worn.AskedAt) = (content, SearchAgainMs, null);
            return triedOn;
        }
    }

    /// <summary> What to look for now, or null. Then <see cref="FinishSearch"/> has to be called afterwards. </summary>
    public SyncedLookSearch? TryStartSearch(long now)
    {
        lock (_lock)
            return _worn is { IsSearching: false } worn && now >= worn.NextSearch ? StartSearch(worn, false, now) : null;
    }

    private SyncedLookSearch StartSearch(WornLook worn, bool isLast, long now)
    {
        var asks = isLast || worn.AskedAt is not { } asked || now - asked >= AskAgainMs;
        if (asks)
            worn.AskedAt = now;
        worn.IsSearching = true;
        return new SyncedLookSearch(worn, worn.Look, worn.Folder, _earlier.ToArray(), asks,
            isLast && worn.IsNew && now - worn.Since < MinimumWornMs + MinimumAwayMs);
    }

    /// <param name="result"> With all files that were found, or null if that did not work. </param>
    public void FinishSearch(SyncedLookSearch search, SyncedLook? result, long now)
    {
        lock (_lock)
        {
            var worn = search.Worn;
            worn.IsSearching = false;
            // More was sent in the meantime, and that is looked for next.
            if (!ReferenceEquals(worn.Look, search.Look))
                return;

            var found = result?.Places.Count ?? 0;
            if (result != null)
                worn.Look = result;
            if (found > worn.FoundCount)
                (worn.Pause, worn.FoundAt) = (SearchAgainMs, now);
            else
                worn.Pause = Math.Min(worn.Pause * 2, LongestPauseMs);
            worn.FoundCount = found;

            var look = worn.Look;
            var isComplete = look.Files.Values.All(look.Places.ContainsKey);
            worn.NextSearch = isComplete ? long.MaxValue : now + worn.Pause;
            if (look.Files.All(file => !SyncedLook.IsWorn(file.Key) || look.Places.ContainsKey(file.Value))
                || now - worn.FoundAt >= NothingComesMs)
                worn.VisibleSince ??= now;
            else
                worn.VisibleSince = null;
        }
    }

    /// <summary> The look that needs a picture, or null as long as its files are not there. </summary>
    /// <param name="isDrawn"> Whether the character can be seen now. </param>
    /// <param name="checksClothes"> Whether to find out now if the look is on the character, see <see cref="SetOn"/>. </param>
    public string? GetPictureFolder(bool isDrawn, long now, out SyncedLook? checksClothes)
    {
        checksClothes = null;
        lock (_lock)
        {
            // It is not known yet whether a look that is just being read is another one.
            if (_worn is not { HasPicture: false, VisibleSince: { } visible } worn || _isReading)
                return null;

            if (!isDrawn)
            {
                worn.OnSince = null;
                return null;
            }

            if (worn.OnSince == null && now >= worn.NextClothesCheck)
            {
                worn.NextClothesCheck = now + worn.ClothesPause;
                worn.ClothesPause = Math.Min(worn.ClothesPause * 2, LongestClothesPauseMs);
                checksClothes = worn.Look;
            }

            // The sync plugin knows a new look before the character has it on. Without mods, only time can tell.
            return now >= worn.NextPicture && (now - worn.OnSince >= DrawingMs || now - visible >= MinimumWornMs) ? worn.Folder : null;
        }
    }

    /// <summary> The clothes of a look are on the character. </summary>
    public void SetOn(SyncedLook look, long now)
    {
        lock (_lock)
            if (_worn is { } worn && ReferenceEquals(worn.Look, look))
                worn.OnSince ??= now;
    }

    /// <param name="isThere"> False if one is being taken, which does not always work. </param>
    public void SetPicture(string folder, bool isThere, long now)
    {
        lock (_lock)
            if (_worn is { } worn && worn.Folder == folder)
                (worn.HasPicture, worn.NextPicture) = (isThere, now + ReadAgainMs);
    }

    /// <summary> The person was not near for a while. What they had on last stays, however short that was. </summary>
    /// <param name="last"> A last search for files that are still missing, or null. </param>
    public bool TryLeave(long now, out SyncedLookSearch? last)
    {
        last = null;
        lock (_lock)
        {
            // The last thing that they had on may just be read.
            if (now - _lastSeen < MinimumAwayMs || _isReading || _worn is { IsSearching: true })
                return false;

            if (_worn is { } worn)
            {
                if (worn.NextSearch != long.MaxValue)
                    last = StartSearch(worn, true, now);
                _earlier.Insert(0, worn.Look);
                if (_earlier.Count > EarlierLooksToKeep)
                    _earlier.RemoveAt(EarlierLooksToKeep);
            }

            // Written down again when they come back, for the date.
            (_worn, _version, _hadNothingNew) = (null, null, false);
            return true;
        }
    }

    /// <summary> What someone has on, for as long as it is the same. </summary>
    internal sealed class WornLook(string id, string folder, bool isNew, long since)
    {
        public string Id { get; } = id;
        public string Folder { get; } = folder;
        public bool IsNew { get; } = isNew;
        public long Since { get; } = since;
        public string Content { get; set; } = string.Empty;
        public SyncedLook Look { get; set; } = new();
        public long SavedAt { get; set; }
        public bool IsSearching { get; set; }
        public long NextSearch { get; set; }
        public long Pause { get; set; }
        public long? AskedAt { get; set; }
        public int FoundCount { get; set; }
        public long FoundAt { get; set; } = since;
        public long? VisibleSince { get; set; }
        public long? OnSince { get; set; }
        public long NextClothesCheck { get; set; }
        public long ClothesPause { get; set; } = CheckClothesMs;
        public long NextPicture { get; set; }
        public bool HasPicture { get; set; }
    }
}

/// <summary> A search for the files of a look. </summary>
/// <param name="Earlier"> What the same person wore before. </param>
/// <param name="AsksPlugins"> Also asks the sync plugins again for files that they did not have. </param>
/// <param name="NeedsFiles"> The person came by so shortly that the look is only worth keeping if there is something of it. </param>
internal sealed record SyncedLookSearch(SyncedLookWatch.WornLook Worn, SyncedLook Look, string Folder, IReadOnlyList<SyncedLook> Earlier,
    bool AsksPlugins, bool NeedsFiles);
