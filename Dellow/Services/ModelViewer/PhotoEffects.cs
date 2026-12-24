using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary> How far away everything in a picture is. </summary>
/// <param name="View"> A shader resource view of the depth, which can have several samples for each pixel. </param>
/// <param name="Near"> The distance of the closest visible point, in meters. </param>
/// <param name="Far"> The distance of the farthest one. Can be infinite if the depth is reversed. </param>
/// <param name="IsReversed"> Whether what is close has large numbers. </param>
/// <param name="End"> The part of the texture that belongs to the picture. </param>
/// <param name="IsDistance"> Whether it simply is the distance in meters. The other numbers do not matter then. </param>
public readonly record struct PhotoDepth(nint View, float Near, float Far, bool IsReversed, Vector2 End, bool IsDistance = false)
{
    /// <summary> For a texture with the distance of every pixel in meters. </summary>
    public static PhotoDepth FromDistances(nint view)
        => new(view, 1f, 2f, false, Vector2.One, true);

    /// <summary> For the depth of the viewer, which never ends. </summary>
    public static PhotoDepth FromViewer(nint view, in ViewerCamera camera)
        => new(view, Vector3.Distance(camera.Position, camera.Target) * 0.02f, float.PositiveInfinity, true, Vector2.One);
}

/// <summary> A picture that becomes a photo. </summary>
/// <param name="View"> A shader resource view of the colors as they are on the screen. </param>
/// <param name="Width"> The size of the picture. It is at the top left if the texture is larger. </param>
/// <param name="FocusDistance"> How far the face is away in meters, for photos without a focus point. </param>
public readonly record struct PhotoInput(nint View, int Width, int Height, PhotoDepth? Depth = null, float FocusDistance = 0f);

/// <summary>
/// Finishes photos on the graphics card. Works with any picture, no matter who drew it, and does not change it. Like the
/// viewer, it leaves the settings of the game as they were. Only use this from the main thread.
/// </summary>
public sealed unsafe class PhotoEffects : IDisposable
{
    private const DXGI_FORMAT PictureFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
    private const DXGI_FORMAT LightFormat = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
    private const int MaximumSize = 16384;
    // As part of the height of the photo.
    private const float MaximumBlur = 0.03f;
    private const float MaximumSharpArea = 0.5f;
    private const float MaximumGlow = 0.9f;

    private enum Slot : uint
    {
        Input,
        Depth,
        DepthMany,
        Focus,
        Circles,
        FarColor,
        NearColor,
        HalfCircles,
        Tiles,
        Source,
        Wider
    }

