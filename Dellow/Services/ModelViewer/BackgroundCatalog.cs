using System.Threading;
using Dalamud.Interface.Textures;
using Lumina.Excel.Sheets;
using TerraFX.Interop.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary> A picture of the game that can be behind the model. </summary>
/// <param name="Path"> The path of the picture in the game. </param>
/// <param name="ThumbnailPath"> The path of a smaller version, or of the same picture. </param>
public sealed record BackgroundPicture(string Name, string Group, string Path, string ThumbnailPath);

/// <summary> Finds and reads what can be behind the model. Can be used from any thread. </summary>
public sealed class BackgroundCatalog
{
    private const string PortraitGroup = "Portrait backgrounds";
    private const string LoadingGroup = "Loading screens";
    private const int MaximumPictureSize = 2048;

    public static readonly IReadOnlyList<(string Name, ViewerBackground.Colors Colors)> Gradients =
    [
        ("Studio", new ViewerBackground.Colors(ViewerBackgroundSettings.DefaultTop, ViewerBackgroundSettings.DefaultBottom)),
        ("Light", new ViewerBackground.Colors(new Vector3(0.94f, 0.95f, 0.96f), new Vector3(0.74f, 0.76f, 0.79f))),
        ("Dark", new ViewerBackground.Colors(new Vector3(0.09f, 0.09f, 0.11f), new Vector3(0.02f, 0.02f, 0.03f))),
        ("Warm", new ViewerBackground.Colors(new Vector3(0.93f, 0.68f, 0.5f), new Vector3(0.45f, 0.24f, 0.27f))),
        ("Cool", new ViewerBackground.Colors(new Vector3(0.46f, 0.66f, 0.84f), new Vector3(0.15f, 0.22f, 0.38f))),
        ("Green screen", new ViewerBackground.Colors(new Vector3(0f, 0.69f, 0.25f), new Vector3(0f, 0.69f, 0.25f)))
    ];

    private BackgroundCatalog(IReadOnlyList<BackgroundPicture> pictures, IReadOnlyList<SceneryPlace> places)
    {
        Pictures = pictures;
        Places = places;
    }

    /// <summary> In groups that follow one after another. </summary>
    public IReadOnlyList<BackgroundPicture> Pictures { get; }

    public IReadOnlyList<SceneryPlace> Places { get; }

    public static BackgroundCatalog Read()
        => new([.. TryRead(ReadPortraits), .. TryRead(ReadLoadingScreens)], TryRead(SceneryCatalog.Read));

    public static ViewerBackground ReadGamePicture(string path)
        => new ViewerBackground.Picture(ViewerTexture.Parse(ReadGameFile(path)
                                                            ?? throw new FileNotFoundException("The picture is missing in the game.")));

    public static async Task<ViewerBackground> ReadPictureFileAsync(string path, CancellationToken token)
    {
        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        using var wrap = await Svc.Texture.CreateFromImageAsync(bytes, "Dellow.ViewerBackground", token).ConfigureAwait(false);
        var scale = Math.Min(1f, (float)MaximumPictureSize / Math.Max(wrap.Width, wrap.Height));
        var (specification, data) = await Svc.TextureReadback.GetRawImageAsync(wrap, new TextureModificationArgs
        {
            MakeOpaque = true,
            DxgiFormat = (int)DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            NewWidth = Math.Max(1, (int)(wrap.Width * scale)),
            NewHeight = Math.Max(1, (int)(wrap.Height * scale))
        }, true, token).ConfigureAwait(false);
        return new ViewerBackground.Picture(CreateTexture(data, specification.Width, specification.Height, specification.Pitch));
    }

    public static ViewerBackground ReadPlace(SceneryPlace place, CancellationToken token)
        => new ViewerBackground.Place(new SceneryReader(ReadGameFile).Read(place, token));

    private static byte[]? ReadGameFile(string path)
        => Svc.Data.FileExists(path) ? Svc.Data.GetFile(path)?.Data : null;

