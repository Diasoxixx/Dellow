using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dellow.Services.Effects;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary> Draws the effects of animations over the model. </summary>
public sealed unsafe partial class ModelRenderer
{
    private const int EffectLayerCount = 4;
    private const int AddressModeCount = 3;
    private const int EffectBlendCount = 5;

    [Flags]
    private enum EffectLayerFlags
    {
        OpacityFromColor = 1,
        OnlyOpacity = 2,
        OneChannel = 4
    }

    [InlineArray(EffectLayerCount * 2)]
    private struct EffectUvRows
    {
        private Vector4 _first;
    }

    private record struct EffectLayerNumbers(int UvSet, int Color, int Opacity, int Flags);

    [InlineArray(EffectLayerCount + 1)]
    private struct EffectLayers
    {
        private EffectLayerNumbers _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EffectConstants
    {
        public Matrix4x4 World;
        public Vector4 Color;
        public EffectUvRows Uvs;
        public EffectLayers Layers;
        public Vector4 Middle;
        public Vector4 Edge;
        public float Light;
        public float Distortion;
        public int Blend;
        public float EdgeStrength;
        public Vector4 IsDistorted;
    }

    [InlineArray(AddressModeCount * AddressModeCount)]
    private struct EffectSamplers
    {
        private ComPtr<ID3D11SamplerState> _first;
    }

    [InlineArray(EffectBlendCount)]
    private struct EffectBlends
    {
        private ComPtr<ID3D11BlendState> _first;
    }

    private struct EffectResources
    {
        public ComPtr<ID3D11VertexShader> VertexShader;
        public ComPtr<ID3D11PixelShader> PixelShader;
        public ComPtr<ID3D11PixelShader> OverlayShader;
        public ComPtr<ID3D11VertexShader> CopyVertexShader;
        public ComPtr<ID3D11PixelShader> CopyShader;
        public ComPtr<ID3D11InputLayout> InputLayout;
        public ComPtr<ID3D11Buffer> Constants;
        public ComPtr<ID3D11Buffer> Vertices;
        public ComPtr<ID3D11Buffer> Indices;
        public EffectSamplers Samplers;
        public EffectBlends Blends;

        public void ReleaseShaders()
        {
            Release(ref InputLayout);
            Release(ref CopyShader);
            Release(ref CopyVertexShader);
            Release(ref OverlayShader);
            Release(ref PixelShader);
            Release(ref VertexShader);
        }

        public void Dispose()
        {
            ReleaseShaders();
            Release(ref Constants);
            Release(ref Vertices);
            Release(ref Indices);
            foreach (ref var sampler in Samplers)
                Release(ref sampler);
            foreach (ref var blend in Blends)
                Release(ref blend);
        }
    }

    private sealed class EffectShape
    {
        public ComPtr<ID3D11Buffer> Vertices;
        public ComPtr<ID3D11Buffer> Indices;
    }

    private readonly Dictionary<EffectModel, EffectShape> _effectShapes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ViewerTexture> _failedEffectTextures = new(ReferenceEqualityComparer.Instance);
    private EffectPicture? _effectPicture;
    private bool _hasEffectError;