    [Flags]
    private enum EffectFlags : uint
    {
        LinearInput = 1,
        Blur = 2,
        Glow = 4,
        Light = 8,
        Colors = 16,
        Vignette = 32,
        Filter = 64
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PhotoConstants
    {
        public Vector2 Size;
        public Vector2 Offset;
        public Vector2 DepthScale;
        public Vector2 DepthSize;
        public float DepthNear;
        public float DepthFar;
        public uint DepthKind;
        public uint DepthSamples;
        public float BlurRadius;
        public float SharpArea;
        public float FocusDistance;
        public uint HasFocusPoint;
        public Vector2 FocusPoint;
        public EffectFlags Flags;
        public float Exposure;
        public Vector3 WhiteBalance;
        public float Contrast;
        public Vector3 FilterShadows;
        public float Saturation;
        public Vector3 FilterLights;
        public float FilterStrength;
        public float FilterSaturation;
        public float FilterContrast;
        public float FilterFade;
        public float Vignette;
        public float GlowStrength;
        public Vector3 Unused;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PassConstants
    {
        public Vector2 TargetSize;
        public Vector2 SourceSize;
    }

    private readonly record struct FilterColors(Vector3 Shadows, Vector3 Lights, float Saturation, float Contrast, float Fade);

    /// <summary> A texture that one pass draws and another one reads. </summary>
    private sealed class Target : IDisposable
    {
        public readonly int Width;
        public readonly int Height;
        public ID3D11Texture2D* Texture;
        public ID3D11RenderTargetView* Canvas;
        public ID3D11ShaderResourceView* View;

        public Target(ID3D11Device* device, int width, int height, DXGI_FORMAT format, bool hasLevels = false)
        {
            (Width, Height) = (width, height);
            var description = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                // Zero stands for all of them.
                MipLevels = hasLevels ? 0u : 1u,
                ArraySize = 1,
                Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
                MiscFlags = hasLevels ? (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS : 0u
            };
            try
            {
                ID3D11Texture2D* texture;
                Check(device->CreateTexture2D(&description, null, &texture));
                Texture = texture;
                ID3D11RenderTargetView* canvas;
                Check(device->CreateRenderTargetView((ID3D11Resource*)texture, null, &canvas));
                Canvas = canvas;
                ID3D11ShaderResourceView* view;
                Check(device->CreateShaderResourceView((ID3D11Resource*)texture, null, &view));
                View = view;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public Vector2 Size
            => new(Width, Height);

        public void Dispose()
        {
            Release(ref View);
            Release(ref Canvas);
            Release(ref Texture);
        }
    }

    private sealed class BlurTargets : IDisposable
    {
        public Target? Focus, Circles, FarSource, NearSource, HalfCircles, Tiles, Far, Near;

        public void Dispose()
        {
            foreach (var target in new[] { Focus, Circles, FarSource, NearSource, HalfCircles, Tiles, Far, Near })
                target?.Dispose();
        }
    }

    private sealed class GlowTargets : IDisposable
    {
        public readonly List<Target> Smaller = [];
        public readonly List<Target> Larger = [];

        public void Dispose()
        {
            foreach (var target in Smaller.Concat(Larger))
                target.Dispose();
        }
    }

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _recorder;
    private ID3D11VertexShader* _vertexShader;
    private readonly Dictionary<string, nint> _shaders = [];
    private ID3D11Buffer* _photoConstants;
    private ID3D11Buffer* _passConstants;
    private ID3D11SamplerState* _sampler;
    private ID3D11RasterizerState* _rasterizer;
    private ID3D11DepthStencilState* _depthState;

    private Target? _picture;
    // These are only there while they are used.
    private BlurTargets? _blur;
    private GlowTargets? _glow;

    /// <param name="device"> The Direct3D 11 device of the game. </param>
    public PhotoEffects(nint device)
    {
        if (device == 0)
            throw new InvalidOperationException("The graphics card is not ready yet.");

        try
        {
            ID3D11Device* own;
            Check(((IUnknown*)device)->QueryInterface(__uuidof<ID3D11Device>(), (void**)&own));
            _device = own;
            ID3D11DeviceContext* recorder;
            Check(_device->CreateDeferredContext(0, &recorder));
            _recorder = recorder;
            CreateShaders();
            CreateStates();
            _photoConstants = CreateConstants(sizeof(PhotoConstants));
            _passConstants = CreateConstants(sizeof(PassConstants));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary> The finished photo, for use as an ImGui texture. Zero before the first one. </summary>
    public nint Picture
        => _picture == null ? 0 : (nint)_picture.View;

    /// <summary> The finished photo as a texture. </summary>
    public ID3D11Texture2D* PictureTexture
        => _picture == null ? null : _picture.Texture;

    /// <summary> Smaller than the picture that it was made of, if the frame has another shape. </summary>
    public (int Width, int Height) PictureSize
        => _picture == null ? (0, 0) : (_picture.Width, _picture.Height);

    /// <summary> Makes a new texture for the next photo, so that whoever still uses the last one can keep it. </summary>
    public void ForgetPicture()
        => ReleaseTargets();

    /// <summary> The part of a picture that is in the frame. </summary>
    public static (int X, int Y, int Width, int Height) GetCrop(int width, int height, PhotoFrame frame)
    {
        if (PhotoSettings.GetAspectRatio(frame) == null)
            return (0, 0, width, height);

        var fit = PhotoSettings.FitFrame(new Vector2(width, height), frame);
        // Pictures that were drawn for the frame already are only rounded to whole pixels.
        var cutWidth = width - fit.X < 1f ? width : Math.Max(1, (int)MathF.Round(fit.X));
        var cutHeight = height - fit.Y < 1f ? height : Math.Max(1, (int)MathF.Round(fit.Y));
        return ((width - cutWidth) / 2, (height - cutHeight) / 2, cutWidth, cutHeight);
    }

    /// <summary> Finishes a photo and puts it into <see cref="Picture"/>. </summary>
    /// <remarks> The transparency stays as it was. Without a depth, everything is sharp. </remarks>
    public void Draw(in PhotoInput input, PhotoSettings settings)
    {
        ObjectDisposedException.ThrowIf(_device == null, this);
        if (input.View == 0 || input.Width < 1 || input.Height < 1)
            throw new ArgumentException("There is no picture to make a photo of.");

        settings = settings.GetValid();
        var color = Describe(input.View);
        if (color.Samples != 1)
            throw new ArgumentException("The picture cannot be read.");

        var width = Math.Min(input.Width, color.Width);
        var height = Math.Min(input.Height, color.Height);
        var crop = GetCrop(width, height, settings.Frame);
        if (crop.Width > MaximumSize || crop.Height > MaximumSize)
            throw new ArgumentException("The photo is too large.");

        var constants = CreateConstants(settings, crop);
        if (IsLinear(color.Format))
            constants.Flags |= EffectFlags.LinearInput;
        if (settings.Blur > 0f)
            AddDepth(ref constants, input, settings, width, height);

        if (_picture == null || (_picture.Width, _picture.Height) != (crop.Width, crop.Height))
        {
            ReleaseTargets();
            _picture = new Target(_device, crop.Width, crop.Height, PictureFormat);
        }

        var hasBlur = constants.Flags.HasFlag(EffectFlags.Blur);
        var hasGlow = constants.Flags.HasFlag(EffectFlags.Glow);
        if (hasBlur)
            CreateBlurTargets();
        else
            ForgetBlur();
        if (hasGlow)
            CreateGlowTargets();
        else
            ForgetGlow();

        try
        {
            Record(input, constants, hasBlur, hasGlow);
        }
        catch
        {
            // What was recorded so far must not become part of the next photo.
            _recorder->ClearState();
            ID3D11CommandList* unused;
            if (_recorder->FinishCommandList(false, &unused).SUCCEEDED)
                unused->Release();
            throw;
        }
    }

    public void Dispose()
    {
        ReleaseTargets();
        Release(ref _depthState);
        Release(ref _rasterizer);
        Release(ref _sampler);
        Release(ref _passConstants);
        Release(ref _photoConstants);
        foreach (var shader in _shaders.Values)
            ((ID3D11PixelShader*)shader)->Release();
        _shaders.Clear();
        Release(ref _vertexShader);
        Release(ref _recorder);
        Release(ref _device);
    }

    private void Record(in PhotoInput input, PhotoConstants constants, bool hasBlur, bool hasGlow)
    {
        var context = _recorder;
        context->UpdateSubresource((ID3D11Resource*)_photoConstants, 0, null, &constants, 0, 0);
        var buffers = stackalloc ID3D11Buffer*[] { _photoConstants, _passConstants };
        context->PSSetConstantBuffers(0, 2, buffers);
        fixed (ID3D11SamplerState** sampler = &_sampler)
            context->PSSetSamplers(0, 1, sampler);
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(_vertexShader, null, 0);
        context->RSSetState(_rasterizer);
        context->OMSetDepthStencilState(_depthState, 0);
        context->OMSetBlendState(null, null, uint.MaxValue);

        Bind(Slot.Input, (ID3D11ShaderResourceView*)input.View);
        if (hasBlur)
            DrawBlur(input, constants.DepthSamples > 1);
        if (hasGlow)
            DrawGlow();
        Pass("FinishMain", _picture!.Size, _picture);

        ID3D11CommandList* commands;
        Check(context->FinishCommandList(false, &commands));
        ID3D11DeviceContext* immediate;
        _device->GetImmediateContext(&immediate);
        immediate->ExecuteCommandList(commands, true);
        immediate->Release();
        commands->Release();
    }

    private void DrawBlur(in PhotoInput input, bool hasSamples)
    {
        var blur = _blur!;
        Bind(hasSamples ? Slot.DepthMany : Slot.Depth, (ID3D11ShaderResourceView*)input.Depth!.Value.View);
        var size = _picture!.Size;
        Pass("FocusMain", size, blur.Focus!);
        Bind(Slot.Focus, blur.Focus!.View);
        Pass("CircleMain", size, blur.Circles!);
        Bind(Slot.Circles, blur.Circles!.View);
        Pass("SplitMain", size, blur.FarSource!, blur.NearSource!, blur.HalfCircles!);
        _recorder->GenerateMips(blur.FarSource!.View);
        _recorder->GenerateMips(blur.NearSource!.View);

        Bind(Slot.HalfCircles, blur.HalfCircles!.View);
        var half = blur.HalfCircles.Size;
        Pass("TileMain", half, blur.Tiles!);
        Bind(Slot.Tiles, blur.Tiles!.View);
        Bind(Slot.FarColor, blur.FarSource.View);
        Bind(Slot.NearColor, blur.NearSource.View);
        Pass("FarMain", half, blur.Far!);
        Pass("NearMain", half, blur.Near!);
        Bind(Slot.FarColor, blur.Far!.View);
        Bind(Slot.NearColor, blur.Near!.View);
    }

    private void DrawGlow()
    {
        var (smaller, larger) = (_glow!.Smaller, _glow.Larger);
        Pass("BrightMain", _picture!.Size, smaller[0]);
        for (var i = 1; i < smaller.Count; ++i)
        {
            Bind(Slot.Source, smaller[i - 1].View);
            Pass("SmallerMain", smaller[i - 1].Size, smaller[i]);
        }

        // Back to the first one, which then has the glow of all sizes.
        var wider = smaller[^1];
        for (var i = larger.Count - 1; i >= 0; --i)
        {
            Bind(Slot.Source, smaller[i].View);
            Bind(Slot.Wider, wider.View);
            Pass("LargerMain", wider.Size, larger[i]);
            wider = larger[i];
        }

        Bind(Slot.Wider, wider.View);
    }

    private void Bind(Slot slot, ID3D11ShaderResourceView* view)
        => _recorder->PSSetShaderResources((uint)slot, 1, &view);

    private void Pass(string shader, Vector2 sourceSize, params ReadOnlySpan<Target> targets)
    {
        var context = _recorder;
        var constants = new PassConstants { TargetSize = targets[0].Size, SourceSize = sourceSize };
        context->UpdateSubresource((ID3D11Resource*)_passConstants, 0, null, &constants, 0, 0);
        var canvases = stackalloc ID3D11RenderTargetView*[targets.Length];
        for (var i = 0; i < targets.Length; ++i)
            canvases[i] = targets[i].Canvas;
        context->OMSetRenderTargets((uint)targets.Length, canvases, null);
        var viewport = new D3D11_VIEWPORT { Width = targets[0].Width, Height = targets[0].Height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        context->PSSetShader((ID3D11PixelShader*)_shaders[shader], null, 0);
        // The corners follow from the number of the vertex.
        context->Draw(3, 0);
        context->OMSetRenderTargets(0, null, null);
    }

    private static PhotoConstants CreateConstants(PhotoSettings settings, (int X, int Y, int Width, int Height) crop)
    {
        var flags = (EffectFlags)0;
        if (settings.Exposure != 0f || settings.Warmth != 0f)
            flags |= EffectFlags.Light;
        if (settings.Contrast != 0f || settings.Saturation != 0f)
            flags |= EffectFlags.Colors;
        if (settings.Vignette > 0f)
            flags |= EffectFlags.Vignette;
        if (settings.Glow > 0f)
            flags |= EffectFlags.Glow;
        if (settings.Filter != PhotoFilter.None && settings.FilterStrength > 0f)
            flags |= EffectFlags.Filter;

        var filter = GetColors(settings.Filter);
        return new PhotoConstants
        {
            Size = new Vector2(crop.Width, crop.Height),
            Offset = new Vector2(crop.X, crop.Y),
            BlurRadius = settings.Blur * MaximumBlur * crop.Height,
            SharpArea = settings.SharpArea * MaximumSharpArea,
            Flags = flags,
            Exposure = MathF.Pow(2f, settings.Exposure),
            WhiteBalance = GetWhiteBalance(settings.Warmth),
            Contrast = settings.Contrast,
            Saturation = 1f + settings.Saturation,
            FilterShadows = filter.Shadows,
            FilterLights = filter.Lights,
            FilterSaturation = filter.Saturation,
            FilterContrast = filter.Contrast,
            FilterFade = filter.Fade,
            FilterStrength = settings.FilterStrength,
            Vignette = settings.Vignette,
            GlowStrength = settings.Glow * MaximumGlow
        };
    }

    /// <summary> Gray becomes warmer or colder, but not brighter. </summary>
    private static Vector3 GetWhiteBalance(float warmth)
    {
        var balance = new Vector3(1f + 0.28f * warmth, 1f + 0.02f * warmth, 1f - 0.34f * warmth);
        return balance / Vector3.Dot(balance, new Vector3(0.2126f, 0.7152f, 0.0722f));
    }

    private static FilterColors GetColors(PhotoFilter filter)
        => filter switch
        {
            PhotoFilter.GoldenHour => new FilterColors(new Vector3(0.05f, 0.01f, -0.01f), new Vector3(0.09f, 0.025f, -0.1f), 1.08f, 0.1f, 0f),
            PhotoFilter.CoolNight => new FilterColors(new Vector3(-0.01f, 0.015f, 0.08f), new Vector3(-0.09f, -0.02f, 0.05f), 0.85f, 0.15f, 0f),
            PhotoFilter.SoftPink => new FilterColors(new Vector3(0.06f, 0.02f, 0.05f), new Vector3(0.04f, -0.03f, 0.005f), 0.95f, -0.1f, 0.12f),
            PhotoFilter.Cinema => new FilterColors(new Vector3(-0.03f, 0.025f, 0.05f), new Vector3(0.06f, 0.015f, -0.05f), 0.92f, 0.25f, 0f),
            PhotoFilter.OldFilm => new FilterColors(new Vector3(0.06f, 0.035f, 0.02f), new Vector3(0.02f, -0.01f, -0.12f), 0.65f, 0.05f, 0.18f),
            PhotoFilter.BlackAndWhite => new FilterColors(Vector3.Zero, Vector3.Zero, 0f, 0.2f, 0f),
            _ => new FilterColors(Vector3.Zero, Vector3.Zero, 1f, 0f, 0f)
        };

    /// <summary> Everything stays sharp if the depth cannot be used. </summary>
    private static void AddDepth(ref PhotoConstants constants, in PhotoInput input, PhotoSettings settings, int width, int height)
    {
        if (input.Depth is not { View: not 0 } depth || !(depth.Near > 0f) || !(depth.Far > depth.Near))
            return;

        var isEndless = float.IsInfinity(depth.Far);
        if (isEndless && !depth.IsReversed)
            return;

        var hasDistance = float.IsFinite(input.FocusDistance) && input.FocusDistance > 0f;
        if (settings.FocusPoint == null && !hasDistance)
            return;

        var description = Describe(depth.View);
        if (description.Samples < 1)
            return;

        constants.Flags |= EffectFlags.Blur;
        constants.DepthKind = depth.IsDistance ? 3u : !depth.IsReversed ? 2u : isEndless ? 0u : 1u;
        constants.DepthNear = depth.Near;
        constants.DepthFar = isEndless ? 0f : depth.Far;
        constants.DepthSamples = (uint)description.Samples;
        constants.DepthSize = new Vector2(description.Width, description.Height) * Vector2.Clamp(depth.End, Vector2.Zero, Vector2.One);
        constants.DepthScale = constants.DepthSize / new Vector2(width, height);
        constants.FocusDistance = hasDistance ? input.FocusDistance : 1f;
        constants.HasFocusPoint = settings.FocusPoint == null ? 0u : 1u;
        constants.FocusPoint = settings.FocusPoint ?? Vector2.Zero;
    }

    /// <returns> The number of samples is zero for anything that is not a plain texture. </returns>
    private static (int Width, int Height, DXGI_FORMAT Format, int Samples) Describe(nint view)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC viewDescription;
        ((ID3D11ShaderResourceView*)view)->GetDesc(&viewDescription);
        var hasSamples = viewDescription.ViewDimension == D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2DMS;
        if (!hasSamples && viewDescription.ViewDimension != D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D)
            return default;

        ID3D11Resource* resource;
        ((ID3D11ShaderResourceView*)view)->GetResource(&resource);
        D3D11_TEXTURE2D_DESC description;
        ((ID3D11Texture2D*)resource)->GetDesc(&description);
        resource->Release();
        var level = hasSamples ? 0 : (int)viewDescription.Texture2D.MostDetailedMip;
        return (Math.Max(1, (int)description.Width >> level), Math.Max(1, (int)description.Height >> level), viewDescription.Format,
            // The shader has another texture for more than one.
            hasSamples && description.SampleDesc.Count < 2 ? 0 : (int)description.SampleDesc.Count);
    }

    /// <summary> Reading such a texture changes its colors to amounts of light. </summary>
    private static bool IsLinear(DXGI_FORMAT format)
        => format is DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB
            or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM_SRGB;

    private void CreateBlurTargets()
    {
        if (_blur != null)
            return;

        var (width, height) = (_picture!.Width, _picture.Height);
        var (halfWidth, halfHeight) = (GetHalf(width), GetHalf(height));
        // As large as the largest blur, so that it only reaches the next tile. The setting can change without new targets.
        var tile = Math.Max(4f, MaximumBlur * height / 2f + 1f);
        _blur = new BlurTargets();
        try
        {
            _blur.Focus = new Target(_device, 1, 1, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT);
            _blur.Circles = new Target(_device, width, height, DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT);
            _blur.FarSource = new Target(_device, halfWidth, halfHeight, LightFormat, true);
            _blur.NearSource = new Target(_device, halfWidth, halfHeight, LightFormat, true);
            _blur.HalfCircles = new Target(_device, halfWidth, halfHeight, DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT);
            _blur.Tiles = new Target(_device, Math.Max(1, (int)(halfWidth / tile)), Math.Max(1, (int)(halfHeight / tile)),
                DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT);
            _blur.Far = new Target(_device, halfWidth, halfHeight, LightFormat);
            _blur.Near = new Target(_device, halfWidth, halfHeight, LightFormat);
        }
        catch
        {
            ForgetBlur();
            throw;
        }
    }

    private void CreateGlowTargets()
    {
        if (_glow != null)
            return;

        _glow = new GlowTargets();
        try
        {
            var (width, height) = (GetHalf(_picture!.Width), GetHalf(_picture.Height));
            // The last one is about as small for every photo, so that the glow reaches equally far.
            while (true)
            {
                _glow.Smaller.Add(new Target(_device, width, height, LightFormat));
                if (Math.Min(width, height) < 12)
                    break;

                _glow.Larger.Add(new Target(_device, width, height, LightFormat));
                (width, height) = (GetHalf(width), GetHalf(height));
            }
        }
        catch
        {
            ForgetGlow();
            throw;
        }
    }

    private static int GetHalf(int size)
        => Math.Max(1, (size + 1) / 2);

    private void ForgetBlur()
    {
        _blur?.Dispose();
        _blur = null;
    }

    private void ForgetGlow()
    {
        _glow?.Dispose();
        _glow = null;
    }

    private void ReleaseTargets()
    {
        ForgetBlur();
        ForgetGlow();
        _picture?.Dispose();
        _picture = null;
    }

    private void CreateShaders()
    {
        using var stream = typeof(PhotoEffects).Assembly.GetManifestResourceStream("PhotoEffects.hlsl")
                           ?? throw new InvalidOperationException("The photo effects are missing.");
        using var reader = new StreamReader(stream);
        var source = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        using (var code = Compile(source, "FullMain", "vs_5_0"))
        {
            ID3D11VertexShader* shader;
            Check(_device->CreateVertexShader(code.Get()->GetBufferPointer(), code.Get()->GetBufferSize(), null, &shader));
            _vertexShader = shader;
        }

        foreach (var name in new[]
                 {
                     "FocusMain", "CircleMain", "SplitMain", "TileMain", "FarMain", "NearMain", "BrightMain", "SmallerMain",
                     "LargerMain", "FinishMain"
                 })
        {
            using var code = Compile(source, name, "ps_5_0");
            ID3D11PixelShader* shader;
            Check(_device->CreatePixelShader(code.Get()->GetBufferPointer(), code.Get()->GetBufferSize(), null, &shader));
            _shaders[name] = (nint)shader;
        }
    }

    private static ComPtr<ID3DBlob> Compile(byte[] source, string entryPoint, string target)
    {
        const uint optimize = 1 << 15; // D3DCOMPILE_OPTIMIZATION_LEVEL3
        var result = new ComPtr<ID3DBlob>();
        using var errors = new ComPtr<ID3DBlob>();
        fixed (byte* pointer = source, entry = Encoding.ASCII.GetBytes(entryPoint + '\0'),
               profile = Encoding.ASCII.GetBytes(target + '\0'))
        {
            var status = D3DCompile(pointer, (nuint)source.Length, null, null, null, (sbyte*)entry, (sbyte*)profile, optimize,
                0, result.GetAddressOf(), errors.GetAddressOf());
            if (status.SUCCEEDED)
                return result;

            var message = errors.Get() == null
                ? $"error {(int)status:X8}"
                : Marshal.PtrToStringAnsi((nint)errors.Get()->GetBufferPointer());
            throw new InvalidOperationException($"The photo effects do not work here: {message}");
        }
    }

    private void CreateStates()
    {
        var samplerDescription = D3D11_SAMPLER_DESC.DEFAULT;
        samplerDescription.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        samplerDescription.AddressU = samplerDescription.AddressV = samplerDescription.AddressW =
            D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
        ID3D11SamplerState* sampler;
        Check(_device->CreateSamplerState(&samplerDescription, &sampler));
        _sampler = sampler;

        var rasterizerDescription = D3D11_RASTERIZER_DESC.DEFAULT;
        rasterizerDescription.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        ID3D11RasterizerState* rasterizer;
        Check(_device->CreateRasterizerState(&rasterizerDescription, &rasterizer));
        _rasterizer = rasterizer;

        var depthDescription = D3D11_DEPTH_STENCIL_DESC.DEFAULT;
        depthDescription.DepthEnable = false;
        depthDescription.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        ID3D11DepthStencilState* depthState;
        Check(_device->CreateDepthStencilState(&depthDescription, &depthState));
        _depthState = depthState;
    }

    private ID3D11Buffer* CreateConstants(int size)
    {
        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)size,
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER
        };
        ID3D11Buffer* buffer;
        Check(_device->CreateBuffer(&description, null, &buffer));
        return buffer;
    }

    private static void Release<T>(ref T* pointer) where T : unmanaged
    {
        if (pointer != null)
            ((IUnknown*)pointer)->Release();
        pointer = null;
    }

    private static void Check(HRESULT result)
        => Marshal.ThrowExceptionForHR(result);
}
