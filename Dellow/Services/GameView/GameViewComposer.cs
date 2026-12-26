using System.Runtime.InteropServices;
using Dellow.Services.ModelViewer;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Services.GameView;

/// <summary>
/// Puts the picture of the game in front of a background, as one opaque picture for the window and for photos. Leaves the
/// settings of the game as they were, like <see cref="ModelRenderer"/>. Only for the main thread.
/// </summary>
internal sealed unsafe partial class GameViewComposer : IDisposable
{
    private const DXGI_FORMAT Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
    private const int MeasureSize = 64;
    private const byte MinimumOpacity = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public Vector4 ToPictureX;
        public Vector4 ToPictureY;
        public Vector4 ToPictureW;
        public Vector2 PictureEnd;
        public float Brightness;
        public float Cutout;
        public Vector4 SolidLow;
        public Vector4 SolidHigh;
        public Vector4 SoftLow;
        public Vector4 SoftHigh;
        public Vector4 LastToPictureX;
        public Vector4 LastToPictureY;
        public Vector4 LastToPictureW;
        public Vector4 Slopes;
        public Vector2 SolidEnd;
        public Vector2 SoftEnd;
    }

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _recorder;
    private ComPtr<ID3D11VertexShader> _vertexShader;
    private ComPtr<ID3D11PixelShader> _pixelShader;
    private ComPtr<ID3D11PixelShader> _measureShader;
    private ComPtr<ID3D11SamplerState> _sampler;
    private ComPtr<ID3D11Buffer> _constants;
    private ComPtr<ID3D11RenderTargetView> _target;
    private ComPtr<ID3D11ShaderResourceView> _view;
    private (int Width, int Height) _size;

    // Tells where in the picture of the game the character is.
    private ComPtr<ID3D11Texture2D> _measure;
    private ComPtr<ID3D11RenderTargetView> _measureTarget;
    private ComPtr<ID3D11Texture2D> _measureCopy;
    private GameViewLens? _measuredLens;

    /// <param name="device"> The Direct3D 11 device of the game. </param>
    public GameViewComposer(nint device)
    {
        if (device == 0)
            throw new InvalidOperationException("The graphics card is not ready yet.");

        try
        {
            fixed (ID3D11Device** pointer = &_device.GetPinnableReference())
                ModelRenderer.Check(((IUnknown*)device)->QueryInterface(__uuidof<ID3D11Device>(), (void**)pointer));
            fixed (ID3D11DeviceContext** pointer = &_recorder.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreateDeferredContext(0, pointer));

            var source = Encoding.UTF8.GetBytes(ModelRenderer.ReadSource("GameView.hlsl"));
            var vertexCode = ShaderCache.Get(source, "ScreenMain", "vs_5_0");
            fixed (ID3D11VertexShader** pointer = &_vertexShader.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreateVertexShader(vertexCode.Pointer,
                    vertexCode.Size, null, pointer));
            var pixelCode = ShaderCache.Get(source, "ComposeMain", "ps_5_0");
            fixed (ID3D11PixelShader** pointer = &_pixelShader.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreatePixelShader(pixelCode.Pointer,
                    pixelCode.Size, null, pointer));

            var measureCode = ShaderCache.Get(source, "MeasureMain", "ps_5_0");
            fixed (ID3D11PixelShader** pointer = &_measureShader.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreatePixelShader(measureCode.Pointer,
                    measureCode.Size, null, pointer));
            var sampleCode = ShaderCache.Get(source, "SampleMain", "ps_5_0");
            fixed (ID3D11PixelShader** pointer = &_sampleShader.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreatePixelShader(sampleCode.Pointer,
                    sampleCode.Size, null, pointer));
            CreateMeasure();
            CreateSamples();

            var sampler = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER
            };
            fixed (ID3D11SamplerState** pointer = &_sampler.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreateSamplerState(&sampler, pointer));
            var buffer = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)sizeof(Constants),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER
            };
            fixed (ID3D11Buffer** pointer = &_constants.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreateBuffer(&buffer, null, pointer));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary> The finished picture, for use as an ImGui texture. Zero before the first one. </summary>
    public nint Picture
        => (nint)_view.Get();

    /// <summary> Changes whenever there is a new picture, and not only the last one again. </summary>
    public int PictureNumber { get; private set; }

    public bool HasPicture(int width, int height)
        => _size == (width, height) && _view.Get() != null;

    /// <summary> Has to be called once in every frame in which the game shows something, before it is needed for a photo. </summary>
    /// <returns> What the game shows now in front of the background. </returns>
    public nint Compose(GameViewSession game, (int Width, int Height) size, nint background, GameViewCamera camera, float brightness)
    {
        var framing = game.Framing;
        if (TryMeasure(out var filled, out var lens))
            framing.Measure(filled, lens);
        FindCutout(game.Picture, game.Buffers, camera, framing.Lens, framing.IsChanging);
        game.HasBrightWall = WantsBrightWall;
        // The game needs a moment to show another part. The last picture is good enough until then.
        if (((framing.IsChanging && !KnowsLens) || HasBrightWall) && HasPicture(size.Width, size.Height))
            return Picture;

        return Compose(game, size, background, brightness);
    }

    /// <summary> The same again in another size or in front of another background, in the same frame. </summary>
    public nint Compose(GameViewSession game, (int Width, int Height) size, nint background, float brightness)
    {
        Draw(size.Width, size.Height, background, game.Picture, game.Buffers, brightness, game.Framing.Lens, game.Framing.LastLens);
        return Picture;
    }

    /// <param name="background"> The picture behind the character, as a shader resource view. </param>
    /// <param name="character"> The picture of the game. </param>
    /// <param name="buffers"> The other pictures of the game, which can tell where the character is. </param>
    /// <param name="lens"> Which part of the view the picture of the game shows. </param>
    /// <param name="lastLens"> The picture can also still be drawn with this one. </param>
    public void Draw(int width, int height, nint background, GameViewPicture character, IReadOnlyList<GameViewPicture> buffers,
        float brightness, GameViewLens lens, GameViewLens lastLens)
    {
        if (_size != (width, height))
            CreateTarget(width, height);

        var cutout = Cutout ?? default;
        var (solid, soft) = (GetBuffer(cutout.Solid), GetBuffer(cutout.Soft));
        // Without it, everything would be missing.
        var kind = background == 0 || (cutout.Kind == GameViewCutoutKind.Buffers && solid.View == 0) ? GameViewCutoutKind.None : cutout.Kind;
        var (x, y, w) = lens.GetRows();
        var (lastX, lastY, lastW) = (lastLens with { ViewSlope = lens.ViewSlope }).GetRows();
        var constants = new Constants
        {
            ToPictureX = new Vector4(x, 0f),
            ToPictureY = new Vector4(y, 0f),
            ToPictureW = new Vector4(w, 0f),
            PictureEnd = character.End,
            Brightness = brightness,
            Cutout = (float)kind,
            SolidLow = cutout.SolidLow,
            SolidHigh = cutout.SolidHigh,
            SoftLow = cutout.SoftLow,
            SoftHigh = cutout.SoftHigh,
            LastToPictureX = new Vector4(lastX, 0f),
            LastToPictureY = new Vector4(lastY, 0f),
            LastToPictureW = new Vector4(lastW, 0f),
            Slopes = kind == GameViewCutoutKind.Buffers && cutout.HasPositions && lens != lastLens
                ? new Vector4(lens.Slope, lastLens.Slope.X, lastLens.Slope.Y) : Vector4.Zero,
            SolidEnd = solid.View == 0 ? Vector2.Zero : solid.End,
            SoftEnd = soft.View == 0 ? Vector2.Zero : soft.End
        };
        var context = _recorder.Get();
        context->UpdateSubresource((ID3D11Resource*)_constants.Get(), 0, null, &constants, 0, 0);
        DrawScreen(context, width, height, 0, _target.Get(), _pixelShader.Get(), background, character.View, solid.View, soft.View);
        var measures = kind != GameViewCutoutKind.None && _measuredLens == null;
        if (measures)
        {
            DrawScreen(context, MeasureSize, MeasureSize, 0, _measureTarget.Get(), _measureShader.Get(), 0, character.View, solid.View,
                soft.View);
            context->CopyResource((ID3D11Resource*)_measureCopy.Get(), (ID3D11Resource*)_measure.Get());
        }

        Execute(context);
        ++PictureNumber;
        if (measures)
            _measuredLens = lens;
        return;

        GameViewPicture GetBuffer(int number)
            => number >= 0 && number < buffers.Count ? buffers[number] : default;
    }

    private void Execute(ID3D11DeviceContext* context)
    {
        using var commands = new ComPtr<ID3D11CommandList>();
        ModelRenderer.Check(context->FinishCommandList(false, commands.GetAddressOf()));
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        _device.Get()->GetImmediateContext(immediate.GetAddressOf());
        immediate.Get()->ExecuteCommandList(commands.Get(), true);
    }

    /// <summary> Finds out where the character was a few pictures ago, without waiting for the graphics card. </summary>
    /// <param name="filled"> Null if there was nothing. </param>
    /// <param name="lens"> What that picture was drawn with. </param>
    /// <returns> Whether there is something new. </returns>
    public bool TryMeasure(out GameViewArea? filled, out GameViewLens lens)
    {
        (filled, lens) = (null, default);
        if (_measuredLens is not { } measured)
            return false;

        using var immediate = new ComPtr<ID3D11DeviceContext>();
        _device.Get()->GetImmediateContext(immediate.GetAddressOf());
        D3D11_MAPPED_SUBRESOURCE map;
        var result = immediate.Get()->Map((ID3D11Resource*)_measureCopy.Get(), 0, D3D11_MAP.D3D11_MAP_READ,
            (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
        if (result == DXGI.DXGI_ERROR_WAS_STILL_DRAWING)
            return false;

        _measuredLens = null;
        ModelRenderer.Check(result);
        try
        {
            lens = measured;
            var (left, top, right, bottom) = (MeasureSize, MeasureSize, -1, -1);
            for (var y = 0; y < MeasureSize; ++y)
            {
                var row = new ReadOnlySpan<byte>((byte*)map.pData + y * map.RowPitch, MeasureSize);
                var first = row.IndexOfAnyInRange(MinimumOpacity, byte.MaxValue);
                if (first < 0)
                    continue;
                left = Math.Min(left, first);
                right = Math.Max(right, row.LastIndexOfAnyInRange(MinimumOpacity, byte.MaxValue));
                top = Math.Min(top, y);
                bottom = y;
            }

            if (right >= 0)
                filled = new GameViewArea(new Vector2(left, MeasureSize - bottom - 1) * 2f / MeasureSize - Vector2.One,
                    new Vector2(right + 1, MeasureSize - top) * 2f / MeasureSize - Vector2.One);
            return true;
        }
        finally
        {
            immediate.Get()->Unmap((ID3D11Resource*)_measureCopy.Get(), 0);
        }
    }

    private void DrawScreen(ID3D11DeviceContext* context, int width, int height, int top, ID3D11RenderTargetView* target,
        ID3D11PixelShader* shader, nint background, nint character, nint solid = 0, nint soft = 0)
    {
        var viewport = new D3D11_VIEWPORT { TopLeftY = top, Width = width, Height = height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        context->OMSetRenderTargets(1, &target, null);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(_vertexShader.Get(), null, 0);
        context->PSSetShader(shader, null, 0);
        var buffer = _constants.Get();
        context->PSSetConstantBuffers(0, 1, &buffer);
        var sampler = _sampler.Get();
        context->PSSetSamplers(0, 1, &sampler);
        var pictures = stackalloc ID3D11ShaderResourceView*[]
        {
            (ID3D11ShaderResourceView*)background, (ID3D11ShaderResourceView*)character, (ID3D11ShaderResourceView*)solid,
            (ID3D11ShaderResourceView*)soft
        };
        context->PSSetShaderResources(0, 4, pictures);
        context->Draw(3, 0);
    }

    private void CreateMeasure()
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = MeasureSize,
            Height = MeasureSize,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
        };
        fixed (ID3D11Texture2D** pointer = &_measure.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
        fixed (ID3D11RenderTargetView** pointer = &_measureTarget.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateRenderTargetView((ID3D11Resource*)_measure.Get(), null, pointer));
        (description.BindFlags, description.Usage) = (0, D3D11_USAGE.D3D11_USAGE_STAGING);
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        fixed (ID3D11Texture2D** pointer = &_measureCopy.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
    }

    /// <summary> Makes a new texture for the next picture, so that whoever still uses the last one can keep it. </summary>
    public void ForgetPicture()
    {
        _size = default;
        _view.Dispose();
        _target.Dispose();
        (_view, _target) = (default, default);
    }

    private void CreateTarget(int width, int height)
    {
        _size = default;
        _view.Dispose();
        _target.Dispose();
        (_view, _target) = (default, default);
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE)
        };
        using var texture = new ComPtr<ID3D11Texture2D>();
        ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, texture.GetAddressOf()));
        fixed (ID3D11RenderTargetView** pointer = &_target.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, pointer));
        fixed (ID3D11ShaderResourceView** pointer = &_view.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateShaderResourceView((ID3D11Resource*)texture.Get(), null, pointer));
        _size = (width, height);
    }

    public void Dispose()
    {
        _view.Dispose();
        _target.Dispose();
        _measureCopy.Dispose();
        _measureTarget.Dispose();
        _measure.Dispose();
        _measureShader.Dispose();
        _samplesCopy.Dispose();
        _samplesTarget.Dispose();
        _samples.Dispose();
        _sampleShader.Dispose();
        _constants.Dispose();
        _sampler.Dispose();
        _pixelShader.Dispose();
        _vertexShader.Dispose();
        _recorder.Dispose();
        _device.Dispose();
    }
}