    /// <summary> One list that fails, for example after an update of the game, does not take the others with it. </summary>
    private static IReadOnlyList<T> TryRead<T>(Func<IReadOnlyList<T>> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] A list of backgrounds could not be read: {ex}");
            return [];
        }
    }

    private static IReadOnlyList<BackgroundPicture> ReadPortraits()
    {
        var result = new List<BackgroundPicture>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Svc.Data.GetExcelSheet<BannerBg>().OrderBy(row => row.SortKey).ThenBy(row => row.RowId))
        {
            if (row.Image <= 0 || GetIconPath(row.Image) is not { } path || !known.Add(path))
                continue;

            var name = row.Name.ExtractText();
            result.Add(new BackgroundPicture(name.Length > 0 ? name : $"Background {row.RowId}", PortraitGroup, path,
                row.Icon > 0 ? GetIconPath(row.Icon) ?? path : path));
        }

        return result;
    }

    /// <summary> The large version of an icon, the small one if there is no other, or null without any. </summary>
    private static string? GetIconPath(int id)
    {
        foreach (var isLarge in (bool[])[true, false])
            if (Svc.Texture.TryGetIconPath(new GameIconLookup((uint)id, false, isLarge), out var path)
                && Svc.Data.FileExists(path))
                return path;
        return null;
    }

    private static IReadOnlyList<BackgroundPicture> ReadLoadingScreens()
    {
        var result = new List<BackgroundPicture>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var territory in Svc.Data.GetExcelSheet<TerritoryType>())
        {
            var file = territory.LoadingImage.ValueNullable?.FileName.ExtractText();
            var name = territory.PlaceName.ValueNullable?.Name.ExtractText();
            // Many places share a picture. The first one is usually the open world.
            if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(name) || !known.Add(file))
                continue;

            var path = new[] { $"ui/loadingimage/{file}_hr1.tex", $"ui/loadingimage/{file}.tex" }
                .FirstOrDefault(Svc.Data.FileExists);
            if (path == null)
                continue;

            var count = names[name] = names.GetValueOrDefault(name) + 1;
            result.Add(new BackgroundPicture(count > 1 ? $"{name} ({count})" : name, LoadingGroup, path, path));
        }

        return result.OrderBy(picture => picture.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    /// <summary> Also makes the smaller versions, which keep a large picture smooth in a small window. </summary>
    internal static ViewerTexture CreateTexture(byte[] data, int width, int height, int pitch)
    {
        const int pixelSize = 4;
        var rowSize = width * pixelSize;
        if (width <= 0 || height <= 0 || pitch < rowSize || data.LongLength < (long)pitch * (height - 1) + rowSize)
            throw new InvalidDataException("The picture is incomplete.");

        var current = new byte[rowSize * height];
        for (var y = 0; y < height; ++y)
            data.AsSpan(y * pitch, rowSize).CopyTo(current.AsSpan(y * rowSize));

        var levels = new List<ViewerTexture.Level> { new(current, rowSize) };
        var (levelWidth, levelHeight) = (width, height);
        while (levelWidth > 1 || levelHeight > 1)
        {
            var (nextWidth, nextHeight) = (Math.Max(1, levelWidth / 2), Math.Max(1, levelHeight / 2));
            var next = new byte[nextWidth * nextHeight * pixelSize];
            for (var y = 0; y < nextHeight; ++y)
                for (var x = 0; x < nextWidth; ++x)
                {
                    var (left, top) = (x * 2, y * 2);
                    var (right, bottom) = (Math.Min(left + 1, levelWidth - 1), Math.Min(top + 1, levelHeight - 1));
                    for (var channel = 0; channel < pixelSize; ++channel)
                        next[(y * nextWidth + x) * pixelSize + channel] = (byte)((current[(top * levelWidth + left) * pixelSize + channel]
                            + current[(top * levelWidth + right) * pixelSize + channel]
                            + current[(bottom * levelWidth + left) * pixelSize + channel]
                            + current[(bottom * levelWidth + right) * pixelSize + channel] + 2) / 4);
                }

            levels.Add(new ViewerTexture.Level(next, nextWidth * pixelSize));
            (current, levelWidth, levelHeight) = (next, nextWidth, nextHeight);
        }

        return new ViewerTexture(width, height, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, levels);
    }
}
