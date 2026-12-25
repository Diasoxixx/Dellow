using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using Dellow.Common;
using Dellow.Services.SnapshotManager;
using ECommons.ExcelServices;
using ECommons.GameFunctions;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;

namespace Dellow.Services.SyncedLooks;

/// <summary> Writes down which files synced players wear while they are near. Copies none of them. </summary>
internal sealed class SyncedLookRecorder : IDisposable
{
    // One person at a time, so that the game does not stutter in a group.
    private const long CheckIntervalMs = 2_000;
    // People that are further away are too small in a picture.
    private const float PictureDistance = 12f;
    private const int PictureSize = 512;

    private readonly Dellow _dellow;
    private readonly SyncedLookStore _store;
    private readonly SyncedFileFinder _finder;
    private readonly MareSnapshotDataBuilder _builder;
    private readonly Dictionary<string, SyncedLookWatch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private long _nextCheck;
    private int _turn;
    private volatile bool _isBusy;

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
        if (!_dellow.Configuration.RememberSyncedLooks || _isBusy || now < _nextCheck)
            return;

        _nextCheck = now + CheckIntervalMs;
        if (!Player.Available || PluginUtil.IsInGpose() || Svc.Condition[ConditionFlag.BetweenAreas]
            || Svc.Condition[ConditionFlag.BetweenAreas51] || Svc.Condition[ConditionFlag.LoggingOut])
            return;

        try
        {
            CheckNext();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not check what synced players wear: {ex}");
        }
    }

    private void CheckNext()
    {
        var ownAddress = Player.Object?.Address ?? nint.Zero;
        var people = Svc.Objects.OfType<IPlayerCharacter>()
            // The characters in the windows of the game are copies.
            .Where(person => person.ObjectIndex < ObjectIndex.CutsceneStart.Index && person.Address != ownAddress
                             && person.IsValid() && person.IsCharacterVisible() && _dellow.IpcManager.IsMarePairedAddress(person.Address))
            .Select(person => (Person: person, Name: GetFullName(person)))
            .Where(item => !_dellow.Configuration.SyncedPeopleToSkip.Contains(item.Name))
            .ToArray();
        foreach (var (watched, other) in _watches)
            if (!people.Any(item => string.Equals(item.Name, watched, StringComparison.OrdinalIgnoreCase)))
                other.Leave();
        if (Unreadable != null && !people.Any(item => item.Name == Unreadable))
            Unreadable = null;
        if (people.Length == 0)
            return;

        var (person, fullName) = people[_turn++ % people.Length];
        if (_dellow.IpcManager.GetCharacterDataFromMare(person) is not { } data)
        {
            Unreadable = fullName;
            return;
        }

        if (Unreadable == fullName)
            Unreadable = null;

        if (!_watches.TryGetValue(fullName, out var watch))
            _watches[fullName] = watch = new SyncedLookWatch();
        var name = person.Name.TextValue;
        var worldId = (int)person.HomeWorld.RowId;
        var entityId = person.EntityId;
        _isBusy = true;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                await RememberAsync(watch, data, name, worldId, entityId).ConfigureAwait(false);
            }
            finally
            {
                _isBusy = false;
            }
        });
    }

    private async Task RememberAsync(SyncedLookWatch watch, object data, string name, int worldId, uint entityId)
    {
        var read = _builder.Build(data, name);
        // The sync plugin has nothing yet, or sends no look.
        if (string.IsNullOrEmpty(read.Glamourer))
            return;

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
        var content = look.GetContentId();
        var now = Environment.TickCount64;
        if (!watch.ShouldSave(look.GetId(), content, now))
        {
            if (_dellow.Configuration.TakePictureWhenSaving && watch.GetPictureFolder(now) is { } folder
                && Directory.Exists(folder) && !File.Exists(SnapshotPaths.From(folder).PreviewFile))
                _dellow.QueueAction(() => TakePicture(folder, entityId));
            return;
        }

        AddFiles(look, _finder.Find(look, false));
        var fileCount = look.Files.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (look.Places.Count < fileCount)
        {
            var worn = await Svc.Framework.RunOnFrameworkThread(() => GetWornFiles(entityId)).ConfigureAwait(false);
            AddFiles(look, SyncedSubstitutes.Find(look, worn, watch.LastLook));
        }

        var entry = _store.Save(look);
        watch.SetSaved(look, entry.Folder, content, look.Places.Count == fileCount,
            look.Files.All(file => !SyncedLook.IsWorn(file.Key) || look.Places.ContainsKey(file.Value)), now);
        PluginLog.Debug($"Remembered a look of {entry.FullName}: {look.Places.Count} of {fileCount} files are there.");
    }

    private static void AddFiles(SyncedLook look, Dictionary<string, SyncedFile> files)
    {
        foreach (var (hash, file) in files)
        {
            look.Places[hash] = file.Path;
            if (!string.Equals(file.Hash, hash, StringComparison.OrdinalIgnoreCase))
                look.Substitutes[hash] = file.Hash;
        }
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
