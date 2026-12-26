using System.Threading;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary>
/// Loads snapshot preview pictures on demand. Only use this from the main thread, and only clear or invalidate
/// it between frames. Files are read into memory so that snapshot folders can still be renamed and deleted.
/// </summary>
internal sealed partial class SnapshotPreviewCache : IDisposable
{
    private const int MaxEntries = 64;
    private const long MinimumIdleMs = 2000;

    // Pictures that are much larger than their place look rough and need a lot of memory.
    private const int SmallSize = 512;
    private const int LargeSize = 1024;
    private const int HugeSize = 2048;

    // The game needs some of the processor as well.
    private static readonly SemaphoreSlim Loading = new(Math.Clamp(Environment.ProcessorCount / 3, 2, 6));

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DateTime?> _previewTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Path, int Size), Entry> _largeEntries = [];

    /// <summary> Whether any listed snapshot has a picture, so lists can stay compact otherwise. </summary>
    public bool AnyPreviews { get; set; }

    public IDalamudTextureWrap? Get(string snapshotPath)
    {
        if (!_entries.TryGetValue(snapshotPath, out var entry))
        {
            EvictIdleEntries();
            entry = new Entry(LoadAsync(SnapshotPaths.From(snapshotPath).PreviewFile, SmallSize));
            _entries[snapshotPath] = entry;
        }

        entry.LastUsedTick = Environment.TickCount64;
        return entry.Texture.IsCompletedSuccessfully ? entry.Texture.Result : null;
    }

    /// <summary> The picture as sharp as an area on the screen needs it, or the small one until that is loaded. </summary>
    /// <param name="showsAll"> Whether the whole picture is shown. Otherwise, it fills the area. </param>
    public IDalamudTextureWrap? GetFor(string snapshotPath, Vector2 area, bool showsAll = false)
    {
        var small = Get(snapshotPath);
        if (small == null)
            return null;

        // If the picture fills the whole area, the side that is cut off can be a lot longer than that.
        var (acrossScale, downScale) = (area.X / small.Width, area.Y / small.Height);
        var scale = showsAll ? Math.Min(acrossScale, downScale) : Math.Max(acrossScale, downScale);
        if (scale <= 1f)
            return small;

        var length = Math.Max(small.Width, small.Height) * scale;
        var key = (snapshotPath.ToUpperInvariant(), length <= LargeSize ? LargeSize : HugeSize);
        if (!_largeEntries.TryGetValue(key, out var entry))
        {
            EvictIdleLargeEntries();
            entry = new Entry(LoadAsync(SnapshotPaths.From(snapshotPath).PreviewFile, key.Item2, key.Item2));
            _largeEntries[key] = entry;
        }

        entry.LastUsedTick = Environment.TickCount64;
        return entry.Texture.IsCompletedSuccessfully ? entry.Texture.Result ?? small : small;
    }

    public void Invalidate(string snapshotPath)
    {
        if (_entries.Remove(snapshotPath, out var entry))
            DisposeWhenLoaded(entry);
        foreach (var size in new[] { LargeSize, HugeSize })
            if (_largeEntries.Remove((snapshotPath.ToUpperInvariant(), size), out var largeEntry))
                DisposeWhenLoaded(largeEntry);
    }

    /// <summary> Reads the pictures again that changed since the last time that this was called. </summary>
    public void InvalidateChanged(IReadOnlyCollection<Snapshot> snapshots)
    {
        var previous = _previewTimes;
        _previewTimes = snapshots.ToDictionary(snapshot => snapshot.FullName, snapshot => snapshot.PreviewChangedUtc, StringComparer.OrdinalIgnoreCase);
        var changed = _previewTimes.Keys.Union(previous.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(path => !_previewTimes.TryGetValue(path, out var time) || !previous.TryGetValue(path, out var previousTime) || time != previousTime)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // There can be a picture by now where there was none, such as of another side.
        foreach (var path in _entries.Where(pair => IsOf(pair.Key) || pair.Value.Texture is { IsCompletedSuccessfully: true, Result: null })
                     .Select(pair => pair.Key).ToArray())
            Invalidate(path);
        return;

        // The pictures of versions and other sides are in folders inside of the look.
        bool IsOf(string? path)
        {
            for (; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                if (changed.Contains(path))
                    return true;
            return false;
        }
    }

    public void Clear()
    {
        foreach (var entry in _entries.Values.Concat(_largeEntries.Values))
            DisposeWhenLoaded(entry);
        _entries.Clear();
        _largeEntries.Clear();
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

    /// <summary> Only a few are ever shown at once, so the ones that are not shown anymore are not kept. </summary>
    private void EvictIdleLargeEntries()
    {
        var now = Environment.TickCount64;
        foreach (var (key, entry) in _largeEntries.Where(kvp => now - kvp.Value.LastUsedTick > MinimumIdleMs).ToList())
        {
            _largeEntries.Remove(key);
            DisposeWhenLoaded(entry);
        }
    }

    private static void DisposeWhenLoaded(Entry entry)
        => entry.Texture.ContinueWith(static task => task.Result?.Dispose(),
            TaskContinuationOptions.OnlyOnRanToCompletion);

    private static Task<IDalamudTextureWrap?> LoadAsync(string previewFile, int maximum, int minimum = 0)
        => Task.Run<IDalamudTextureWrap?>(async () =>
        {
            await Loading.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!File.Exists(previewFile))
                    return null;

                var bytes = await File.ReadAllBytesAsync(previewFile).ConfigureAwait(false);
                if (TryRead(bytes, maximum) is { } picture && picture.FullLength > minimum / 2)
                    return await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Bgra32(picture.Width, picture.Height), picture.Pixels, "Dellow.Preview")
                        .ConfigureAwait(false);

                var texture = await Svc.Texture.CreateFromImageAsync(bytes, "Dellow.Preview").ConfigureAwait(false);
                var length = Math.Max(texture.Width, texture.Height);
                if (length > maximum)
                    return await SnapshotPreviewService.FitAsync(texture, maximum).ConfigureAwait(false);
                return length <= minimum / 2
                    ? await SnapshotPreviewService.EnlargeAsync(texture, minimum).ConfigureAwait(false)
                    : texture;
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"Failed to load snapshot preview '{previewFile}': {ex.Message}");
                return null;
            }
            finally
            {
                Loading.Release();
            }
        });

    /// <returns> Null if Windows cannot read it like this. </returns>
    private static SmallPicture? TryRead(byte[] file, int maximum)
    {
        try
        {
            return SmallPicture.Read(file, maximum, true);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"A picture is read in the slow way: {ex.Message}");
            return null;
        }
    }

    private sealed class Entry(Task<IDalamudTextureWrap?> texture)
    {
        public Task<IDalamudTextureWrap?> Texture { get; } = texture;
        public long LastUsedTick { get; set; }
    }
}
