using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotFileService
{
    public async Task<MissingLookFiles?> AddMissingFilesAsync(MissingLookFiles missing)
    {
        var places = missing.Files.Values.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(hash => (Hash: hash, Path: _ipcManager.GetMareFileCachePath(hash)))
            .Where(file => !string.IsNullOrEmpty(file.Path) && new FileInfo(file.Path) is { Exists: true, Length: > 0 })
            .ToDictionary(file => file.Hash, file => file.Path!, StringComparer.OrdinalIgnoreCase);
        if (places.Count == 0)
            return missing;

        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var paths = SnapshotPaths.From(missing.SnapshotPath);
            // It was deleted or renamed.
            if (!File.Exists(paths.SnapshotFile))
                return null;

            var (info, glamourerHistory, customizeHistory) = await ReadStateAsync(missing.SnapshotPath).ConfigureAwait(false);
            // A newer version is based on this one, and may not have these files on purpose.
            if (!string.Equals(info.CurrentFileMapId, missing.FileMapId, StringComparison.OrdinalIgnoreCase)
                || info.FileMaps.Find(map => map.Id == missing.FileMapId) is not { } map)
                return null;

            var files = FileMapUtil.ResolveFileMap(info, map.Id);
            foreach (var (gamePath, hash) in missing.Files)
            {
                if (!places.TryGetValue(hash, out var place))
                    continue;

                if (paths.FindAnyExistingHashedFilePath(hash) == null)
                    CopyFile(place, paths.GetPreferredHashedFilePath(hash, gamePath));
                files[gamePath] = hash;
            }

            var swaps = FileMapUtil.ResolveFileSwaps(info, map.Id);
            new AnimationSounds(files, swaps, paths, Svc.Data.FileExists).MoveMusic();
            var before = string.IsNullOrEmpty(map.BaseId) ? [] : FileMapUtil.ResolveFileMap(info, map.BaseId);
            map.Changes = FileMapUtil.CalculateChanges(before, files, true);
            info.FileReplacements = files;
            if (!SaveSnapshotToDiskCore(missing.SnapshotPath, info, glamourerHistory, customizeHistory))
                throw new IOException("Could not save the changed look.");

            var rest = missing.Files.Where(file => !places.ContainsKey(file.Value)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            return missing with { Files = rest };
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }
}
