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
    private const DXGI_FORMAT CutFormat = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT;
    private const DXGI_FORMAT SlopeFormat = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT;
    // The picture that was cut out can only be kept if there surely was one.
    private const int FramesUntilKept = 4;
    private const int ProbeCount = 4;
    // The background cannot be removed if nothing was found until then.
    private const int LongestPreparation = 90;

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
        public float ChoosesPart;
        public float KeepsLast;
        public Vector2 Unused;
    }

    private sealed class Probe
    {
        public ComPtr<ID3D11Texture2D> Copy;
        // Null if it is not in use.
        public int? Number;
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

    // The character without anything behind it, and how wide and high the part of the view is that it was drawn with.
    private ComPtr<ID3D11PixelShader> _cutShader;
    private ComPtr<ID3D11PixelShader> _cutSlopeShader;
    private ComPtr<ID3D11PixelShader> _probeShader;
    private ComPtr<ID3D11RenderTargetView> _cutTarget;
    private ComPtr<ID3D11ShaderResourceView> _cutView;
    private ComPtr<ID3D11RenderTargetView> _cutSlopeTarget;
    private ComPtr<ID3D11ShaderResourceView> _cutSlopeView;
    private (int Width, int Height) _cutSize;
    private (GameViewLens Lens, GameViewLens LastLens, bool ChoosesPart, GameViewCutoutKind Kind) _cut;
    private int _cutFrames;

    // Small copies that tell what the game shows, without waiting for the graphics card.
    private readonly GameViewLensProbe _lensProbe = new();
    private readonly Probe[] _probes = [.. Enumerable.Range(0, ProbeCount).Select(_ => new Probe())];
    private ComPtr<ID3D11Texture2D> _probe;
    private ComPtr<ID3D11RenderTargetView> _probeTarget;
    private int _preparationFrames;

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
            CreatePixelShader(source, "ComposeMain", ref _pixelShader);
            CreatePixelShader(source, "MeasureMain", ref _measureShader);
            CreatePixelShader(source, "SampleMain", ref _sampleShader);
            CreatePixelShader(source, "CutMain", ref _cutShader);
            CreatePixelShader(source, "CutSlopeMain", ref _cutSlopeShader);
            CreatePixelShader(source, "ProbeMain", ref _probeShader);
            CreateMeasure();
            CreateSamples();
            CreateProbes();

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

    /// <summary>
    /// What the game was asked for when it drew the picture that is shown. It is a bit behind, and everything around the
    /// character has to be as well, or the character would slide over the ground when the camera moves.
    /// </summary>
    public GameViewCamera? ShownCamera { get; private set; }

    /// <summary> Whether the character can be shown in front of a background, or it is clear that this will not work. </summary>
    public bool IsPrepared { get; private set; }

    /// <summary> Whether another window with a character gets in the way. </summary>
    public bool IsDisturbed
        => _lensProbe.IsDisturbed;

    /// <summary> Has to be called once in every frame in which the game shows something. </summary>
    /// <returns> What the game shows now in front of the background. </returns>
    public nint Compose(GameViewSession game, (int Width, int Height) size, nint background, GameViewCamera camera, float brightness)
    {
        Update(game, camera);
        return Compose(size, background, brightness);
    }

    /// <summary> Cuts out the character. Has to be called once in every frame before a picture is composed. </summary>
    public void Update(GameViewSession game, GameViewCamera camera)
    {
        var framing = game.Framing;
        if (TryMeasure(out var filled, out var lens))
            framing.Measure(filled, lens);
        ReadProbes(game.Shots);
        FindCutout(game.Picture, game.Buffers, camera, framing.Lens, framing.IsChanging);
        game.HasBrightWall = WantsBrightWall;
        IsPrepared |= Cutout is { Kind: not GameViewCutoutKind.None } && !HasBrightWall || ++_preparationFrames > LongestPreparation;
        // The game needs a moment to show another part. What was cut out last is good enough until then.
        if (((framing.IsChanging && !KnowsLens) || HasBrightWall) && _cutFrames > 0)
            return;

        Cut(game.Picture, game.Buffers, framing, game.Shots);
    }

    private void Cut(GameViewPicture character, GameViewPicture[] buffers, GameViewFraming framing, IReadOnlyList<GameViewShot> shots)
    {
        if (character.View == 0)
            return;

        var size = GetUsedSize(character);
        if (_cutSize != size)
            CreateCut(size.Width, size.Height);

        var cutout = Cutout ?? default;
        var (solid, soft) = (GetBuffer(cutout.Solid), GetBuffer(cutout.Soft));
        // Without it, everything would be missing.
        var kind = cutout.Kind == GameViewCutoutKind.Buffers && solid.View == 0 ? GameViewCutoutKind.None : cutout.Kind;
        var hasPositions = kind == GameViewCutoutKind.Buffers && cutout.HasPositions;
        var (lens, lastLens) = (framing.Lens, framing.LastLens);
        var newest = shots.Count > 0 ? shots[^1].Number : 0;
        // After another shape of the window, there can be pictures with other lenses than these two.
        var isExpected = shots.Count > FramesUntilKept && shots.All(shot => newest - shot.Number > FramesUntilKept
                                                                  || GameViewLensProbe.Matches(shot.Lens.Slope, lens.Slope)
                                                                  || GameViewLensProbe.Matches(shot.Lens.Slope, lastLens.Slope));
        var constants = new Constants
        {
            PictureEnd = character.End,
            Cutout = (float)kind,
            SolidLow = cutout.SolidLow,
            SolidHigh = cutout.SolidHigh,
            SoftLow = cutout.SoftLow,
            SoftHigh = cutout.SoftHigh,
            Slopes = new Vector4(lens.Slope, lastLens.Slope.X, lastLens.Slope.Y),
            SolidEnd = solid.View == 0 ? Vector2.Zero : solid.End,
            SoftEnd = soft.View == 0 ? Vector2.Zero : soft.End,
            KeepsLast = hasPositions && _lensProbe.IsReliable && isExpected && _cutFrames >= FramesUntilKept ? 1f : 0f
        };
        var context = _recorder.Get();
        context->UpdateSubresource((ID3D11Resource*)_constants.Get(), 0, null, &constants, 0, 0);
        DrawScreen(context, size.Width, size.Height, 0, _cutTarget.Get(), _cutShader.Get(), 0, character.View, solid.View, soft.View);
        if (hasPositions)
        {
            DrawScreen(context, 1, 1, 0, _cutSlopeTarget.Get(), _cutSlopeShader.Get(), 0, 0, solid.View);
            if (Array.Find(_probes, probe => probe.Number == null) is { } free)
            {
                DrawScreen(context, 1, 1, 0, _probeTarget.Get(), _probeShader.Get(), 0, 0, solid.View);
                context->CopyResource((ID3D11Resource*)free.Copy.Get(), (ID3D11Resource*)_probe.Get());
                free.Number = newest;
            }
        }

        // While the lens changes, it is not sure which one this was.
        var measures = kind != GameViewCutoutKind.None && _measuredLens == null && !framing.IsChanging;
        if (measures)
        {
            DrawScreen(context, MeasureSize, MeasureSize, 0, _measureTarget.Get(), _measureShader.Get(), 0, (nint)_cutView.Get());
            context->CopyResource((ID3D11Resource*)_measureCopy.Get(), (ID3D11Resource*)_measure.Get());
        }

        Execute(context);
        if (measures)
            _measuredLens = lens;
        ++_cutFrames;
        _cut = (lens, lastLens, hasPositions && KnowsLens && lens != lastLens, kind);
        ShownCamera = shots.LastOrDefault(shot => newest - shot.Number >= _lensProbe.Delay, shots.Count > 0 ? shots[0] : default) is { Number: > 0 } shown
            ? shown.Camera : null;
        return;

        GameViewPicture GetBuffer(int number)
            => number >= 0 && number < buffers.Length ? buffers[number] : default;
    }

    /// <summary> Puts what was cut out in front of a background. Can be called again for another size or background. </summary>
    public nint Compose((int Width, int Height) size, nint background, float brightness)
    {
        if (_cutFrames == 0)
            return Picture;
        if (_size != size)
            CreateTarget(size.Width, size.Height);

        var (x, y, w) = _cut.Lens.GetRows();
        var (lastX, lastY, lastW) = (_cut.LastLens with { ViewSlope = _cut.Lens.ViewSlope }).GetRows();
        var constants = new Constants
        {
            ToPictureX = new Vector4(x, 0f),
            ToPictureY = new Vector4(y, 0f),
            ToPictureW = new Vector4(w, 0f),
            PictureEnd = Vector2.One,
            Brightness = brightness,
            Cutout = (float)(background == 0 ? GameViewCutoutKind.None : _cut.Kind),
            LastToPictureX = new Vector4(lastX, 0f),
            LastToPictureY = new Vector4(lastY, 0f),
            LastToPictureW = new Vector4(lastW, 0f),
            Slopes = new Vector4(_cut.Lens.Slope, _cut.LastLens.Slope.X, _cut.LastLens.Slope.Y),
            ChoosesPart = _cut.ChoosesPart ? 1f : 0f
        };
        var context = _recorder.Get();
        context->UpdateSubresource((ID3D11Resource*)_constants.Get(), 0, null, &constants, 0, 0);
        DrawScreen(context, size.Width, size.Height, 0, _target.Get(), _pixelShader.Get(), background, (nint)_cutView.Get(), 0, 0,
            (nint)_cutSlopeView.Get());
        Execute(context);
        return Picture;
    }

    private void ReadProbes(IReadOnlyList<GameViewShot> shots)
    {
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        _device.Get()->GetImmediateContext(immediate.GetAddressOf());
        foreach (var probe in _probes.Where(probe => probe.Number != null).OrderBy(probe => probe.Number))
        {
            D3D11_MAPPED_SUBRESOURCE map;
            var result = immediate.Get()->Map((ID3D11Resource*)probe.Copy.Get(), 0, D3D11_MAP.D3D11_MAP_READ,
                (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
            if (result == DXGI.DXGI_ERROR_WAS_STILL_DRAWING)
                return;

            var number = probe.Number!.Value;
            probe.Number = null;
            ModelRenderer.Check(result);
            var slope = *(Vector2*)map.pData;
            immediate.Get()->Unmap((ID3D11Resource*)probe.Copy.Get(), 0);
            _lensProbe.Add(slope, number, shots);
        }
    }

    /// <summary> The size of the part of the texture that is used. </summary>
    private static (int Width, int Height) GetUsedSize(GameViewPicture picture)
    {
        using var resource = new ComPtr<ID3D11Resource>();
        ((ID3D11ShaderResourceView*)picture.View)->GetResource(resource.GetAddressOf());
        using var texture = new ComPtr<ID3D11Texture2D>();
        ModelRenderer.Check(resource.Get()->QueryInterface(__uuidof<ID3D11Texture2D>(), (void**)texture.GetAddressOf()));
        D3D11_TEXTURE2D_DESC description;
        texture.Get()->GetDesc(&description);
        return (Math.Max(1, (int)MathF.Round(description.Width * picture.End.X)), Math.Max(1, (int)MathF.Round(description.Height * picture.End.Y)));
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
        ID3D11PixelShader* shader, nint background, nint character, nint solid = 0, nint soft = 0,
        nint cutSlope = 0)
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
            (ID3D11ShaderResourceView*)soft, (ID3D11ShaderResourceView*)cutSlope
        };
        context->PSSetShaderResources(0, 5, pictures);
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
        ForgetPicture();
        CreatePicture(width, height, Format, ref _target, ref _view);
        _size = (width, height);
    }

    private void CreateCut(int width, int height)
    {
        (_cutSize, _cutFrames) = (default, 0);
        _cutView.Dispose();
        _cutTarget.Dispose();
        (_cutView, _cutTarget) = (default, default);
        CreatePicture(width, height, CutFormat, ref _cutTarget, ref _cutView);
        _cutSize = (width, height);
    }

    private void CreatePicture(int width, int height, DXGI_FORMAT format, ref ComPtr<ID3D11RenderTargetView> target,
        ref ComPtr<ID3D11ShaderResourceView> view)
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE)
        };
        using var texture = new ComPtr<ID3D11Texture2D>();
        ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, texture.GetAddressOf()));
        fixed (ID3D11RenderTargetView** pointer = &target.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, pointer));
        fixed (ID3D11ShaderResourceView** pointer = &view.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateShaderResourceView((ID3D11Resource*)texture.Get(), null, pointer));
    }

    private void CreatePixelShader(byte[] source, string entryPoint, ref ComPtr<ID3D11PixelShader> shader)
    {
        var code = ShaderCache.Get(source, entryPoint, "ps_5_0");
        fixed (ID3D11PixelShader** pointer = &shader.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreatePixelShader(code.Pointer, code.Size, null, pointer));
    }

    private void CreateProbes()
    {
        CreatePicture(1, 1, SlopeFormat, ref _cutSlopeTarget, ref _cutSlopeView);
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = SlopeFormat,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
        };
        fixed (ID3D11Texture2D** pointer = &_probe.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
        fixed (ID3D11RenderTargetView** pointer = &_probeTarget.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateRenderTargetView((ID3D11Resource*)_probe.Get(), null, pointer));
        (description.BindFlags, description.Usage) = (0, D3D11_USAGE.D3D11_USAGE_STAGING);
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        foreach (var probe in _probes)
            fixed (ID3D11Texture2D** pointer = &probe.Copy.GetPinnableReference())
                ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
    }

    public void Dispose()
    {
        _view.Dispose();
        _target.Dispose();
        foreach (var probe in _probes)
            probe.Copy.Dispose();
        _probeTarget.Dispose();
        _probe.Dispose();
        _probeShader.Dispose();
        _cutSlopeView.Dispose();
        _cutSlopeTarget.Dispose();
        _cutSlopeShader.Dispose();
        _cutView.Dispose();
        _cutTarget.Dispose();
        _cutShader.Dispose();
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