    /// <summary> What is drawn around the model, or null for nothing. </summary>
    public EffectPlayer? Effects
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            _hasEffectError = false;
            ClearEffectShapes();
        }
    }

    private void ClearEffectShapes()
    {
        foreach (var shape in _effectShapes.Values)
        {
            shape.Vertices.Dispose();
            shape.Indices.Dispose();
        }

        _effectShapes.Clear();
        _failedEffectTextures.Clear();
        _effectPicture = null;
    }

    private void CreateEffectShaders()
    {
        ref var own = ref Own.Effects;
        own.ReleaseShaders();
        var source = GetSource("ModelViewer.hlsl", "Effects.hlsl");
        var vertex = ShaderCache.Get(source, "EffectVertexMain", "vs_5_0");
        Check(Own.Device.Get()->CreateVertexShader(vertex.Pointer, vertex.Size, null, own.VertexShader.GetAddressOf()));
        CreatePixelShader(source, "EffectMain", ref own.PixelShader);
        fixed (byte* position = "POSITION\0"u8, normal = "NORMAL\0"u8, uv = "TEXCOORD\0"u8, color = "COLOR\0"u8)
        {
            var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[]
            {
                CreateElement(position, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0),
                CreateElement(normal, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 12),
                CreateElement(color, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 24),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 40),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 48, 1),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 56, 2),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 64, 3)
            };
            Check(Own.Device.Get()->CreateInputLayout(elements, 7, vertex.Pointer, vertex.Size, own.InputLayout.GetAddressOf()));
        }
    }

    private void CreateEffectStates()
    {
        ref var own = ref Own.Effects;
        var device = Own.Device.Get();
        var constants = new EffectConstants();
        own.Constants = CreateBuffer(new ReadOnlySpan<EffectConstants>(ref constants), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            D3D11_USAGE.D3D11_USAGE_DEFAULT);
        for (var u = 0; u < AddressModeCount; ++u)
        for (var v = 0; v < AddressModeCount; ++v)
        {
            var sampler = D3D11_SAMPLER_DESC.DEFAULT;
            sampler.AddressU = GetAddressMode(u);
            sampler.AddressV = GetAddressMode(v);
            Check(device->CreateSamplerState(&sampler, own.Samplers[u * AddressModeCount + v].GetAddressOf()));
        }

        // The colors have the opacity in them already.
        CreateBlend(EffectBlend.Normal, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA);
        CreateBlend(EffectBlend.Multiply, D3D11_BLEND.D3D11_BLEND_ZERO, D3D11_BLEND.D3D11_BLEND_SRC_COLOR);
        CreateBlend(EffectBlend.Add, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ONE);
        CreateBlend(EffectBlend.Subtract, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_ONE,
            D3D11_BLEND_OP.D3D11_BLEND_OP_REV_SUBTRACT);
        CreateBlend(EffectBlend.Screen, D3D11_BLEND.D3D11_BLEND_ONE, D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA);
        return;

        static D3D11_TEXTURE_ADDRESS_MODE GetAddressMode(int number)
            => number switch
            {
                1 => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                2 => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_MIRROR,
                _ => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP
            };

        void CreateBlend(EffectBlend kind, D3D11_BLEND source, D3D11_BLEND target, D3D11_BLEND_OP operation = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD)
        {
            var blend = D3D11_BLEND_DESC.DEFAULT;
            blend.IndependentBlendEnable = true;
            blend.RenderTarget[0].BlendEnable = true;
            blend.RenderTarget[0].SrcBlend = source;
            blend.RenderTarget[0].DestBlend = target;
            blend.RenderTarget[0].BlendOp = operation;
            blend.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
            blend.RenderTarget[0].DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
            // The first two numbers: ambient occlusion is less where something covers it, and light glows.
            blend.RenderTarget[1] = blend.RenderTarget[0];
            blend.RenderTarget[1].SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE;
            blend.RenderTarget[1].DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
            blend.RenderTarget[1].BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
            blend.RenderTarget[1].RenderTargetWriteMask = 3;
            Check(Own.Device.Get()->CreateBlendState(&blend, Own.Effects.Blends[(int)kind].GetAddressOf()));
        }
    }

    /// <summary> Gets what the effects look like from the camera ready for the graphics card. </summary>
    private void PrepareEffects(in ViewerCamera camera)
    {
        _effectPicture = null;
        if (Effects is not { } effects || _hasEffectError)
            return;

        try
        {
            ref var own = ref Own.Effects;
            if (own.VertexShader.Get() == null)
                CreateEffectShaders();
            if (own.Constants.Get() == null)
                CreateEffectStates();

            var picture = effects.GetPicture(camera);
            if (picture.Draws.Count == 0)
                return;

            foreach (var shape in picture.Draws.Select(draw => draw.Shape).OfType<EffectModel>())
            {
                if (_effectShapes.ContainsKey(shape))
                    continue;

                var created = _effectShapes[shape] = new EffectShape();
                created.Vertices = CreateBuffer<EffectVertex>(shape.Vertices, D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER, D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
                created.Indices = CreateBuffer<ushort>(shape.Indices, D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER, D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            }

            Release(ref own.Vertices);
            Release(ref own.Indices);
            if (picture.Indices.Count > 0)
            {
                own.Vertices = CreateBuffer<EffectVertex>(CollectionsMarshal.AsSpan(picture.Vertices), D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                    D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
                own.Indices = CreateBuffer<uint>(CollectionsMarshal.AsSpan(picture.Indices), D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
                    D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            }

            _effectPicture = picture;
        }
        catch (Exception ex)
        {
            // The character can be shown without them.
            _hasEffectError = true;
            PluginLog.Error($"[Effects] The effects cannot be drawn: {ex}");
        }
    }

    private void DrawEffects(ID3D11DeviceContext* context, ID3D11PixelShader* shader)
    {
        if (_effectPicture is not { } picture)
            return;

        ref var own = ref Own.Effects;
        context->IASetInputLayout(own.InputLayout.Get());
        context->VSSetShader(own.VertexShader.Get(), null, 0);
        context->PSSetShader(shader, null, 0);
        context->RSSetState(Own.TwoSided.Get());
        var constantBuffer = own.Constants.Get();
        context->VSSetConstantBuffers(1, 1, &constantBuffer);
        context->PSSetConstantBuffers(1, 1, &constantBuffer);
        var textures = stackalloc ID3D11ShaderResourceView*[EffectLayerCount + 1];
        var samplers = stackalloc ID3D11SamplerState*[EffectLayerCount + 1];
        foreach (var draw in picture.Draws)
        {
            if (!CreateEffectConstants(draw, textures, samplers, out var constants))
                continue;

            context->UpdateSubresource((ID3D11Resource*)constantBuffer, 0, null, &constants, 0, 0);
            context->PSSetShaderResources(0, EffectLayerCount + 1, textures);
            context->PSSetSamplers(0, EffectLayerCount + 1, samplers);
            context->OMSetBlendState(own.Blends[constants.Blend].Get(), null, uint.MaxValue);
            context->OMSetDepthStencilState(draw.Particle.HidesOthers && constants.Blend == (int)EffectBlend.Normal
                ? Own.SolidDepth.Get()
                : Own.TransparentDepth.Get(), 0);

            var shape = draw.Shape == null ? null : _effectShapes[draw.Shape];
            var vertices = shape == null ? own.Vertices.Get() : shape.Vertices.Get();
            var stride = (uint)sizeof(EffectVertex);
            var offset = 0u;
            context->IASetVertexBuffers(0, 1, &vertices, &stride, &offset);
            context->IASetIndexBuffer(shape == null ? own.Indices.Get() : shape.Indices.Get(),
                shape == null ? DXGI_FORMAT.DXGI_FORMAT_R32_UINT : DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
            context->DrawIndexed((uint)draw.Count, (uint)draw.First, 0);
        }

        // The next part of the picture needs the ones of the model again.
        context->PSSetSamplers(0, 1, Own.Sampler.GetAddressOf());
        context->PSSetSamplers(1, 1, Own.ShadowSampler.GetAddressOf());
        context->PSSetSamplers(2, 1, Own.FloorSampler.GetAddressOf());
        BindStamps(context);
    }

    /// <returns> False if a picture is missing. Pictures often cut out a shape, and there would be a bright square without them. </returns>
    private bool CreateEffectConstants(in EffectDraw draw, ID3D11ShaderResourceView** textures, ID3D11SamplerState** samplers,
        out EffectConstants result)
    {
        var particle = draw.Particle;
        result = new EffectConstants
        {
            World = draw.World,
            Color = draw.Color,
            Light = particle.LightAmount,
            Distortion = particle.DistortionStrength?.GetNumber(draw.Age) ?? 0f,
            Blend = (int)(particle.Blend is EffectBlend.Multiply or EffectBlend.Add or EffectBlend.Subtract or EffectBlend.Screen
                ? particle.Blend
                : EffectBlend.Normal)
        };
        for (var i = 0; i < EffectLayerCount; ++i)
        {
            (result.Uvs[i * 2], result.Uvs[i * 2 + 1]) = GetUvRows(i < particle.Uvs.Length ? particle.Uvs[i] : null, draw.Age, draw.Random);
            result.IsDistorted[i] = particle.IsDistorted[i] ? 1f : 0f;
        }

        if (particle.Edge is { } edge)
        {
            result.EdgeStrength = Math.Max(edge.Strength?.GetNumber(draw.Age) ?? 1f, 0.01f);
            result.Middle = edge.Middle.Get(draw.Age, Vector4.Zero);
            result.Edge = edge.Edge.Get(draw.Age, Vector4.Zero);
        }

        for (var i = 0; i <= EffectLayerCount; ++i)
        {
            textures[i] = null;
            samplers[i] = Own.Effects.Samplers[0].Get();
            result.Layers[i] = new EffectLayerNumbers(-1, 0, 0, 0);
            if ((i < EffectLayerCount ? particle.Layers[i] : particle.Distortion) is not { } layer)
                continue;

            var number = layer.Pictures[draw.PictureNumber % layer.Pictures.Length];
            if (number >= draw.File.Pictures.Count || draw.File.Pictures[number] is not { } picture || GetEffectTexture(picture) is var view && view == 0)
            {
                if (i < EffectLayerCount)
                    return false;

                continue;
            }

            textures[i] = (ID3D11ShaderResourceView*)view;
            samplers[i] = Own.Effects.Samplers[Math.Clamp(layer.AddressU, 0, AddressModeCount - 1) * AddressModeCount
                                               + Math.Clamp(layer.AddressV, 0, AddressModeCount - 1)].Get();
            var flags = picture.Format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_A8_UNORM => EffectLayerFlags.OnlyOpacity,
                DXGI_FORMAT.DXGI_FORMAT_R8_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC4_UNORM => EffectLayerFlags.OneChannel,
                _ => (EffectLayerFlags)0
            };
            if (layer.TakesOpacityFromColor)
                flags |= EffectLayerFlags.OpacityFromColor;
            result.Layers[i] = new EffectLayerNumbers(Math.Clamp(layer.UvSet, 0, EffectLayerCount - 1), (int)layer.Color, (int)layer.Opacity, (int)flags);
        }

        return true;
    }

    private nint GetEffectTexture(ViewerTexture texture)
    {
        if (_failedEffectTextures.Contains(texture))
            return 0;

        try
        {
            return GetTexture(texture, CreateTexture);
        }
        catch (Exception ex)
        {
            _failedEffectTextures.Add(texture);
            PluginLog.Warning($"[Effects] The graphics card does not accept a picture of {texture.Width} x {texture.Height} ({texture.Format}): {ex.Message}");
            return 0;
        }
    }

    /// <summary> Pictures turn and grow around their middle. </summary>
    private static (Vector4, Vector4) GetUvRows(EffectUv? uv, float age, Vector3 random)
    {
        if (uv == null)
            return (new Vector4(1f, 0f, 0f, 0f), new Vector4(0f, 1f, 0f, 0f));

        var (scale, scroll) = (uv.Scale.Get(age, random), uv.Scroll.Get(age, random));
        var (sine, cosine) = MathF.SinCos((uv.Turn?.GetNumber(age) ?? 0f) + (uv.RandomTurn?.GetRandom(age, random.Z) ?? 0f));
        // The picture is turned first. Turning a scaled one would skew it.
        var (x, y) = (new Vector2(cosine, -sine) * scale.X, new Vector2(sine, cosine) * scale.Y);
        return (new Vector4(x, 0.5f + scroll.X - (x.X + x.Y) / 2f, 0f), new Vector4(y, 0.5f + scroll.Y - (y.X + y.Y) / 2f, 0f));
    }
}
