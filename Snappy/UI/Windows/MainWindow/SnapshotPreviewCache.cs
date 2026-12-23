using Dalamud.Interface.Textures.TextureWraps;
using Snappy.Common;

namespace Snappy.UI.Windows;

/// <summary>
/// Loads snapshot preview pictures on demand. Only use this from the main thread, and only clear or invalidate
/// it between frames. Files are read into memory so that snapshot folders can still be renamed and deleted.
/// </summary>
internal sealed class SnapshotPreviewCache : IDisposable
{
    private const int MaxEntries = 64;
    private const long MinimumIdleMs = 2000;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Whether any listed snapshot has a picture, so lists can stay compact otherwise. </summary>
    public bool AnyPreviews { get; set; }

    public IDalamudTextureWrap? Get(string snapshotPath)
    {
        if (!_entries.TryGetValue(snapshotPath, out var entry))
        {
            EvictIdleEntries();
            entry = new Entry(LoadAsync(SnapshotPaths.From(snapshotPath).PreviewFile));
            _entries[snapshotPath] = entry;
        }

        entry.LastUsedTick = Environment.TickCount64;
        return entry.Texture.IsCompletedSuccessfully ? entry.Texture.Result : null;
    }

    public void Invalidate(string snapshotPath)
    {
        if (_entries.Remove(snapshotPath, out var entry))
            DisposeWhenLoaded(entry);
    }

    public void Clear()
    {
        foreach (var entry in _entries.Values)
            DisposeWhenLoaded(entry);
        _entries.Clear();
    }

    public void Dispose()
        => Clear();

    private void EvictIdleEntries()
    {
        if (_entries.Count < MaxEntries)
            return;

        var now = Environment.TickCount64;
        foreach (var path in _entries
                     .Where(kvp => now - kvp.Value.LastUsedTick > MinimumIdleMs)
                     .Select(kvp => kvp.Key)
                     .ToList())
            Invalidate(path);
    }

    private static void DisposeWhenLoaded(Entry entry)
        => entry.Texture.ContinueWith(static task => task.Result?.Dispose(),
            TaskContinuationOptions.OnlyOnRanToCompletion);

    private static Task<IDalamudTextureWrap?> LoadAsync(string previewFile)
        => Task.Run<IDalamudTextureWrap?>(async () =>
        {
            try
            {
                if (!File.Exists(previewFile))
                    return null;

                var bytes = await File.ReadAllBytesAsync(previewFile).ConfigureAwait(false);
                return await Svc.Texture.CreateFromImageAsync(bytes, "Snappy.Preview").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to load snapshot preview '{previewFile}': {ex.Message}");
                return null;
            }
        });

    private sealed class Entry(Task<IDalamudTextureWrap?> texture)
    {
        public Task<IDalamudTextureWrap?> Texture { get; } = texture;
        public long LastUsedTick { get; set; }
    }
}
