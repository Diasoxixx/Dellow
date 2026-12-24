using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary> A picture that is not on the graphics card anymore. </summary>
/// <param name="Pixels"> Blue, green, red and opacity for each pixel, from the top left. </param>
public sealed record RenderedPhoto(byte[] Pixels, int Width, int Height);

/// <summary>
/// The way from the light of the scene to the picture. The scene is drawn with four samples for each pixel, joined into a
/// larger picture with the full range of light, and goes through a list of passes. Without enough memory for that, the
/// scene is drawn directly into the picture.
/// </summary>
public sealed unsafe partial class ModelRenderer
{
    private const DXGI_FORMAT LightFormat = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
    private const DXGI_FORMAT DetailsFormat = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM;
    private const DXGI_FORMAT OcclusionFormat = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM;
    private const uint SampleCount = 4;
    private const int PostViewSlot = 4;
    private const int PostSettingsSlot = 5;
    private const int PostColorSlot = 16;
    private const int PostDepthSlot = 17;
    private const int PostDetailsSlot = 18;
    private const int PostFirstSlot = 19;
    private const int PostSecondSlot = 20;
    private const int PostSettingsCount = 4;
    // More pixels than the picture has make hair and shiny edges calm. Large windows have enough of their own.
    private const int MaximumScenePixels = 2_000_000;
    private const int MaximumPhotoScenePixels = 20_000_000;
    private const int MaximumSceneSize = 8192;
    // Larger photos are put together from parts of this size, because four samples need a lot of memory.
    private const int PhotoTileSize = 1024;
    private const float OcclusionStrength = 0.65f;
    private const float GlowStrength = 0.5f;

    public const int MaximumPhotoSize = 4096;

    /// <summary> Where in the chain a pass gets the colors. </summary>
    private enum PostStage
    {
        /// <summary> Linear light, which can be brighter than one. </summary>
        Light,

        /// <summary> Colors as they look on the screen, from zero to one. </summary>
        Screen
    }

    /// <summary>
    /// A pass over the whole picture. The shader reads PostColor, PostDepth and PostDetails, and returns the new color.
    /// The opacity is multiplied into the colors.
    /// </summary>
    /// <param name="EntryPoint"> The pixel shader, which gets a ScreenInput. </param>
    /// <param name="Source"> The name of the embedded file that has it. It can use everything in Post.hlsl. </param>
    /// <param name="GetSettings"> Up to four values for PostValues, or null to leave the pass out of this picture. </param>
    private sealed record PostPass(PostStage Stage, string EntryPoint, string Source, Func<PostScene, Vector4[]?> GetSettings)
    {
        /// <summary> Owned by the renderer. Not there before the first use, and zero if it does not work here. </summary>
        public nint? Shader { get; set; }
    }

    /// <summary> What a pass may need to know about the picture. </summary>
    /// <param name="PixelScale"> How many pixels of the scene are in one of the picture, to one side. </param>
    private readonly record struct PostScene(int Width, int Height, float PixelScale, ViewerCamera Camera);

    [StructLayout(LayoutKind.Sequential)]
    private struct PostViewConstants
    {
        public Vector2 Size;
        public Vector2 Texel;
        public Vector2 Edge;
        public float Near;
        public float Scale;
        public Vector2 TileStart;
        public Vector2 Unused;
        public Vector4 Right;
        public Vector4 Up;
        public Vector4 Backward;
    }

    private struct PostResources
    {
        public ComPtr<ID3D11PixelShader> Resolve;
        public ComPtr<ID3D11PixelShader> Occlusion;
        public ComPtr<ID3D11PixelShader> SmoothOcclusion;
        public ComPtr<ID3D11PixelShader> Glow;
        public ComPtr<ID3D11PixelShader> Shrink;
        public ComPtr<ID3D11PixelShader> Spread;
        public ComPtr<ID3D11PixelShader> JoinGlow;
        public ComPtr<ID3D11PixelShader> Combine;
        public ComPtr<ID3D11PixelShader> ToneMap;
        public ComPtr<ID3D11PixelShader> PictureOut;
        public ComPtr<ID3D11Buffer> View;
        public ComPtr<ID3D11Buffer> Settings;

