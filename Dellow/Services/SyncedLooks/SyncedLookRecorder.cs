using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System.Diagnostics;
using System.Threading;
using Dellow.Common;
using Dellow.Integrations;
using Dellow.Services.SnapshotManager;
using ECommons.ExcelServices;
using ECommons.GameFunctions;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.Services.SyncedLooks;

/// <summary> Writes down which files synced players wear while they are near. Copies none of them. </summary>
internal sealed class SyncedLookRecorder : IDisposable
{
    // Someone can walk by quickly. The checks take at most a hundredth of the time, so that the game does not stutter.
    private const long ShortestCheckIntervalMs = 250;
    private const long LongestCheckIntervalMs = 2_000;
    private const int IntervalPerDuration = 100;
    // Some sync plugins have to be searched for each person, and that takes longer.
    private const long SlowCheckIntervalMs = 2_000;
    // It takes a moment until the look of someone who just came arrives.
    private const long UnreadableMs = 10_000;
    private const int SearchesAtOnce = 2;
    // People that are further away are too small in a picture.
    private const float PictureDistance = 12f;
    private const int PictureSize = 512;

    private readonly Dellow _dellow;
    private readonly SyncedLookStore _store;
    private readonly SyncedFileFinder _finder;
    private readonly MareSnapshotDataBuilder _builder;
    private readonly Dictionary<string, SyncedLookWatch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private long _nextCheck;
    private readonly Dictionary<string, long> _slowChecks = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _searches = new(SearchesAtOnce);
    private bool _isPrepared;

    public SyncedLookRecorder(Dellow dellow, SyncedLookStore store, SyncedFileFinder finder)
    {
        _dellow = dellow;
        _store = store;
        _finder = finder;
        _builder = new MareSnapshotDataBuilder(dellow.IpcManager);
        Svc.Framework.Update += OnUpdate;
    }

    /// <summary> Someone who is synced, but whose look the sync plugin does not tell. </summary>
    public string? Unreadable { get; private set; }

