using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D2D1;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Services.LookCards;

/// <summary>
/// Draws the card of a look with the parts of Windows for text and pictures. It does not need the game, so it can run on any
/// thread.
/// </summary>
internal sealed unsafe partial class LookCardRenderer : IDisposable
{
    private const float Margin = 48f;
    private const float Gap = 52f;
    private const float TextWidth = 780f;
    private const float ColumnGap = 32f;
    private const float SlotWidth = 116f;
    private const float MinimumHeight = 1100f;
    private const float MinimumPhotoWidth = 680f;
    private const float MaximumPhotoWidth = 1150f;
    private const float PhotoRounding = 20f;
    private const float FooterHeight = 40f;
    // More mods than this are put in two columns, and what does not fit there is only counted.
    private const int ModsPerColumn = 7;
    private const int MaximumMods = 24;
    private const float TitleSize = 50f;
    private const float SmallestTitleSize = 30f;
    private const float LineHeight = 1.33f;
    private const string FontName = "Segoe UI";

    private static readonly Dictionary<LookCardStyle, Palette> Palettes = new()
    {
        [LookCardStyle.Night] = new Palette(0x1A1319, 0x4D3644, 0xF8E9EF, 0xC3A3B1, 0xF07FA8),
        [LookCardStyle.Paper] = new Palette(0xFBF6F1, 0xE0D0C8, 0x33262B, 0x7A6269, 0xB83768),
        [LookCardStyle.Ocean] = new Palette(0x0F1A26, 0x2B4259, 0xE8F2FA, 0x9DB6CB, 0x5FC3E8),
        [LookCardStyle.Forest] = new Palette(0x141C16, 0x34493A, 0xEDF5EC, 0xA9BFAB, 0x8FCB7E)
    };

    private Vector4 Background
        => FromHex(_palette.Background);

    private Vector4 Line
        => FromHex(_palette.Line);

    private Vector4 Text
        => FromHex(_palette.Text);

    private Vector4 MutedText
        => FromHex(_palette.MutedText);

    private Vector4 Accent
        => FromHex(_palette.Accent);

    private readonly Palette _palette;

    private readonly LookCard _card;
    private ComPtr<IWICImagingFactory> _pictures;
    private ComPtr<ID2D1Factory> _shapes;
    private ComPtr<IDWriteFactory> _fonts;
    // Only there while drawing. Without it, the text is only measured.
    private ID2D1RenderTarget* _target;

    private LookCardRenderer(LookCard card)
    {
        _card = card;
        _palette = Palettes.GetValueOrDefault(card.Style, Palettes[LookCardStyle.Night]);
        try
        {
            var pictureClass = CLSID.CLSID_WICImagingFactory;
            ThrowIfFailed(CoCreateInstance(&pictureClass, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IWICImagingFactory>(),
                (void**)_pictures.GetAddressOf()));
            ThrowIfFailed(D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof<ID2D1Factory>(), null,
                (void**)_shapes.GetAddressOf()));
            ThrowIfFailed(DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_ISOLATED, __uuidof<IDWriteFactory>(),
                (IUnknown**)_fonts.GetAddressOf()));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static LookCardPicture Draw(LookCard card)
    {
        using var renderer = new LookCardRenderer(card);
        return renderer.Draw();
    }

    public void Dispose()
    {
        _fonts.Dispose();
        _shapes.Dispose();
        _pictures.Dispose();
    }

    private LookCardPicture Draw()
    {
        var height = MathF.Ceiling(MathF.Max(MinimumHeight, DrawDetails(0f) + FooterHeight + Margin * 2f));
        using var photo = OpenPhoto(_card.PhotoFile);
        uint photoWidth = 0, photoHeight = 0;
        if (photo.Get() != null)
            ThrowIfFailed(photo.Get()->GetSize(&photoWidth, &photoHeight));

        var area = Vector2.Zero;
        if (photoWidth > 0 && photoHeight > 0)
            area = new Vector2(MathF.Round(Math.Clamp((height - Margin * 2f) * photoWidth / photoHeight, MinimumPhotoWidth, MaximumPhotoWidth)),
                height - Margin * 2f);
        var left = area.X > 0f ? Margin + area.X + Gap : Margin;
        var width = left + TextWidth + Margin;
        var photoSource = photo.Get();
        var photoSize = new Vector2(photoWidth, photoHeight);
        return Render((int)width, (int)height, () =>
        {
            if (area.X > 0f)
                DrawPhoto(photoSource, photoSize, new Vector2(Margin), area);
            DrawDetails(left);
            DrawText("Made with Dellow", 20f, MutedText, new Vector2(left, height - Margin - 28f), TextWidth,
                alignment: DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING);
        });
    }

