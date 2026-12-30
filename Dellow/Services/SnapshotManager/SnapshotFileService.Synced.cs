using Dellow.Services.SyncedLooks;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotFileService
{
    public async Task<string?> SaveSyncedLookAsync(SyncedLook look, IReadOnlyDictionary<string, SyncedFile> files,
        Action<float>? progress = null, string? ownName = null, string? unlistedPath = null)
    {
        var capture = CreateCapture(look, files);
        await _snapshotMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (unlistedPath != null)
                return await UpdateSnapshotFromCaptureAsync(capture with { SnapshotPath = unlistedPath, IsUnlisted = true }, progress)
                    .ConfigureAwait(false);

            // Every look gets its own place in the album, so that two of the same person are never mixed.
            var name = GetSyncedLookName(look.FullName, look.FirstSeenUtc, ownName);
            var snapshotPath = Path.Combine(_configuration.WorkingDirectory, name);
            for (var number = 2; Directory.Exists(snapshotPath); ++number)
                snapshotPath = Path.Combine(_configuration.WorkingDirectory, $"{name} ({number})");
            return await UpdateSnapshotFromCaptureAsync(capture with { SnapshotPath = snapshotPath }, progress)
                .ConfigureAwait(false);
        }
        finally
        {
            _snapshotMutationGate.Release();
        }
    }

    /// <summary> What a remembered look is called in the album. </summary>
    internal static string GetSyncedLookName(string fullName, DateTime firstSeenUtc, string? ownName)
        => PathSanitizer.SanitizeFileSystemName(ownName
            ?? string.Create(CultureInfo.InvariantCulture, $"{fullName} {firstSeenUtc.ToLocalTime():yyyy-MM-dd HH.mm.ss}"), "Look");

    public string ReadUnsavedSyncedLook(SyncedLook look, IReadOnlyDictionary<string, SyncedFile> files, string parentFolder)
        => CreateUnsavedLook(CreateCapture(look, files), parentFolder);

    /// <summary> As if the sync plugin sent the look right now. The files were already looked for. </summary>
    private SnapshotCapture CreateCapture(SyncedLook look, IReadOnlyDictionary<string, SyncedFile> files)
    {
        // Compressed copies are saved under their own hash.
        var data = new SnapshotData(look.Glamourer, look.Customize, look.Manipulation,
            look.Files.ToDictionary(file => file.Key, file => files.GetValueOrDefault(file.Value)?.Hash ?? file.Value),
            new Dictionary<string, string>(look.Swaps),
            files.Values.DistinctBy(file => file.Hash, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(file => file.Hash, file => file.Path, StringComparer.OrdinalIgnoreCase));
        return new SnapshotCapture(look.Person, 0, look.WorldId, look.WorldName, string.Empty, false, false, false, null, data,
            new PenumbraPathState([], []), _ipcManager.PenumbraGetModDirectory(), true);
    }
}
