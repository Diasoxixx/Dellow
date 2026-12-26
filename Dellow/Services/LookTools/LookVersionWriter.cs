using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Services.BodySwap;
using Dellow.Services.OutfitLab;
using Dellow.Services.SnapshotManager;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.LookTools;

/// <summary> Saves a changed look as the newest version of its own snapshot. The older ones stay as they were. </summary>
public static class LookVersionWriter
{
    /// <param name="look"> A look that is only made from the files of the snapshot and from new ones. </param>
    public static async Task SaveAsync(ISnapshotFileService service, OutfitLabLook look, string description)
    {
        var source = look.Look;
        if (source.OtherPaths.Count > 0)
            throw new InvalidOperationException("The look has pieces of others, so it needs to be saved as a new one.");
        if (!GlamourerDesignUtil.TryEncodeDesignJson(source.Design, out var design))
            throw new InvalidDataException("The Glamourer look could not be saved.");

        await service.ChangeSnapshotAsync(source.Paths.RootPath, (info, glamourerHistory, _) =>
        {
            ThrowIfDeleted(look, info, glamourerHistory);
            // Only written now, so that deleting a version cannot clean them up before the new one uses them.
            WriteNewFiles(look);
            var now = DateTime.UtcNow;
            var files = FileMapUtil.ResolveFileMap(info, info.CurrentFileMapId);
            var swaps = FileMapUtil.ResolveFileSwaps(info, info.CurrentFileMapId);
            FileMapUtil.CreateBaseMapIfMissing(info, files, swaps, now);
            // Old versions without mod settings of their own use the ones of the look, which change now.
            foreach (var entry in info.FileMaps)
                entry.ManipulationString ??= info.ManipulationString;
            foreach (var entry in glamourerHistory.Entries.Where(entry => string.IsNullOrEmpty(entry.FileMapId)))
                entry.FileMapId = info.CurrentFileMapId;

            var id = Guid.NewGuid().ToString("N");
            info.FileMaps.Add(new FileMapEntry
            {
                Id = id,
                BaseId = info.CurrentFileMapId,
                Changes = FileMapUtil.CalculateChanges(files, source.Files, true),
                FileSwapChanges = FileMapUtil.CalculateChanges(swaps, source.Swaps, true),
                Timestamp = now.ToString("o", CultureInfo.InvariantCulture),
                ManipulationString = source.Manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(source.Manipulations)
            });
            info.CurrentFileMapId = id;
            info.FileReplacements = new Dictionary<string, string>(source.Files, StringComparer.OrdinalIgnoreCase);
            info.FileSwaps = new Dictionary<string, string>(source.Swaps, StringComparer.OrdinalIgnoreCase);
            info.ManipulationString = info.FileMaps[^1].ManipulationString!;
            RememberMods(info, source.Files.Values, look.NewFiles.Originals);
            glamourerHistory.Entries.Add(GlamourerHistoryEntry.Create(design, description, id,
                source.CustomizePlus?.CustomizeData ?? string.Empty));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The version that is shown can be deleted together with its files before the changes are saved. A file that a version
    /// still uses was missing before, which does not stop the saving.
    /// </summary>
    private static void ThrowIfDeleted(OutfitLabLook look, SnapshotInfo info, GlamourerHistory glamourerHistory)
    {
        var missing = look.Look.Files.Values.Where(hash => !look.NewFiles.ContainsKey(hash)
            && look.Look.Paths.FindAnyExistingHashedFilePath(hash) == null).ToArray();
        if (missing.Length == 0)
            return;

        var used = glamourerHistory.Entries
            .SelectMany(entry => FileMapUtil.ResolveFileMap(info, entry.FileMapId ?? info.CurrentFileMapId).Values)
            .Concat(FileMapUtil.ResolveFileMap(info, info.CurrentFileMapId).Values)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!missing.All(used.Contains))
            throw new InvalidOperationException("Some of its files were deleted with a version. Open the look again, then save.");
    }

    private static void WriteNewFiles(OutfitLabLook look)
    {
        var source = look.Look;
        Directory.CreateDirectory(source.Paths.FilesDirectory);
        foreach (var (path, hash) in source.Files)
            if (look.NewFiles.TryGetValue(hash, out var content) && source.Paths.FindAnyExistingHashedFilePath(hash) == null)
            {
                var target = source.Paths.GetPreferredHashedFilePath(hash, path);
                var temporary = AtomicFileUtil.CreateTemporaryOutputPath(target);
                try
                {
                    File.WriteAllBytes(temporary, content);
                    AtomicFileUtil.Complete(temporary, target);
                }
                finally
                {
                    AtomicFileUtil.TryDelete(temporary);
                }
            }

        ReshapedGear.Remember(look.NewFiles.Bodies.Where(item => source.Files.Values.Contains(item.Key, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary> Changed files are still from the same mods. </summary>
    private static void RememberMods(SnapshotInfo info, IEnumerable<string> hashes, IReadOnlyDictionary<string, string> originals)
    {
        // Files can be changed more than once, and only the last ones are saved.
        var changed = hashes.Distinct(StringComparer.OrdinalIgnoreCase).Where(originals.ContainsKey).ToArray();
        foreach (var mod in info.SourceMods)
            foreach (var key in mod.Files.ToArray())
                foreach (var hash in changed)
                    if (string.Equals(SourceModUtil.GetHash(key), originals[hash], StringComparison.OrdinalIgnoreCase))
                        mod.Files.Add(hash + key[originals[hash].Length..]);
    }
}