    /// <param name="draw"> Draws on the background of the card. </param>
    private LookCardPicture Render(int width, int height, Action draw)
    {
        using var bitmap = new ComPtr<IWICBitmap>();
        var format = GUID.GUID_WICPixelFormat32bppPBGRA;
        ThrowIfFailed(_pictures.Get()->CreateBitmap((uint)width, (uint)height, &format,
            WICBitmapCreateCacheOption.WICBitmapCacheOnLoad, bitmap.GetAddressOf()));
        using var target = new ComPtr<ID2D1RenderTarget>();
        var properties = new D2D1_RENDER_TARGET_PROPERTIES
        {
            type = D2D1_RENDER_TARGET_TYPE.D2D1_RENDER_TARGET_TYPE_SOFTWARE,
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED
            },
            dpiX = 96f,
            dpiY = 96f
        };
        ThrowIfFailed(_shapes.Get()->CreateWicBitmapRenderTarget(bitmap.Get(), &properties, target.GetAddressOf()));

        _target = target.Get();
        try
        {
            _target->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE.D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
            _target->BeginDraw();
            var background = ToColor(Background);
            _target->Clear(&background);
            draw();
            ThrowIfFailed(_target->EndDraw(null, null));
        }
        finally
        {
            _target = null;
        }

        var pixels = new byte[width * height * 4];
        fixed (byte* data = pixels)
            ThrowIfFailed(bitmap.Get()->CopyPixels(null, (uint)width * 4, (uint)pixels.Length, data));
        return new LookCardPicture(width, height, pixels);
    }

    /// <summary> Writes everything about the look below each other. </summary>
    /// <returns> How high all of it is. </returns>
    private float DrawDetails(float left)
    {
        var y = Margin - 10f;
        // The title can be left out, and should not leave a hole then.
        if (_card.Title.Length > 0)
        {
            // Long names get smaller letters before they are cut off.
            Measure(_card.Title, TitleSize, out var titleWidth, true);
            var titleSize = Math.Clamp(TitleSize * TextWidth / MathF.Max(titleWidth, 1f) * 0.98f, SmallestTitleSize, TitleSize);
            y += DrawText(_card.Title, titleSize, Text, new Vector2(left, y + (TitleSize - titleSize) / 2f), TextWidth, true) + TitleSize
                - titleSize;
        }

        if (_card.Subtitle.Length > 0)
            y += DrawText(_card.Subtitle, 25f, MutedText, new Vector2(left, y + 2f), TextWidth) + 2f;

        if (_card.Note.Length > 0)
            y += DrawText(_card.Note, 25f, Accent, new Vector2(left, y + 4f), TextWidth) + 4f;

        if (_card.Pieces.Count > 0)
        {
            y = DrawHeading("OUTFIT", left, y);
            foreach (var piece in _card.Pieces)
                y = DrawPiece(piece, left, y);
        }

        if (_card.Mods.Count > 0)
            y = DrawMods(left, DrawHeading("MODS AND CREATORS", left, y));
        return y - Margin;
    }

    private float DrawHeading(string text, float left, float y)
    {
        y += 26f;
        FillRectangle(new Vector2(left, y), new Vector2(TextWidth, 2f), Line);
        return y + 18f + DrawText(text, 19f, Accent, new Vector2(left, y + 18f), TextWidth, true) + 8f;
    }

    private float DrawPiece(LookCardPiece piece, float left, float y)
    {
        DrawText(piece.Slot, 21f, MutedText, new Vector2(left, y + 4f), SlotWidth);
        var x = left + SlotWidth;
        y += DrawText(piece.Name, 25f, Text, new Vector2(x, y), TextWidth - SlotWidth);
        if (piece.Dyes.Count > 0)
        {
            const float radius = 9f;
            const float circleWidth = radius * 2f + 9f;
            var room = (TextWidth - SlotWidth - ColumnGap * (piece.Dyes.Count - 1)) / piece.Dyes.Count - circleWidth;
            var height = 0f;
            foreach (var dye in piece.Dyes)
            {
                height = DrawText(dye.Name, 20f, MutedText, new Vector2(x + circleWidth, y), room, out var width);
                FillCircle(new Vector2(x + radius, y + height / 2f + 1f), radius, new Vector4(dye.Color, 1f));
                x += circleWidth + width + ColumnGap;
            }

            y += height;
        }

        return y + 7f;
    }

    private float DrawMods(float left, float top)
    {
        var columns = _card.Mods.Count > ModsPerColumn ? 2 : 1;
        var width = (TextWidth - ColumnGap * (columns - 1)) / columns;
        // The last place says how many are left.
        var count = _card.Mods.Count > MaximumMods ? MaximumMods - 1 : _card.Mods.Count;
        var places = Math.Min(_card.Mods.Count, MaximumMods);
        var rows = (places + columns - 1) / columns;
        var bottom = top;
        for (var column = 0; column < columns; ++column)
        {
            var x = left + column * (width + ColumnGap);
            var y = top;
            for (var index = column * rows; index < Math.Min(places, (column + 1) * rows); ++index)
            {
                if (index == count)
                {
                    y += DrawText($"and {_card.Mods.Count - count} more", 21f, MutedText, new Vector2(x, y), width);
                    continue;
                }

                var mod = _card.Mods[index];
                y += DrawText(mod.Name, 23f, Text, new Vector2(x, y), width);
                // The same height without a creator, so that the columns stay next to each other.
                y += DrawText(mod.Creator.Length > 0 ? $"by {mod.Creator}" : "by an unknown creator", 19f, MutedText, new Vector2(x, y),
                    width) + 7f;
            }

            bottom = MathF.Max(bottom, y);
        }

        return bottom;
    }

    private float DrawText(string text, float size, Vector4 color, Vector2 position, float width, bool isBold = false,
        DWRITE_TEXT_ALIGNMENT alignment = DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING)
        => DrawText(text, size, color, position, width, out _, isBold, alignment);

    private void Measure(string text, float size, out float width, bool isBold)
    {
        var target = _target;
        _target = null;
        DrawText(text, size, Text, Vector2.Zero, float.MaxValue / 4f, out width, isBold);
        _target = target;
    }

    /// <summary> Writes a text and shortens it if it needs too much room. </summary>
    /// <returns> The height of the text. </returns>
    private float DrawText(string text, float size, Vector4 color, Vector2 position, float width, out float textWidth, bool isBold = false,
        DWRITE_TEXT_ALIGNMENT alignment = DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING)
    {
        using var format = new ComPtr<IDWriteTextFormat>();
        fixed (char* font = FontName)
        fixed (char* language = "en-us")
            ThrowIfFailed(_fonts.Get()->CreateTextFormat(font, null,
                isBold ? DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD : DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL,
                DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL, size, language,
                format.GetAddressOf()));
        ThrowIfFailed(format.Get()->SetTextAlignment(alignment));
        ThrowIfFailed(format.Get()->SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP));
        using var dots = new ComPtr<IDWriteInlineObject>();
        ThrowIfFailed(_fonts.Get()->CreateEllipsisTrimmingSign(format.Get(), dots.GetAddressOf()));
        var trimming = new DWRITE_TRIMMING { granularity = DWRITE_TRIMMING_GRANULARITY.DWRITE_TRIMMING_GRANULARITY_CHARACTER };
        ThrowIfFailed(format.Get()->SetTrimming(&trimming, dots.Get()));

        text = text.ReplaceLineEndings(" ");
        using var layout = new ComPtr<IDWriteTextLayout>();
        fixed (char* letters = text)
            ThrowIfFailed(_fonts.Get()->CreateTextLayout(letters, (uint)text.Length, format.Get(), width, size * LineHeight * 1.5f,
                layout.GetAddressOf()));
        DWRITE_TEXT_METRICS metrics;
        ThrowIfFailed(layout.Get()->GetMetrics(&metrics));
        textWidth = MathF.Min(metrics.width, width);
        if (_target != null)
        {
            using var brush = CreateBrush(color);
            _target->DrawTextLayout(new D2D_POINT_2F(position.X, position.Y), layout.Get(), (ID2D1Brush*)brush.Get(),
                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }

        // Fonts for other languages are higher, but the lines should not jump.
        return MathF.Round(size * LineHeight);
    }

    private void FillRectangle(Vector2 position, Vector2 size, Vector4 color)
    {
        if (_target == null)
            return;

        using var brush = CreateBrush(color);
        var rectangle = new D2D_RECT_F(position.X, position.Y, position.X + size.X, position.Y + size.Y);
        _target->FillRectangle(&rectangle, (ID2D1Brush*)brush.Get());
    }

    private void FillCircle(Vector2 middle, float radius, Vector4 color)
    {
        if (_target == null)
            return;

        using var brush = CreateBrush(color);
        // Dark dyes would not be visible on the dark card without an edge.
        using var edge = CreateBrush(MutedText);
        var circle = new D2D1_ELLIPSE(new D2D_POINT_2F(middle.X, middle.Y), radius, radius);
        _target->FillEllipse(&circle, (ID2D1Brush*)brush.Get());
        _target->DrawEllipse(&circle, (ID2D1Brush*)edge.Get(), 1.5f, null);
    }

    private ComPtr<ID2D1SolidColorBrush> CreateBrush(Vector4 color)
    {
        var result = new ComPtr<ID2D1SolidColorBrush>();
        var value = ToColor(color);
        ThrowIfFailed(_target->CreateSolidColorBrush(&value, null, result.GetAddressOf()));
        return result;
    }

    /// <summary> Empty without a photo, also if its file is damaged. </summary>
    private ComPtr<IWICBitmapSource> OpenPhoto(string? file)
    {
        try
        {
            return ReadPhoto(file);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The photo '{file}' cannot be read, so the card is made without it: {ex.Message}");
            return default;
        }
    }

    private ComPtr<IWICBitmapSource> ReadPhoto(string? file)
    {
        var result = new ComPtr<IWICBitmapSource>();
        if (file == null || !File.Exists(file))
            return result;

        using var decoder = new ComPtr<IWICBitmapDecoder>();
        using var frame = new ComPtr<IWICBitmapFrameDecode>();
        // The file must not stay open, since the photo can be changed at any time.
        var bytes = File.ReadAllBytes(file);
        using var stream = new ComPtr<IWICStream>();
        ThrowIfFailed(_pictures.Get()->CreateStream(stream.GetAddressOf()));
        fixed (byte* data = bytes)
        {
            ThrowIfFailed(stream.Get()->InitializeFromMemory(data, (uint)bytes.Length));
            ThrowIfFailed(_pictures.Get()->CreateDecoderFromStream((IStream*)stream.Get(), null,
                WICDecodeOptions.WICDecodeMetadataCacheOnDemand, decoder.GetAddressOf()));
            ThrowIfFailed(decoder.Get()->GetFrame(0, frame.GetAddressOf()));
            // Reads all of it now, while the bytes stay in their place.
            using var copy = new ComPtr<IWICBitmap>();
            ThrowIfFailed(_pictures.Get()->CreateBitmapFromSource((IWICBitmapSource*)frame.Get(),
                WICBitmapCreateCacheOption.WICBitmapCacheOnLoad, copy.GetAddressOf()));
            result.Attach((IWICBitmapSource*)copy.Detach());
        }

        return result;
    }

    /// <summary> Fills an area with the photo and cuts off what does not fit. </summary>
    private void DrawPhoto(IWICBitmapSource* photo, Vector2 photoSize, Vector2 position, Vector2 area)
    {
        var scale = MathF.Max(area.X / photoSize.X, area.Y / photoSize.Y);
        var size = new Vector2(MathF.Max(area.X, MathF.Round(photoSize.X * scale)), MathF.Max(area.Y, MathF.Round(photoSize.Y * scale)));
        using var scaler = new ComPtr<IWICBitmapScaler>();
        ThrowIfFailed(_pictures.Get()->CreateBitmapScaler(scaler.GetAddressOf()));
        ThrowIfFailed(scaler.Get()->Initialize(photo, (uint)size.X, (uint)size.Y,
            WICBitmapInterpolationMode.WICBitmapInterpolationModeFant));
        using var converter = new ComPtr<IWICFormatConverter>();
        ThrowIfFailed(_pictures.Get()->CreateFormatConverter(converter.GetAddressOf()));
        var format = GUID.GUID_WICPixelFormat32bppPBGRA;
        ThrowIfFailed(converter.Get()->Initialize((IWICBitmapSource*)scaler.Get(), &format,
            WICBitmapDitherType.WICBitmapDitherTypeNone, null, 0, WICBitmapPaletteType.WICBitmapPaletteTypeCustom));
        using var bitmap = new ComPtr<ID2D1Bitmap>();
        ThrowIfFailed(_target->CreateBitmapFromWicBitmap((IWICBitmapSource*)converter.Get(), null, bitmap.GetAddressOf()));

        using var brush = new ComPtr<ID2D1BitmapBrush>();
        ThrowIfFailed(_target->CreateBitmapBrush(bitmap.Get(), null, null, brush.GetAddressOf()));
        // Faces are closer to the top than to the bottom.
        var start = position - (size - area) * new Vector2(0.5f, 0.3f);
        var transform = new D2D_MATRIX_3X2_F(1f, 0f, 0f, 1f, MathF.Round(start.X), MathF.Round(start.Y));
        brush.Get()->SetTransform(&transform);
        var frame = new D2D1_ROUNDED_RECT(new D2D_RECT_F(position.X, position.Y, position.X + area.X, position.Y + area.Y),
            PhotoRounding, PhotoRounding);
        _target->FillRoundedRectangle(&frame, (ID2D1Brush*)brush.Get());
    }

    /// <summary> Colors with red, green and blue as one byte each. </summary>
    private sealed record Palette(uint Background, uint Line, uint Text, uint MutedText, uint Accent);

    private static DXGI_RGBA ToColor(Vector4 color)
        => new(color.X, color.Y, color.Z, color.W);

    private static Vector4 FromHex(uint color)
        => new((color >> 16) / 255f, ((color >> 8) & 0xFF) / 255f, (color & 0xFF) / 255f, 1f);

    private static void ThrowIfFailed(HRESULT result)
        => Marshal.ThrowExceptionForHR(result);
}