    public void Dispose()
        => Svc.Framework.Update -= OnUpdate;

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < _nextCheck)
            return;

        _nextCheck = now + ShortestCheckIntervalMs;
        if (!_dellow.Configuration.RememberSyncedLooks)
        {
            _watches.Clear();
            _slowChecks.Clear();
            Unreadable = null;
            return;
        }

        if (!Player.Available || PluginUtil.IsInGpose() || Svc.Condition[ConditionFlag.BetweenAreas]
            || Svc.Condition[ConditionFlag.BetweenAreas51] || Svc.Condition[ConditionFlag.LoggingOut])
            return;

        if (!_isPrepared)
        {
            _isPrepared = true;
            _dellow.ExecuteBackgroundTask(() =>
            {
                _finder.Prepare();
                return Task.CompletedTask;
            });
        }

        var start = Stopwatch.GetTimestamp();
        try
        {
            CheckEveryone(now);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not check what synced players wear: {ex}");
        }

        var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _nextCheck = now + Math.Clamp((long)(duration * IntervalPerDuration), ShortestCheckIntervalMs, LongestCheckIntervalMs);
    }

    private void CheckEveryone(long now)
    {
        var ownAddress = Player.Object?.Address ?? nint.Zero;
        var synced = _dellow.IpcManager.GetMarePairedAddresses();
        // They count as soon as the sync plugin has them, even if they are not drawn yet.
        var people = Svc.Objects.OfType<IPlayerCharacter>()
            // The characters in the windows of the game are copies.
            .Where(person => person.ObjectIndex < ObjectIndex.CutsceneStart.Index && person.Address != ownAddress
                             && synced.Contains(person.Address) && person.IsValid())
            .Select(person => (Person: person, Name: GetFullName(person)))
            .Where(item => !_dellow.Configuration.SyncedPeopleToSkip.Contains(item.Name))
            .ToArray();
        string? unreadable = null;
        var checksClothes = true;
        foreach (var (person, fullName) in people)
        {
            if (!_watches.TryGetValue(fullName, out var watch))
                _watches[fullName] = watch = new SyncedLookWatch();
            if (!_dellow.IpcManager.TryGetShownLook(person, out var shown))
                shown = GetLookSlowly(person, fullName, now);
            if (watch.SetSeen(shown != null, now) >= UnreadableMs)
                unreadable = fullName;
            if (shown != null && watch.TryStartReading(shown.Version, now))
                Remember(watch, shown, person);
            if (watch.TryStartSearch(now) is { } search)
                Search(watch, search, person.EntityId);
            if (_dellow.Configuration.TakePictureWhenSaving)
                CheckPicture(watch, person, now, ref checksClothes);
        }

        Unreadable = unreadable;
        foreach (var (name, watch) in _watches.ToArray())
        {
            if (!watch.TryLeave(now, out var last))
                continue;

            _slowChecks.Remove(name);
            if (last != null)
                Search(watch, last, null);
        }
    }

    /// <summary> For sync plugins that do not tell which character belongs to whom. </summary>
    private ShownLook? GetLookSlowly(IPlayerCharacter person, string fullName, long now)
    {
        if (_slowChecks.TryGetValue(fullName, out var next) && now < next)
            return null;

        _slowChecks[fullName] = now + SlowCheckIntervalMs;
        return _dellow.IpcManager.GetCharacterDataFromMare(person) is { } data ? new ShownLook(data, () => data) : null;
    }

    /// <summary> Writes the look down right away. Its files are looked for later, because the person can be gone by then. </summary>
    private void Remember(SyncedLookWatch watch, ShownLook shown, IPlayerCharacter person)
    {
        var name = person.Name.TextValue;
        var worldId = (int)person.HomeWorld.RowId;
        _dellow.ExecuteBackgroundTask(() =>
        {
            var isRead = false;
            try
            {
                isRead = TryRemember(watch, shown, name, worldId);
            }
            finally
            {
                watch.FinishReading(isRead);
            }

            return Task.CompletedTask;
        });
    }

    private bool TryRemember(SyncedLookWatch watch, ShownLook shown, string name, int worldId)
    {
        if (shown.Read() is not { } data)
            return false;

        var read = _builder.Build(data, name);
        // The sync plugin has nothing yet, or sends no look.
        if (string.IsNullOrEmpty(read.Glamourer))
            return true;

        var look = new SyncedLook
        {
            Person = name,
            WorldId = worldId > 0 ? worldId : null,
            WorldName = GetWorldName(worldId),
            FirstSeenUtc = DateTime.UtcNow,
            Glamourer = read.Glamourer,
            Customize = read.Customize,
            Manipulation = read.Manipulation,
            Files = new Dictionary<string, string>(read.FileReplacements, StringComparer.OrdinalIgnoreCase),
            Swaps = new Dictionary<string, string>(read.FileSwaps, StringComparer.OrdinalIgnoreCase)
        };
        var (id, content) = (look.GetId(), look.GetContentId());
        if (!watch.ShouldSave(id, content, Environment.TickCount64))
            return true;

        var saved = _store.Save(look);
        if (watch.SetSaved(id, content, saved, look, Environment.TickCount64) is { } triedOn)
            _store.Delete(triedOn);
        PluginLog.Debug($"Remembered a look of {saved.Entry.FullName}.");
        return true;
    }

    /// <param name="entityId"> Null if the person is gone. </param>
    private void Search(SyncedLookWatch watch, SyncedLookSearch search, uint? entityId)
        => _dellow.ExecuteBackgroundTask(async () =>
        {
            await _searches.WaitAsync().ConfigureAwait(false);
            SyncedLook? result = null;
            try
            {
                result = await SearchAsync(search, entityId).ConfigureAwait(false);
            }
            finally
            {
                _searches.Release();
                watch.FinishSearch(search, result, Environment.TickCount64);
            }
        });

    private async Task<SyncedLook> SearchAsync(SyncedLookSearch search, uint? entityId)
    {
        var files = _finder.Find(search.Look, false, search.AsksPlugins);
        var look = search.Look.WithFiles(new Dictionary<string, string>(), search.Look.Substitutes);
        look.AddFiles(files);
        if (entityId is { } id && look.Files.Any(file => !look.Places.ContainsKey(file.Value)))
        {
            var worn = await Svc.Framework.RunOnFrameworkThread(() => GetWornFiles(id)).ConfigureAwait(false);
            var copies = SyncedSubstitutes.Find(look, worn, search.Earlier);
            look.AddFiles(copies);
            foreach (var (hash, file) in copies)
                files[hash] = file;
        }

        if (search.NeedsFiles && files.Count == 0 && look.Files.Keys.Any(SyncedLook.IsWorn))
            _store.Delete(search.Folder);
        else
            _store.SaveFiles(search.Folder, files, entityId != null);
        PluginLog.Debug($"Looked for the files of a look of {look.FullName}: {files.Count} are there.");
        return look;
    }

    /// <param name="checksClothes"> Set to false once that was done for someone, because it takes a moment. </param>
    private void CheckPicture(SyncedLookWatch watch, IPlayerCharacter person, long now, ref bool checksClothes)
    {
        var isDrawn = person.IsCharacterVisible();
        if (isDrawn && (!checksClothes || Player.Object is not { } self
                                       || Vector3.Distance(person.Position, self.Position) > PictureDistance))
            return;

        var folder = watch.GetPictureFolder(isDrawn, now, out var look);
        if (look != null)
        {
            checksClothes = false;
            if (SyncedSubstitutes.IsSurelyWearing(look, GetWornFiles(person.EntityId)))
                watch.SetOn(look, now);
        }

        if (folder == null)
            return;

        var isThere = File.Exists(SnapshotPaths.From(folder).PreviewFile);
        watch.SetPicture(folder, isThere, now);
        var entityId = person.EntityId;
        if (!isThere && Directory.Exists(folder))
            _dellow.QueueAction(() => TakePicture(folder, entityId));
    }

    /// <summary> What the sync plugin put on someone. Empty if they left. </summary>
    private Dictionary<string, string> GetWornFiles(uint entityId)
        => FindPerson(entityId) is { } person && _dellow.IpcManager.PenumbraHasTemporaryCollection(person.ObjectIndex)
            ? new Dictionary<string, string>(_dellow.IpcManager.PenumbraGetCollectionResolvedFiles(person.ObjectIndex),
                StringComparer.OrdinalIgnoreCase)
            : [];

    private static IPlayerCharacter? FindPerson(uint entityId)
        => Svc.Objects.OfType<IPlayerCharacter>()
            .FirstOrDefault(other => other.ObjectIndex < ObjectIndex.CutsceneStart.Index && other.EntityId == entityId);

    private void TakePicture(string folder, uint entityId)
    {
        // Someone else can have their place by now.
        if (Player.Object is not { } self || PluginUtil.IsInGpose()
            || FindPerson(entityId) is not { } person
            || Vector3.Distance(person.Position, self.Position) > PictureDistance
            || SnapshotPreviewService.TryCaptureCharacter(person) is not { } picture)
            return;

        _dellow.ExecuteBackgroundTask(() => SavePictureAsync(folder, picture));
    }

    private async Task SavePictureAsync(string folder, Task<IDalamudTextureWrap> picture)
    {
        await SnapshotPreviewService.SaveAsync(folder, picture, PictureSize).ConfigureAwait(false);
        _dellow.QueueAction(() => _dellow.MainWindow.PreviewCache.Invalidate(folder));
    }

    private static string GetFullName(IPlayerCharacter person)
        => SyncedLook.GetFullName(person.Name.TextValue, GetWorldName((int)person.HomeWorld.RowId));

    private static string? GetWorldName(int worldId)
        => worldId > 0 ? ExcelWorldHelper.GetName((uint)worldId) : null;
}
