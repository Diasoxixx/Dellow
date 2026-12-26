using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

namespace Dellow.UI;

/// <summary>
/// Small versions of picture files. Only asks for those that are shown, so call it in every frame for these. Only for the main thread.
/// </summary>
internal sealed class FileThumbnails : IDisposable
{
    private const int Size = 256;
    private const int MaximumCount = 250;
    // The last frame may still show it until then.
    private const long MinimumIdleMs = 2000;

    // The game needs some of the processor as well.
    private static readonly int MaximumLoading = Math.Clamp(Environment.ProcessorCount / 3, 2, 6);

    private readonly Dictionary<(string Path, DateTime ChangedUtc), Entry> _entries = [];

    private sealed class Entry(Task<IDalamudTextureWrap?> texture)
    {
        public Task<IDalamudTextureWrap?> Texture { get; } = texture;
        public long LastUsedTick { get; set; }
    }

    /// <returns> Null if it is not there yet, or cannot be read. </returns>
    public IDalamudTextureWrap? Get(FolderEntry file, out bool isLoading)
    {
        isLoading = false;
        if (file.IsOnline)
            return null;

        var key = (file.Path, file.ChangedUtc);
        if (!_entries.TryGetValue(key, out var entry))
        {
            // The others wait until someone still wants to see them after that.
            isLoading = true;
            if (_entries.Values.Count(other => !other.Texture.IsCompleted) >= MaximumLoading)
                return null;

            EvictIdleEntries();
            entry = _entries[key] = new Entry(LoadAsync(file.Path));
        }

        entry.LastUsedTick = Environment.TickCount64;
        isLoading = !entry.Texture.IsCompleted;
        return entry.Texture.IsCompletedSuccessfully ? entry.Texture.Result : null;
    }

    private void EvictIdleEntries()
    {
        if (_entries.Count < MaximumCount)
            return;

        var now = Environment.TickCount64;
        foreach (var (key, entry) in _entries.Where(pair => now - pair.Value.LastUsedTick > MinimumIdleMs).ToArray())
        {
            _entries.Remove(key);
            DisposeWhenLoaded(entry);
        }
    }

    private static void DisposeWhenLoaded(Entry entry)
        => entry.Texture.ContinueWith(static task => task.Result?.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);

    private static Task<IDalamudTextureWrap?> LoadAsync(string path)
        => Task.Run<IDalamudTextureWrap?>(async () =>
        {
            try
            {
                var picture = SmallPicture.Read(await File.ReadAllBytesAsync(path).ConfigureAwait(false), Size, false);
                return await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Bgra32(picture.Width, picture.Height), picture.Pixels, "Dellow.Thumbnail").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"No small picture of '{path}': {ex.Message}");
                return null;
            }
        });

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
            DisposeWhenLoaded(entry);
        _entries.Clear();
    }
}
