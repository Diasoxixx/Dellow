using System.Security.Cryptography;
using Dellow.Common;
using Dellow.Services.SyncedLooks;

namespace Dellow.Services.SnapshotManager;

/// <summary> Finds looks that are the same in everything, for example because they were imported twice. </summary>
public static class LookDoubles
{
    /// <summary>
    /// A text that is the same for looks whose newest versions have the same character, clothes, dyes, mods and body. Null if
    /// the look cannot be read, or if there is nothing in it.
    /// </summary>
    public static async Task<string?> GetKeyAsync(string snapshotPath)
    {
        try
        {
            var paths = SnapshotPaths.From(snapshotPath);
            var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false);
            var version = (await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).ConfigureAwait(false))?.Entries.LastOrDefault();
            if (info == null || version == null)
                return null;

            var mapId = version.FileMapId ?? info.CurrentFileMapId;
            var files = FileMapUtil.ResolveFileMap(info, mapId);
            if (files.Count == 0 && version.GlamourerString.Length == 0)
                return null;

            var customize = (await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile).ConfigureAwait(false))?.Entries is { } entries
                ? HistoryEntryUtil.FindCustomizeEntry(entries, version)?.CustomizeData
                : null;
            var text = string.Join('\n', Sort(files).Concat(Sort(FileMapUtil.ResolveFileSwaps(info, mapId)))
                .Append(FileMapUtil.ResolveManipulation(info, mapId)).Append(customize).Append(SyncedLookDesign.GetLasting(version.GlamourerString)));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            PluginLog.Warning($"'{snapshotPath}' could not be compared with other looks: {ex.Message}");
            return null;
        }
    }

    private static IEnumerable<string> Sort(IReadOnlyDictionary<string, string> files)
        => files.Select(file => $"{file.Key}|{file.Value}".ToUpperInvariant()).Order(StringComparer.Ordinal);

    /// <summary> Gives the looks that are the same one number, by their paths. All others are left out. </summary>
    public static IReadOnlyDictionary<string, int> Group(IEnumerable<(string Path, string? Key)> looks)
        => looks.Where(look => look.Key != null).GroupBy(look => look.Key).Where(group => group.Count() > 1).Index()
            .SelectMany(group => group.Item.Select(look => (look.Path, group.Index)))
            .ToDictionary(look => look.Path, look => look.Index, StringComparer.OrdinalIgnoreCase);
}
