using System.Runtime.InteropServices;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Common.Utilities;

/// <param name="Pixels"> Blue, green, red and alpha, without anything at the ends of the rows. </param>
/// <param name="FullLength"> The longer side of the picture in the file. </param>
internal readonly record struct SmallPicture(byte[] Pixels, int Width, int Height, int FullLength)
{
    /// <summary>
    /// Reads a picture file no larger than needed. Windows only unpacks as much of a photo as a small one needs, which is a lot
    /// faster than all of it, and needs nothing of the graphics card.
    /// </summary>
    /// <param name="file"> What is in the file. </param>
    /// <param name="maximum"> The longest that a side can be. Smaller pictures keep their size. </param>
    /// <param name="isOpaque"> Whether nothing of it should be see-through. </param>
    public static unsafe SmallPicture Read(byte[] file, int maximum, bool isOpaque)
    {
        using ComPtr<IWICImagingFactory> factory = default;
        var classId = CLSID.CLSID_WICImagingFactory;
        Marshal.ThrowExceptionForHR(CoCreateInstance(&classId, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IWICImagingFactory>(),
            (void**)factory.GetAddressOf()));
        fixed (byte* content = file)
        {
            using ComPtr<IWICStream> stream = default;
            Marshal.ThrowExceptionForHR(factory.Get()->CreateStream(stream.GetAddressOf()));
            Marshal.ThrowExceptionForHR(stream.Get()->InitializeFromMemory(content, (uint)file.Length));
            using ComPtr<IWICBitmapDecoder> decoder = default;
            Marshal.ThrowExceptionForHR(factory.Get()->CreateDecoderFromStream((IStream*)stream.Get(), null,
                WICDecodeOptions.WICDecodeMetadataCacheOnDemand, decoder.GetAddressOf()));
            using ComPtr<IWICBitmapFrameDecode> frame = default;
            Marshal.ThrowExceptionForHR(decoder.Get()->GetFrame(0, frame.GetAddressOf()));
            uint fullWidth, fullHeight;
            Marshal.ThrowExceptionForHR(frame.Get()->GetSize(&fullWidth, &fullHeight));
            var fullLength = (int)Math.Max(fullWidth, fullHeight);
            var scale = Math.Min(1f, (float)maximum / fullLength);
            var width = Math.Max(1, (int)MathF.Round(fullWidth * scale));
            var height = Math.Max(1, (int)MathF.Round(fullHeight * scale));

            using ComPtr<IWICBitmapScaler> scaler = default;
            var source = (IWICBitmapSource*)frame.Get();
            if (scale < 1f)
            {
                Marshal.ThrowExceptionForHR(factory.Get()->CreateBitmapScaler(scaler.GetAddressOf()));
                Marshal.ThrowExceptionForHR(scaler.Get()->Initialize(source, (uint)width, (uint)height,
                    WICBitmapInterpolationMode.WICBitmapInterpolationModeFant));
                source = (IWICBitmapSource*)scaler.Get();
            }

            using ComPtr<IWICFormatConverter> converter = default;
            Marshal.ThrowExceptionForHR(factory.Get()->CreateFormatConverter(converter.GetAddressOf()));
            var format = GUID.GUID_WICPixelFormat32bppBGRA;
            Marshal.ThrowExceptionForHR(converter.Get()->Initialize(source, &format, WICBitmapDitherType.WICBitmapDitherTypeNone, null, 0,
                WICBitmapPaletteType.WICBitmapPaletteTypeCustom));
            var pixels = new byte[width * height * 4];
            fixed (byte* start = pixels)
                Marshal.ThrowExceptionForHR(converter.Get()->CopyPixels(null, (uint)width * 4, (uint)pixels.Length, start));
            if (isOpaque)
                for (var alpha = 3; alpha < pixels.Length; alpha += 4)
                    pixels[alpha] = byte.MaxValue;
            return new SmallPicture(pixels, width, height, fullLength);
        }
    }
}
