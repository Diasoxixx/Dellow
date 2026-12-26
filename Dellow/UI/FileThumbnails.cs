using System.Runtime.InteropServices;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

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
                var (pixels, width, height) = Read(path);
                return await Svc.Texture.CreateFromRawAsync(RawImageSpecification.Bgra32(width, height), pixels, "Dellow.Thumbnail").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"No small picture of '{path}': {ex.Message}");
                return null;
            }
        });

    /// <summary> Windows only unpacks as much of a photo as a small one needs, which is a lot faster than all of it. </summary>
    internal static unsafe (byte[] Pixels, int Width, int Height) Read(string path)
    {
        using ComPtr<IWICImagingFactory> factory = default;
        var classId = CLSID.CLSID_WICImagingFactory;
        Marshal.ThrowExceptionForHR(CoCreateInstance(&classId, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IWICImagingFactory>(),
            (void**)factory.GetAddressOf()));
        using ComPtr<IWICBitmapDecoder> decoder = default;
        fixed (char* file = path)
            Marshal.ThrowExceptionForHR(factory.Get()->CreateDecoderFromFilename(file, null, GENERIC_READ,
                WICDecodeOptions.WICDecodeMetadataCacheOnDemand, decoder.GetAddressOf()));
        using ComPtr<IWICBitmapFrameDecode> frame = default;
        Marshal.ThrowExceptionForHR(decoder.Get()->GetFrame(0, frame.GetAddressOf()));
        uint fullWidth, fullHeight;
        Marshal.ThrowExceptionForHR(frame.Get()->GetSize(&fullWidth, &fullHeight));
        var scale = Math.Min(1f, (float)Size / Math.Max(fullWidth, fullHeight));
        var width = Math.Max(1, (int)MathF.Round(fullWidth * scale));
        var height = Math.Max(1, (int)MathF.Round(fullHeight * scale));

        using ComPtr<IWICBitmapScaler> scaler = default;
        Marshal.ThrowExceptionForHR(factory.Get()->CreateBitmapScaler(scaler.GetAddressOf()));
        Marshal.ThrowExceptionForHR(scaler.Get()->Initialize((IWICBitmapSource*)frame.Get(), (uint)width, (uint)height,
            WICBitmapInterpolationMode.WICBitmapInterpolationModeFant));
        using ComPtr<IWICFormatConverter> converter = default;
        Marshal.ThrowExceptionForHR(factory.Get()->CreateFormatConverter(converter.GetAddressOf()));
        var format = GUID.GUID_WICPixelFormat32bppBGRA;
        Marshal.ThrowExceptionForHR(converter.Get()->Initialize((IWICBitmapSource*)scaler.Get(), &format,
            WICBitmapDitherType.WICBitmapDitherTypeNone, null, 0, WICBitmapPaletteType.WICBitmapPaletteTypeCustom));
        var pixels = new byte[width * height * 4];
        fixed (byte* start = pixels)
            Marshal.ThrowExceptionForHR(converter.Get()->CopyPixels(null, (uint)width * 4, (uint)pixels.Length, start));
        return (pixels, width, height);
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
            DisposeWhenLoaded(entry);
        _entries.Clear();
    }
}