        public void Dispose()
        {
            Settings.Dispose();
            View.Dispose();
            PictureOut.Dispose();
            ToneMap.Dispose();
            Combine.Dispose();
            JoinGlow.Dispose();
            Spread.Dispose();
            Shrink.Dispose();
            Glow.Dispose();
            SmoothOcclusion.Dispose();
            Occlusion.Dispose();
            Resolve.Dispose();
        }
    }

    /// <summary> A texture that is drawn to, and read after that. </summary>
    private sealed class Layer : IDisposable
    {
        public int Width { get; }
        public int Height { get; }
        public ID3D11Texture2D* Texture { get; private set; }
        public ID3D11RenderTargetView* Target { get; private set; }
        public ID3D11DepthStencilView* DepthTarget { get; private set; }
        public ID3D11ShaderResourceView* View { get; private set; }

        /// <param name="isReadable"> Not all graphics cards can read samples of colors for the screen. </param>
        public Layer(ID3D11Device* device, int width, int height, DXGI_FORMAT format, uint samples = 1, bool isDepth = false,
            bool isReadable = true)
        {
            (Width, Height) = (width, height);
            var use = isDepth ? D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL : D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET;
            if (isReadable)
                use |= D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
            var description = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = isDepth ? ShadowFormat : format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = samples },
                BindFlags = (uint)use
            };
            try
            {
                ID3D11Texture2D* texture;
                Check(device->CreateTexture2D(&description, null, &texture));
                Texture = texture;
                if (isDepth)
                {
                    var targetDescription = new D3D11_DEPTH_STENCIL_VIEW_DESC
                    {
                        Format = DepthFormat,
                        ViewDimension = samples > 1
                            ? D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2DMS
                            : D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D
                    };
                    ID3D11DepthStencilView* depth;
                    Check(device->CreateDepthStencilView((ID3D11Resource*)texture, &targetDescription, &depth));
                    DepthTarget = depth;
                }
                else
                {
                    ID3D11RenderTargetView* target;
                    Check(device->CreateRenderTargetView((ID3D11Resource*)texture, null, &target));
                    Target = target;
                }

                if (!isReadable)
                    return;

                var viewDescription = new D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = isDepth ? ShadowViewFormat : format,
                    ViewDimension = samples > 1
                        ? D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2DMS
                        : D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D
                };
                if (samples == 1)
                    viewDescription.Texture2D.MipLevels = 1;
                ID3D11ShaderResourceView* view;
                Check(device->CreateShaderResourceView((ID3D11Resource*)texture, &viewDescription, &view));
                View = view;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (View != null)
                View->Release();
            if (DepthTarget != null)
                DepthTarget->Release();
            if (Target != null)
                Target->Release();
            if (Texture != null)
                Texture->Release();
            View = null;
            DepthTarget = null;
            Target = null;
            Texture = null;
        }
    }

    /// <summary> Everything that a picture of one size is drawn to. </summary>
    private sealed class PictureTargets : IDisposable
    {
        private readonly List<Layer> _layers = [];

        public int Width { get; }
        public int Height { get; }
        public int SceneWidth { get; }
        public int SceneHeight { get; }
        public bool IsPlain { get; }
        public Layer Canvas { get; }
        public Layer Depth { get; }
        public Layer Picture { get; }

        // Not there if the picture is plain.
        public Layer? Details { get; }
        public Layer SceneColor { get; private set; } = null!;
        public Layer SceneSwap { get; private set; } = null!;
        public Layer SceneDepth { get; } = null!;
        public Layer SceneDetails { get; } = null!;
        public Layer Occlusion { get; } = null!;
        public Layer OcclusionSwap { get; } = null!;
        public Layer Glow { get; } = null!;
        public Layer GlowSwap { get; } = null!;
        public Layer WideGlow { get; } = null!;
        public Layer WideGlowSwap { get; } = null!;

        /// <param name="scale"> How many pixels the scene has for each one of the picture, to one side. </param>
        /// <param name="tileSize"> The largest part of the scene that is drawn at once. </param>
        public PictureTargets(ID3D11Device* device, int width, int height, bool isPlain, float scale, int tileSize)
        {
            (Width, Height, IsPlain) = (width, height, isPlain);
            (SceneWidth, SceneHeight) = isPlain ? (width, height) : ((int)MathF.Ceiling(width * scale), (int)MathF.Ceiling(height * scale));
            var (tileWidth, tileHeight) = (Math.Min(SceneWidth, tileSize), Math.Min(SceneHeight, tileSize));
            try
            {
                // Every device with Direct3D 11 supports four samples for each pixel.
                Canvas = Add(new Layer(device, tileWidth, tileHeight, isPlain ? ColorFormat : LightFormat, SampleCount,
                    isReadable: !isPlain));
                Depth = Add(new Layer(device, tileWidth, tileHeight, DepthFormat, SampleCount, true, !isPlain));
                Picture = Add(new Layer(device, width, height, ColorFormat));
                if (isPlain)
                    return;

                Details = Add(new Layer(device, tileWidth, tileHeight, DetailsFormat, SampleCount));
                SceneColor = Add(new Layer(device, SceneWidth, SceneHeight, LightFormat));
                SceneSwap = Add(new Layer(device, SceneWidth, SceneHeight, LightFormat));
                SceneDepth = Add(new Layer(device, SceneWidth, SceneHeight, ShadowViewFormat));
                SceneDetails = Add(new Layer(device, SceneWidth, SceneHeight, DetailsFormat));
                Occlusion = Add(new Layer(device, SceneWidth, SceneHeight, OcclusionFormat));
                OcclusionSwap = Add(new Layer(device, SceneWidth, SceneHeight, OcclusionFormat));
                Glow = AddSmall(4);
                GlowSwap = AddSmall(4);
                WideGlow = AddSmall(16);
                WideGlowSwap = AddSmall(16);
            }
            catch
            {
                Dispose();
                throw;
            }

            return;

            Layer AddSmall(int part)
                => Add(new Layer(device, (SceneWidth + part - 1) / part, (SceneHeight + part - 1) / part, LightFormat));
        }

        private Layer Add(Layer layer)
        {
            _layers.Add(layer);
            return layer;
        }

        /// <summary> What was just written is what the next pass reads. </summary>
        public void Swap()
            => (SceneColor, SceneSwap) = (SceneSwap, SceneColor);

        public void Dispose()
        {
            foreach (var layer in _layers)
                layer.Dispose();
            _layers.Clear();
        }
    }

    // Applied in this order, within their stage.
    private readonly List<PostPass> _postPasses = [];
    private PictureTargets? _targets;
    // False if this graphics card, or its memory, only allows the plain way.
    private bool _hasLight = true;

    /// <summary> Whether the picture has the full range of light, ambient occlusion and the other passes. </summary>
    public bool HasLight
        => _hasLight;

    /// <summary> Leaves out what is behind the model, for photos and pictures with an opacity. Does nothing for a place. </summary>
    public bool HidesBackground { get; set; }

    /// <summary> Adds the passes of other parts of the renderer with <see cref="_postPasses"/>. </summary>
    partial void AddPostPasses();

    private static float GetSceneScale(int width, int height, int maximumPixels)
    {
        foreach (var scale in (ReadOnlySpan<float>)[2f, 1.5f])
            if (width * (long)height * scale * scale <= maximumPixels && Math.Max(width, height) * scale <= MaximumSceneSize)
                return scale;
        return 1f;
    }

    /// <summary> Prepares the targets for the window. </summary>
    private void CreateTargets(int width, int height)
    {
        ReleaseTargets();
        var device = Own.Device.Get();
        if (_hasLight)
            try
            {
                _targets = new PictureTargets(device, width, height, false, GetSceneScale(width, height, MaximumScenePixels),
                    int.MaxValue);
                return;
            }
            catch (Exception ex)
            {
                UsePlainPicture(ex);
            }

        _targets = new PictureTargets(device, width, height, true, 1f, int.MaxValue);
    }

    private void ReleaseTargets()
    {
        _targets?.Dispose();
        _targets = null;
    }

    private void UsePlainPicture(Exception reason)
    {
        PluginLog.Warning($"[Viewer] Drawing without the full range of light: {reason.Message}");
        _hasLight = false;
        CreateShaders();
        CreateBackgroundShaders();
    }

    /// <summary>
    /// Draws one picture that can be much larger than the window. <see cref="Picture"/> stays as it is, and the memory on the
    /// graphics card is given back. This waits for the graphics card.
    /// </summary>
    public RenderedPhoto DrawPhoto(int width, int height, in ViewerCamera camera)
    {
        width = Math.Clamp(width, 1, MaximumPhotoSize);
        height = Math.Clamp(height, 1, MaximumPhotoSize);
        using var targets = CreatePhotoTargets(width, height);
        Draw(targets, camera);
        return ReadPhoto(targets.Picture);
    }

    /// <summary>
    /// The same, but without leaving the graphics card. The picture and how far away everything in it is (zero if that is not
    /// known) are only there during the call.
    /// </summary>
    public void DrawPhoto(int width, int height, in ViewerCamera camera, Action<nint, nint> use)
    {
        using var targets = CreatePhotoTargets(Math.Clamp(width, 1, MaximumPhotoSize), Math.Clamp(height, 1, MaximumPhotoSize));
        Draw(targets, camera);
        use((nint)targets.Picture.View, GetDistances(targets));
    }

    /// <summary> How far away everything in the drawn picture is in meters, as a texture. Zero if that is not known. </summary>
    public nint Distances
        => _targets == null ? 0 : GetDistances(_targets);

    private static nint GetDistances(PictureTargets targets)
        => targets.IsPlain ? 0 : (nint)targets.SceneDepth.View;

    private PictureTargets CreatePhotoTargets(int width, int height)
    {
        var device = Own.Device.Get();
        if (!_hasLight)
            return new PictureTargets(device, width, height, true, 1f, int.MaxValue);

        var scale = GetSceneScale(width, height, MaximumPhotoScenePixels);
        try
        {
            return new PictureTargets(device, width, height, false, scale, PhotoTileSize);
        }
        catch (Exception) when (scale > 1f)
        {
            // Still as large, only with slightly rougher edges.
            return new PictureTargets(device, width, height, false, 1f, PhotoTileSize);
        }
    }

    private RenderedPhoto ReadPhoto(Layer picture)
    {
        D3D11_TEXTURE2D_DESC description;
        picture.Texture->GetDesc(&description);
        description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        description.BindFlags = 0;
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        using var copy = new ComPtr<ID3D11Texture2D>();
        Check(Own.Device.Get()->CreateTexture2D(&description, null, copy.GetAddressOf()));
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        Own.Device.Get()->GetImmediateContext(immediate.GetAddressOf());
        var context = immediate.Get();
        var resource = (ID3D11Resource*)copy.Get();
        context->CopyResource(resource, (ID3D11Resource*)picture.Texture);
        D3D11_MAPPED_SUBRESOURCE contents;
        Check(context->Map(resource, 0, D3D11_MAP.D3D11_MAP_READ, 0, &contents));
        try
        {
            var rowSize = picture.Width * 4;
            var pixels = new byte[rowSize * picture.Height];
            for (var y = 0; y < picture.Height; ++y)
                new ReadOnlySpan<byte>((byte*)contents.pData + (nint)y * (nint)contents.RowPitch, rowSize)
                    .CopyTo(pixels.AsSpan(y * rowSize));
            return new RenderedPhoto(pixels, picture.Width, picture.Height);
        }
        finally
        {
            context->Unmap(resource, 0);
        }
    }

    /// <summary> Joins the samples of the part of the scene that was just drawn. </summary>
    private void ResolveScene(ID3D11DeviceContext* context, PictureTargets targets, in PostViewConstants view, int left, int top)
    {
        SetPostView(context, view, targets.SceneWidth, targets.SceneHeight, targets, new Vector2(left, top));
        var outputs = stackalloc ID3D11RenderTargetView*[]
        {
            targets.SceneColor.Target, targets.SceneDepth.Target, targets.SceneDetails.Target
        };
        context->OMSetRenderTargets(3, outputs, null);
        var viewport = new D3D11_VIEWPORT { Width = targets.SceneWidth, Height = targets.SceneHeight, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        // Only this part, since the shader would read outside of the canvas everywhere else.
        var part = new RECT(left, top, Math.Min(left + targets.Canvas.Width, targets.SceneWidth),
            Math.Min(top + targets.Canvas.Height, targets.SceneHeight));
        context->RSSetScissorRects(1, &part);
        StartPostPasses(context);
        context->RSSetState(Own.Background.PartOnly.Get());
        SetPostInputs(context, targets.Canvas.View, targets.Depth.View, targets.Details!.View);
        context->PSSetShader(Own.Post.Resolve.Get(), null, 0);
        context->Draw(3, 0);
        ReleasePostInputs(context);
        context->OMSetRenderTargets(0, null, null);
    }

    /// <summary> Everything between the light of the scene and the picture. </summary>
    private void DrawPostPasses(ID3D11DeviceContext* context, PictureTargets targets, in PostViewConstants view,
        in ViewerCamera camera)
    {
        ref var own = ref Own.Post;
        var (width, height) = (targets.SceneWidth, targets.SceneHeight);
        StartPostPasses(context);
        SetPostView(context, view, width, height, targets, Vector2.Zero);

        SetPostSettings(context, new Vector4(0.8f, 0.35f, 0f, 0f));
        DrawPostPass(context, own.Occlusion.Get(), targets.Occlusion, targets);
        SetPostSettings(context, new Vector4(1f, 0f, 0f, 0f));
        DrawPostPass(context, own.SmoothOcclusion.Get(), targets.OcclusionSwap, targets, targets.Occlusion);
        SetPostSettings(context, new Vector4(0f, 1f, 0f, 0f));
        DrawPostPass(context, own.SmoothOcclusion.Get(), targets.Occlusion, targets, targets.OcclusionSwap);

        var hasGlow = _materials.Exists(material => material.IsGlowing);
        if (hasGlow)
            DrawGlow(context, targets, view);

        SetPostSettings(context, new Vector4(OcclusionStrength, hasGlow ? GlowStrength : 0f, 0f, 0f));
        DrawPostPass(context, own.Combine.Get(), targets.SceneSwap, targets, targets.Occlusion, hasGlow ? targets.GlowSwap : null);
        targets.Swap();

        var scene = new PostScene(width, height, (float)width / targets.Width, camera);
        DrawAddedPasses(context, targets, scene, PostStage.Light);
        DrawPostPass(context, own.ToneMap.Get(), targets.SceneSwap, targets);
        targets.Swap();
        DrawAddedPasses(context, targets, scene, PostStage.Screen);

        SetPostView(context, view, targets.Width, targets.Height, targets, Vector2.Zero);
        DrawPostPass(context, own.PictureOut.Get(), targets.Picture, targets);
        context->OMSetRenderTargets(0, null, null);
    }

    private void DrawGlow(ID3D11DeviceContext* context, PictureTargets targets, in PostViewConstants view)
    {
        ref var own = ref Own.Post;
        DrawPostPass(context, own.Glow.Get(), targets.Glow, targets);
        // The same part of the picture at every size.
        Spread(targets.Glow, targets.GlowSwap, 0.007f);
        SetPostTexel(context, view, targets, targets.Glow);
        DrawPostPass(context, own.Shrink.Get(), targets.WideGlow, targets, targets.Glow);
        SetPostView(context, view, targets.SceneWidth, targets.SceneHeight, targets, Vector2.Zero);
        Spread(targets.WideGlow, targets.WideGlowSwap, 0.03f);
        DrawPostPass(context, own.JoinGlow.Get(), targets.GlowSwap, targets, targets.Glow, targets.WideGlow);
        return;

        void Spread(Layer layer, Layer swap, float reach)
        {
            var step = reach / 6f;
            SetPostSettings(context, new Vector4(step * targets.Height / targets.Width, 0f, 0f, 0f));
            DrawPostPass(context, Own.Post.Spread.Get(), swap, targets, layer);
            SetPostSettings(context, new Vector4(0f, step, 0f, 0f));
            DrawPostPass(context, Own.Post.Spread.Get(), layer, targets, swap);
        }
    }

    private void DrawAddedPasses(ID3D11DeviceContext* context, PictureTargets targets, in PostScene scene, PostStage stage)
    {
        foreach (var pass in _postPasses)
        {
            if (pass.Stage != stage || pass.GetSettings(scene) is not { } settings)
                continue;

            pass.Shader ??= CreateAddedShader(pass);
            if (pass.Shader == 0)
                continue;

            SetPostSettings(context, settings);
            DrawPostPass(context, (ID3D11PixelShader*)pass.Shader, targets.SceneSwap, targets);
            targets.Swap();
        }
    }

    private nint CreateAddedShader(PostPass pass)
    {
        try
        {
            using var code = Compile(GetSource("ModelViewer.hlsl", "Scenery.hlsl", "Post.hlsl", pass.Source), pass.EntryPoint, "ps_5_0");
            ID3D11PixelShader* result;
            Check(Own.Device.Get()->CreatePixelShader(code.Get()->GetBufferPointer(), code.Get()->GetBufferSize(), null, &result));
            return (nint)result;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Viewer] {pass.EntryPoint} does not work here: {ex}");
            return 0;
        }
    }

    private void StartPostPasses(ID3D11DeviceContext* context)
    {
        context->IASetInputLayout(null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetState(Own.TwoSided.Get());
        context->OMSetDepthStencilState(Own.Background.NoDepth.Get(), 0);
        context->OMSetBlendState(null, null, uint.MaxValue);
        context->VSSetShader(Own.Background.ScreenShader.Get(), null, 0);
        context->PSSetConstantBuffers(PostViewSlot, 1, Own.Post.View.GetAddressOf());
        context->PSSetConstantBuffers(PostSettingsSlot, 1, Own.Post.Settings.GetAddressOf());
        context->PSSetSamplers(3, 1, Own.Background.PictureSampler.GetAddressOf());
    }

    private void DrawPostPass(ID3D11DeviceContext* context, ID3D11PixelShader* shader, Layer output, PictureTargets targets,
        Layer? first = null, Layer? second = null)
    {
        var target = output.Target;
        context->OMSetRenderTargets(1, &target, null);
        var viewport = new D3D11_VIEWPORT { Width = output.Width, Height = output.Height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        SetPostInputs(context, targets.SceneColor.View, targets.SceneDepth.View, targets.SceneDetails.View,
            first == null ? null : first.View, second == null ? null : second.View);
        context->PSSetShader(shader, null, 0);
        context->Draw(3, 0);
        // The next pass may write to what this one has read.
        ReleasePostInputs(context);
    }

    private static void SetPostInputs(ID3D11DeviceContext* context, ID3D11ShaderResourceView* color, ID3D11ShaderResourceView* depth,
        ID3D11ShaderResourceView* details, ID3D11ShaderResourceView* first = null, ID3D11ShaderResourceView* second = null)
    {
        var views = stackalloc ID3D11ShaderResourceView*[] { color, depth, details, first, second };
        context->PSSetShaderResources(PostColorSlot, PostSecondSlot - PostColorSlot + 1, views);
    }

    private static void ReleasePostInputs(ID3D11DeviceContext* context)
        => SetPostInputs(context, null, null, null);

    private void SetPostView(ID3D11DeviceContext* context, PostViewConstants view, int width, int height, PictureTargets targets,
        Vector2 tileStart)
    {
        view.Size = new Vector2(width, height);
        view.Texel = new Vector2(1f / targets.SceneWidth, 1f / targets.SceneHeight);
        view.Scale = (float)targets.SceneWidth / targets.Width;
        view.TileStart = tileStart;
        context->UpdateSubresource((ID3D11Resource*)Own.Post.View.Get(), 0, null, &view, 0, 0);
    }

    private void SetPostTexel(ID3D11DeviceContext* context, PostViewConstants view, PictureTargets targets, Layer source)
    {
        view.Size = new Vector2(targets.SceneWidth, targets.SceneHeight);
        view.Texel = new Vector2(1f / source.Width, 1f / source.Height);
        context->UpdateSubresource((ID3D11Resource*)Own.Post.View.Get(), 0, null, &view, 0, 0);
    }

    private void SetPostSettings(ID3D11DeviceContext* context, params ReadOnlySpan<Vector4> values)
    {
        var settings = stackalloc Vector4[PostSettingsCount];
        for (var i = 0; i < PostSettingsCount; ++i)
            settings[i] = i < values.Length ? values[i] : Vector4.Zero;
        context->UpdateSubresource((ID3D11Resource*)Own.Post.Settings.Get(), 0, null, settings, 0, 0);
    }

    private static PostViewConstants CreatePostView(in ViewerCamera camera, float aspectRatio)
    {
        var backward = Vector3.Normalize(camera.Position - camera.Target);
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
        var edge = MathF.Tan(FieldOfView / 2f);
        return new PostViewConstants
        {
            Edge = new Vector2(edge * aspectRatio, edge),
            Near = GetNear(camera),
            Right = new Vector4(right, 0f),
            Up = new Vector4(Vector3.Cross(backward, right), 0f),
            Backward = new Vector4(backward, 0f)
        };
    }

    private void CreatePostResources()
    {
        ref var own = ref Own.Post;
        var source = GetSource("ModelViewer.hlsl", "Scenery.hlsl", "Post.hlsl");
        CreatePixelShader(source, "ResolveMain", ref own.Resolve);
        CreatePixelShader(source, "OcclusionMain", ref own.Occlusion);
        CreatePixelShader(source, "SmoothOcclusionMain", ref own.SmoothOcclusion);
        CreatePixelShader(source, "GlowMain", ref own.Glow);
        CreatePixelShader(source, "ShrinkMain", ref own.Shrink);
        CreatePixelShader(source, "SpreadMain", ref own.Spread);
        CreatePixelShader(source, "JoinGlowMain", ref own.JoinGlow);
        CreatePixelShader(source, "CombineMain", ref own.Combine);
        CreatePixelShader(source, "ToneMapMain", ref own.ToneMap);
        CreatePixelShader(source, "PictureOutMain", ref own.PictureOut);
        var view = new PostViewConstants();
        own.View = CreateBuffer(new ReadOnlySpan<PostViewConstants>(in view), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            D3D11_USAGE.D3D11_USAGE_DEFAULT);
        own.Settings = CreateBuffer<Vector4>(stackalloc Vector4[PostSettingsCount], D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            D3D11_USAGE.D3D11_USAGE_DEFAULT);
    }

    private void ReleasePostPasses()
    {
        foreach (var pass in _postPasses)
        {
            if (pass.Shader is { } shader and not 0)
                ((ID3D11PixelShader*)shader)->Release();
            pass.Shader = null;
        }

        _postPasses.Clear();
    }
}
