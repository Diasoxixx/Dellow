using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary> Draws the effects of animations over a finished picture, such as one that the game made of the same character. </summary>
public sealed unsafe partial class ModelRenderer
{
    // Larger pictures would need too much memory for smooth edges.
    private const int MaximumSmoothOverlayPixels = 3840 * 2160;

    private (Layer Canvas, Layer Depth)? _overlay;

    /// <summary>
    /// Adds the effects to a picture that shows the model from the same camera. The model itself is not drawn, but it hides
    /// what is behind it. The picture stays as it is if that does not work.
    /// </summary>
    /// <param name="picture"> A shader resource view of a texture with one level and the format of <see cref="Picture"/>. </param>
    public void DrawEffectsOver(nint picture, int width, int height, in ViewerCamera camera)
    {
        if (picture == 0 || Effects == null || _hasEffectError)
            return;

        PrepareEffects(camera);
        if (_effectPicture == null)
            return;

        try
        {
            ref var own = ref Own.Effects;
            if (own.OverlayShader.Get() == null)
                CreateOverlayShaders();
            var (canvas, depth) = GetOverlay(width, height);
            var context = Own.Recorder.Get();
            try
            {
                RecordOverlay(context, (ID3D11ShaderResourceView*)picture, canvas, depth, camera);
            }
            catch
            {
                // Otherwise the next picture would start with what was recorded up to here.
                using var commands = new ComPtr<ID3D11CommandList>();
                _ = context->FinishCommandList(false, commands.GetAddressOf());
                throw;
            }

            Execute(context);
        }
        catch (Exception ex)
        {
            _hasEffectError = true;
            PluginLog.Error($"[Effects] The effects cannot be drawn over the picture of the game: {ex}");
        }
    }

    private void RecordOverlay(ID3D11DeviceContext* context, ID3D11ShaderResourceView* picture, Layer canvas, Layer depth, in ViewerCamera camera)
    {
        ref var own = ref Own.Effects;
        var constants = CreateView(camera, (float)canvas.Width / canvas.Height);
        context->UpdateSubresource((ID3D11Resource*)Own.ViewConstants.Get(), 0, null, &constants, 0, 0);
        if (_isPoseNew)
        {
            fixed (Matrix4x4* pose = _pose)
                context->UpdateSubresource((ID3D11Resource*)Own.BoneBuffer.Get(), 0, null, pose, 0, 0);
            _isPoseNew = false;
        }

        StartScene(context);
        var viewport = new D3D11_VIEWPORT { Width = canvas.Width, Height = canvas.Height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);

        // Only the depth of the model. Its shader still leaves out what is transparent, like the ends of hair.
        context->ClearDepthStencilView(depth.DepthTarget, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0f, 0);
        context->OMSetRenderTargets(0, null, depth.DepthTarget);
        context->OMSetDepthStencilState(Own.SolidDepth.Get(), 0);
        context->VSSetShader(Own.VertexShader.Get(), null, 0);
        context->PSSetShader(Own.SolidShader.Get(), null, 0);
        foreach (var mesh in _meshes)
            DrawMesh(context, mesh);

        // The corners follow from the number of the vertex.
        var target = canvas.Target;
        context->OMSetRenderTargets(1, &target, null);
        context->OMSetBlendState(null, null, uint.MaxValue);
        context->RSSetState(Own.TwoSided.Get());
        context->IASetInputLayout(null);
        context->VSSetShader(own.CopyVertexShader.Get(), null, 0);
        context->PSSetShader(own.CopyShader.Get(), null, 0);
        context->PSSetShaderResources(0, 1, &picture);
        context->Draw(3, 0);

        context->OMSetRenderTargets(1, &target, depth.DepthTarget);
        DrawEffects(context, own.OverlayShader.Get());
        context->OMSetRenderTargets(0, null, null);

        using var resource = new ComPtr<ID3D11Resource>();
        picture->GetResource(resource.GetAddressOf());
        ID3D11ShaderResourceView* nothing = null;
        context->PSSetShaderResources(0, 1, &nothing);
        if (IsSmoothOverlay(canvas.Width, canvas.Height))
            context->ResolveSubresource(resource.Get(), 0, (ID3D11Resource*)canvas.Texture, 0, ColorFormat);
        else
            context->CopyResource(resource.Get(), (ID3D11Resource*)canvas.Texture);
    }

    private static bool IsSmoothOverlay(int width, int height)
        => (long)width * height <= MaximumSmoothOverlayPixels;

    private (Layer Canvas, Layer Depth) GetOverlay(int width, int height)
    {
        if (_overlay is { } old)
        {
            if ((old.Canvas.Width, old.Canvas.Height) == (width, height))
                return old;

            ReleaseOverlay();
        }

        var device = Own.Device.Get();
        var samples = IsSmoothOverlay(width, height) ? SampleCount : 1u;
        var canvas = new Layer(device, width, height, ColorFormat, samples, isReadable: false);
        try
        {
            var result = (canvas, new Layer(device, width, height, DepthFormat, samples, true, false));
            _overlay = result;
            return result;
        }
        catch
        {
            canvas.Dispose();
            throw;
        }
    }

    private void ReleaseOverlay()
    {
        _overlay?.Canvas.Dispose();
        _overlay?.Depth.Dispose();
        _overlay = null;
    }

    private void CreateOverlayShaders()
    {
        ref var own = ref Own.Effects;
        // The picture is finished, so it has the colors of the screen.
        var source = GetSource(false, "ModelViewer.hlsl", "Effects.hlsl");
        CreateVertexShader(source, "EffectCopyVertexMain", ref own.CopyVertexShader);
        CreatePixelShader(source, "EffectCopyMain", ref own.CopyShader);
        CreatePixelShader(source, "EffectMain", ref own.OverlayShader);
    }
}
