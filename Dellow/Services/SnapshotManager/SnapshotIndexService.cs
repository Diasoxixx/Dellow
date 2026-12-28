using System.Text.Json;
using Dalamud.Game.ClientState.Objects.SubKinds;
using ECommons.ExcelServices;
using System.Threading;
using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public class SnapshotIndexService : ISnapshotIndexService
{
    private readonly Configuration _configuration;
    private Dictionary<string, List<SnapshotIndexEntry>> _snapshotIndex =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record SnapshotIndexEntry(string Path, int? WorldId, string? WorldName, string SourceActor);

    /// <summary> What was read from the file of a look, and how the file was then. </summary>
    private sealed record ReadFile(DateTime Changed, long Length, string SourceActor, int? WorldId, string? WorldName,
        bool IsRememberedLook);

    // The files are large, and the index is read again after every change, mostly with all of them as before.
    private Dictionary<string, ReadFile> _readFiles = new(StringComparer.Ordinal);

    private static readonly JsonSerializerSettings SnapshotIndexSettings = new()
    {
        Error = (_, args) =>
        {
            // Ignore per-property errors so legacy snapshot formats can still be indexed.
            args.ErrorContext.Handled = true;
        }
    };

    public SnapshotIndexService(Configuration configuration)
    {
        _configuration = configuration;
    }

    private static (string BaseName, string? WorldName) SplitActorName(string actorName)
    {
        var atIndex = actorName.IndexOf('@');
        if (atIndex <= 0 || atIndex == actorName.Length - 1)
            return (actorName, null);

        var baseName = actorName[..atIndex];
        var worldName = actorName[(atIndex + 1)..];
        return (baseName, string.IsNullOrWhiteSpace(worldName) ? null : worldName);
    }

    private static bool TryGetWorldId(ICharacter character, out int worldId)
    {
        worldId = 0;
        if (character is IPlayerCharacter playerCharacter)
        {
            worldId = (int)playerCharacter.HomeWorld.RowId;
            return worldId > 0;
        }

        return false;
    }

    public void RefreshSnapshotIndex()
    {
        var snapshotIndex = new Dictionary<string, List<SnapshotIndexEntry>>(StringComparer.OrdinalIgnoreCase);
        PluginLog.Debug("Refreshing snapshot index...");

        var workingDir = _configuration.WorkingDirectory;
        if (string.IsNullOrEmpty(workingDir) || !Directory.Exists(workingDir))
        {
            PluginLog.Warning("Working directory not set or not found. Snapshot index will be empty.");
            Volatile.Write(ref _snapshotIndex, snapshotIndex);
            return;
        }

        var readFiles = Volatile.Read(ref _readFiles);
        var nextReadFiles = new Dictionary<string, ReadFile>(StringComparer.Ordinal);
        try
        {
            var snapshotDirs = Directory.GetDirectories(workingDir);
            foreach (var dir in snapshotDirs)
            {
                var snapshotJsonPath = SnapshotPaths.From(dir).SnapshotFile;
                var file = new FileInfo(snapshotJsonPath);
                if (!file.Exists)
                    continue;

                try
                {
                    var changed = file.LastWriteTimeUtc;
                    var length = file.Length;
                    if (!readFiles.TryGetValue(dir, out var read) || read.Changed != changed || read.Length != length)
                    {
                        var snapshotInfo = TryReadOwner(snapshotJsonPath) ?? JsonUtil
                            .DeserializeAsync<SnapshotInfo>(snapshotJsonPath, SnapshotIndexSettings)
                            .GetAwaiter()
                            .GetResult();
                        if (snapshotInfo == null)
                            continue;

                        read = new ReadFile(changed, length, snapshotInfo.SourceActor, snapshotInfo.SourceWorldId,
                            snapshotInfo.SourceWorldName, snapshotInfo.IsRememberedLook);
                    }

                    nextReadFiles[dir] = read;
                    AddToIndex(snapshotIndex, dir, read);
                }
                catch (Exception ex)
                {
                    // Without it, the next save of this character would make a second look. It is read again the next time.
                    if (ex is IOException && readFiles.TryGetValue(dir, out var last))
                    {
                        nextReadFiles[dir] = last;
                        AddToIndex(snapshotIndex, dir, last);
                    }

                    PluginLog.Warning(
                        $"Could not read or parse snapshot.json in '{Path.GetFileName(dir)}' during index refresh. Skipping. Error: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            // The looks are still there, so what was known before is better than nothing.
            PluginLog.Error($"An error occurred while building snapshot index: {ex.Message}");
            return;
        }

        Volatile.Write(ref _readFiles, nextReadFiles);
        Volatile.Write(ref _snapshotIndex, snapshotIndex);
        var totalEntries = snapshotIndex.Values.Sum(list => list.Count);
        PluginLog.Debug(
            $"Snapshot index refreshed. Found {totalEntries} snapshots across {snapshotIndex.Count} actor keys.");
    }

    private static void AddToIndex(Dictionary<string, List<SnapshotIndexEntry>> snapshotIndex, string dir, ReadFile read)
    {
        var actorName = read.SourceActor;
        // What someone wears now must not get into a look that they wore another time.
        if (string.IsNullOrWhiteSpace(actorName) || read.IsRememberedLook)
            return;

        var (baseName, actorWorldName) = SplitActorName(actorName);
        var worldName = string.IsNullOrWhiteSpace(read.WorldName) ? actorWorldName : read.WorldName;
        var entry = new SnapshotIndexEntry(dir, read.WorldId, worldName, actorName);
        if (!snapshotIndex.TryGetValue(baseName, out var entries))
        {
            entries = new List<SnapshotIndexEntry>();
            snapshotIndex[baseName] = entries;
        }

        // Imported looks and copies can be of the same character. The one that Dellow made for it comes first.
        if (IsNamedAfterCharacter(entry, baseName))
            entries.Insert(0, entry);
        else
            entries.Add(entry);
    }

    /// <summary> Only reads whose look it is. The list of files is far longer, and making objects of it takes most of the time. </summary>
    /// <returns> Null if it does not say that, or not in the way of this version. </returns>
    private static SnapshotInfo? TryReadOwner(string file)
    {
        try
        {
            ReadOnlySpan<byte> content = File.ReadAllBytes(file);
            if (content.StartsWith(Encoding.UTF8.Preamble))
                content = content[Encoding.UTF8.Preamble.Length..];
            var reader = new Utf8JsonReader(content);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;

            var info = new SnapshotInfo();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case nameof(SnapshotInfo.SourceActor):
                        info.SourceActor = reader.GetString() ?? string.Empty;
                        break;
                    case nameof(SnapshotInfo.SourceWorldId):
                        info.SourceWorldId = reader.TokenType == JsonTokenType.Null ? null : reader.GetInt32();
                        break;
                    case nameof(SnapshotInfo.SourceWorldName):
                        info.SourceWorldName = reader.GetString();
                        break;
                    case nameof(SnapshotInfo.IsRememberedLook):
                        info.IsRememberedLook = reader.GetBoolean();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return info.SourceActor.Length > 0 ? info : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public string? FindSnapshotPathForActor(ICharacter character)
    {
        if (character == null || !character.IsValid())
            return null;

        return TryGetWorldId(character, out var worldId)
            ? FindSnapshotPath(character.Name.TextValue, worldId, ExcelWorldHelper.GetName((uint)worldId))
            : FindSnapshotPath(character.Name.TextValue, null, null);
    }

    public string? FindSnapshotPath(string actorName, int? worldId, string? worldName)
    {
        var (baseName, _) = SplitActorName(actorName);
        var snapshotIndex = Volatile.Read(ref _snapshotIndex);
        if (!snapshotIndex.TryGetValue(baseName, out var entries) || entries.Count == 0)
            return null;

        if (worldId is > 0)
        {
            var byWorldId = entries.FirstOrDefault(e => e.WorldId == worldId);
            if (byWorldId != null)
                return byWorldId.Path;

            if (!string.IsNullOrWhiteSpace(worldName))
            {
                var byWorldName = entries.FirstOrDefault(e =>
                    string.Equals(e.WorldName, worldName, StringComparison.OrdinalIgnoreCase));
                if (byWorldName != null)
                    return byWorldName.Path;
            }

            // Actor has a known home world: only fall back to legacy snapshots that
            // never stored world metadata. Do not treat a different-world snapshot as a match
            // just because it is the only one with this name.
            var unscoped = entries.Where(static e => !HasWorldScope(e)).ToList();
            return unscoped.Count == 1 ? unscoped[0].Path : null;
        }

        // Actor world unknown (e.g. some GPose entities): name-only match only if unique.
        return entries.Count == 1 ? entries[0].Path : null;
    }

    /// <summary> Whether a snapshot may be of this character. The home world only matters if both have one. </summary>
    internal static bool IsOfActor(SnapshotInfo info, string actorName, int? worldId, string? worldName)
    {
        if (string.IsNullOrWhiteSpace(info.SourceActor))
            return false;

        var (baseName, sourceWorldName) = SplitActorName(info.SourceActor);
        if (!string.Equals(baseName, SplitActorName(actorName).BaseName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (info.SourceWorldId is > 0 && worldId is > 0)
            return info.SourceWorldId == worldId;

        if (!string.IsNullOrWhiteSpace(info.SourceWorldName))
            sourceWorldName = info.SourceWorldName;
        return string.IsNullOrWhiteSpace(sourceWorldName) || string.IsNullOrWhiteSpace(worldName)
               || string.Equals(sourceWorldName, worldName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNamedAfterCharacter(SnapshotIndexEntry entry, string baseName)
        => string.Equals(Path.GetFileName(entry.Path),
            string.IsNullOrWhiteSpace(entry.WorldName) ? baseName : $"{baseName}@{entry.WorldName}",
            StringComparison.OrdinalIgnoreCase);

    private static bool HasWorldScope(SnapshotIndexEntry entry)
        => entry.WorldId is > 0 || !string.IsNullOrWhiteSpace(entry.WorldName);
}
