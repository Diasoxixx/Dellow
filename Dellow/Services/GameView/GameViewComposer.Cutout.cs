using Dellow.Services.ModelViewer;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dellow.Services.GameView;

/// <param name="View"> A shader resource view, or zero. </param>
/// <param name="End"> The part of the texture that is used. </param>
internal readonly record struct GameViewPicture(nint View, Vector2 End);

/// <summary>
/// Finds out how to tell the character from the wall of the game. Which of the pictures of the game can do that is not known
/// beforehand, so it is tried out once with two different walls.
/// </summary>
internal sealed unsafe partial class GameViewComposer
{
    private enum CutoutStep
    {
        Positions,
        ReadingPositions,
        Dark,
        Bright,
        Reading,
        Over
    }

    private const int SampleSize = 64;
    // The picture with each of the two walls, and the buffers.
    private const int SampleRows = 2 + GameViewScene.BufferCount;
    // The game shows another wall a few frames after it was asked to.
    private const int FramesUntilWall = 6;
    private const int FramesUntilRetry = 60;
    private const int FramesUntilEarlyRetry = 10;
    // The character is often there a moment later, and looking for positions cannot be seen.
    private const int TriesBeforeComparing = 2;
    private const int MaximumComparisons = 3;
    private const int FramesUntilStill = 20;

    // The game always puts them in the same place, so the next character can be cut out right away.
    private static GameViewCutout? _knownPositions;

    private ComPtr<ID3D11PixelShader> _sampleShader;
    private ComPtr<ID3D11Texture2D> _samples;
    private ComPtr<ID3D11RenderTargetView> _samplesTarget;
    private ComPtr<ID3D11Texture2D> _samplesCopy;
    private readonly bool[] _hasSample = new bool[SampleRows];
    private CutoutStep _cutoutStep;
    private GameViewLens _cutoutLens;
    private GameViewCamera _cutoutCamera;
    private GameViewCamera _lastCamera;
    private int _stillFrames;
    private int _cutoutFrames;
    private int _cutoutTries;

    /// <summary> How the character is cut out, or null if that is not known yet. </summary>
    public GameViewCutout? Cutout { get; private set; } = _knownPositions;

    /// <summary> Whether it can be seen from a picture of the game which of two lenses it was drawn with. </summary>
    public bool KnowsLens
        => Cutout is { HasPositions: true } && _lensProbe.IsReliable;

    /// <summary> Whether the game has to show the bright wall now. </summary>
    public bool WantsBrightWall
        => _cutoutStep == CutoutStep.Bright;

    /// <summary> Whether the picture of the game has the bright wall in it, or can still have it. </summary>
    public bool HasBrightWall
        => _cutoutStep is CutoutStep.Bright or CutoutStep.Reading || (_cutoutStep == CutoutStep.Over && _cutoutFrames < FramesUntilWall);

    /// <summary> Has to be called once in every frame with a finished picture, before it is drawn. </summary>
    public void FindCutout(GameViewPicture character, IReadOnlyList<GameViewPicture> buffers, GameViewCamera camera,
        GameViewLens lens, bool isChanging)
    {
        ++_cutoutFrames;
        (_stillFrames, _lastCamera) = (camera == _lastCamera ? _stillFrames + 1 : 0, camera);
        var context = _recorder.Get();
        switch (_cutoutStep)
        {
            case CutoutStep.Positions:
                Array.Clear(_hasSample);
                DrawSamples(context, buffers);
                CopySamples(context);
                (_cutoutStep, _cutoutFrames) = (CutoutStep.ReadingPositions, 0);
                break;
            case CutoutStep.ReadingPositions when ReadSamples() is { } samples:
                ++_cutoutTries;
                if (GameViewCutout.FindPositions(samples[2..]) is { } positions)
                {
                    PluginLog.Information($"[Game view] Cutting out the character with the positions in {positions.Solid}.");
                    Cutout = _knownPositions = positions;
                }

                // Comparing walls stops the picture for a moment, so that is not done again and again.
                var compares = Cutout is not { HasPositions: true } && _cutoutTries is > TriesBeforeComparing and <= TriesBeforeComparing + MaximumComparisons;
                (_cutoutStep, _cutoutFrames) = (compares ? CutoutStep.Dark : CutoutStep.Over, compares ? 0 : FramesUntilWall);
                break;
            case CutoutStep.Dark or CutoutStep.Bright when isChanging || lens != _cutoutLens || camera != _cutoutCamera:
                // Two pictures can only be compared if they show the same.
                (_cutoutStep, _cutoutLens, _cutoutCamera, _cutoutFrames) = (CutoutStep.Dark, lens, camera, 0);
                break;
            case CutoutStep.Dark when _cutoutFrames >= FramesUntilWall:
                Array.Clear(_hasSample);
                DrawSample(context, 0, character);
                DrawSamples(context, buffers);
                Execute(context);
                (_cutoutStep, _cutoutFrames) = (CutoutStep.Bright, 0);
                break;
            case CutoutStep.Bright when _cutoutFrames >= FramesUntilWall:
                DrawSample(context, 1, character);
                CopySamples(context);
                (_cutoutStep, _cutoutFrames) = (CutoutStep.Reading, 0);
                break;
            case CutoutStep.Reading when ReadSamples() is { } samples:
                var found = GameViewCutout.Find(samples[0]!, samples[1]!, samples[2..], out var report);
                // Something that worked before is better than nothing.
                if (Cutout?.Kind != GameViewCutoutKind.Buffers || found?.Kind == GameViewCutoutKind.Buffers)
                    Cutout = found;
                PluginLog.Information($"[Game view] Cutting out the character: {report}");
                (_cutoutStep, _cutoutFrames) = (CutoutStep.Over, 0);
                break;
            case CutoutStep.Over when Cutout is not { HasPositions: true } && _cutoutFrames >= (Cutout == null ? FramesUntilEarlyRetry : FramesUntilRetry)
                                      && (Cutout is not { Kind: GameViewCutoutKind.Buffers } || _stillFrames >= FramesUntilStill):
                // The character can still have been loading, or can have filled all of the picture.
                (_cutoutStep, _cutoutFrames) = (CutoutStep.Positions, 0);
                break;
        }
    }

    private void DrawSamples(ID3D11DeviceContext* context, IReadOnlyList<GameViewPicture> buffers)
    {
        foreach (var (number, buffer) in buffers.Take(GameViewScene.BufferCount).Index())
            DrawSample(context, 2 + number, buffer);
    }

    private void CopySamples(ID3D11DeviceContext* context)
    {
        context->CopyResource((ID3D11Resource*)_samplesCopy.Get(), (ID3D11Resource*)_samples.Get());
        Execute(context);
    }

    private void DrawSample(ID3D11DeviceContext* context, int row, GameViewPicture picture)
    {
        if (picture.View == 0 || !IsReadable((ID3D11ShaderResourceView*)picture.View))
            return;

        var constants = new Constants { PictureEnd = picture.End };
        context->UpdateSubresource((ID3D11Resource*)_constants.Get(), 0, null, &constants, 0, 0);
        DrawScreen(context, SampleSize, SampleSize, row * SampleSize, _samplesTarget.Get(), _sampleShader.Get(), 0, picture.View);
        _hasSample[row] = true;
    }

    /// <summary> The shader can only read plain textures with ordinary numbers. </summary>
    private static bool IsReadable(ID3D11ShaderResourceView* view)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC description;
        view->GetDesc(&description);
        var format = description.Format.ToString();
        return description.ViewDimension == D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D
               && !format.EndsWith("INT", StringComparison.Ordinal);
    }

    private Vector4[]?[]? ReadSamples()
    {
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        _device.Get()->GetImmediateContext(immediate.GetAddressOf());
        D3D11_MAPPED_SUBRESOURCE map;
        var result = immediate.Get()->Map((ID3D11Resource*)_samplesCopy.Get(), 0, D3D11_MAP.D3D11_MAP_READ,
            (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
        if (result == DXGI.DXGI_ERROR_WAS_STILL_DRAWING)
            return null;

        ModelRenderer.Check(result);
        try
        {
            var samples = new Vector4[]?[SampleRows];
            for (var row = 0; row < SampleRows; ++row)
            {
                // The first two always have something, since there is a picture.
                if (!_hasSample[row] && row >= 2)
                    continue;
                var points = samples[row] = new Vector4[SampleSize * SampleSize];
                for (var y = 0; y < SampleSize; ++y)
                    new ReadOnlySpan<Vector4>((byte*)map.pData + (row * SampleSize + y) * map.RowPitch, SampleSize)
                        .CopyTo(points.AsSpan(y * SampleSize));
            }

            return samples;
        }
        finally
        {
            immediate.Get()->Unmap((ID3D11Resource*)_samplesCopy.Get(), 0);
        }
    }

    private void CreateSamples()
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = SampleSize,
            Height = SampleSize * SampleRows,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
        };
        fixed (ID3D11Texture2D** pointer = &_samples.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
        fixed (ID3D11RenderTargetView** pointer = &_samplesTarget.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateRenderTargetView((ID3D11Resource*)_samples.Get(), null, pointer));
        (description.BindFlags, description.Usage) = (0, D3D11_USAGE.D3D11_USAGE_STAGING);
        description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        fixed (ID3D11Texture2D** pointer = &_samplesCopy.GetPinnableReference())
            ModelRenderer.Check(_device.Get()->CreateTexture2D(&description, null, pointer));
    }
}
