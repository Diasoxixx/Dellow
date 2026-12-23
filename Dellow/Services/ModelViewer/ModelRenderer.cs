using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary> Where the model is seen from, and how. </summary>
/// <param name="Position"> Where the camera is. </param>
/// <param name="Target"> The point that it looks at. </param>
/// <param name="Range"> How far around the target there is something to see. </param>
public readonly record struct ViewerCamera(Vector3 Position, Vector3 Target, float Range, float Brightness);

/// <summary>
/// Draws models into a texture of its own. It shares the graphics card with the game, so all commands are recorded
/// separately and run in one go, which leaves the settings of the game as they were. Only use this from the main thread.
/// </summary>
public sealed unsafe class ModelRenderer : IDisposable
{
    public const float FieldOfView = 30f * MathF.PI / 180f;

    private const DXGI_FORMAT ColorFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
    private const DXGI_FORMAT DepthFormat = DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT;
    private const int TextureSlotCount = 7;
    private const int RowCount = 32;
    private const float SolidOpacity = 0.5f;
    // Materials that can be see-through only count as solid where they nearly are.
    private const float TransparentSolidOpacity = 0.95f;
    // Layers that lie on the skin never count as solid, since they would hide what is right behind them.
    private const float NeverSolidOpacity = 2f;

    [Flags]
    private enum MaterialFlags : uint
    {
        Normal = 1,
        Index = 2,
        Mask = 4,
        Diffuse = 8,
        Specular = 16,
        Rows = 32,
        IndexRows = 64,
        FacePaint = 128,
        FacePaintInRed = 256,
        MirroredFacePaint = 512,
        LegacyTattoo = 1024,
        LegacyTattooInRed = 2048
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ViewConstants
    {
        public Matrix4x4 ViewProjection;
        public Vector3 CameraPosition;
        public float Brightness;
        public Vector4 KeyLight;
        public Vector4 FillLight;
        public Vector4 Up;
    }

    [InlineArray(RowCount)]
    private struct Rows
    {
        private ViewerColorRow _first;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MaterialConstants
    {
        public uint Surface;
        public MaterialFlags Flags;
        public float SolidOpacity;
        public float Unused;
        public ViewerColors Colors;
        public Rows Rows;
    }

    private sealed class Mesh
    {
        public ComPtr<ID3D11Buffer> Vertices;
        public ComPtr<ID3D11Buffer> Indices;
        public uint IndexCount;
        public Vector3 Center;
        public required Material Material;
    }

    private sealed class Material
    {
        public ComPtr<ID3D11Buffer> Constants;
        public readonly nint[] Textures = new nint[TextureSlotCount];
        public bool IsTransparent;
        public bool HidesBackfaces;
        public int Layer;
    }

    private sealed class Texture
    {
        public nint View;
        public bool IsUsed;
    }

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _recorder;
    private ComPtr<ID3D11VertexShader> _vertexShader;
    private ComPtr<ID3D11PixelShader> _solidShader;
    private ComPtr<ID3D11PixelShader> _transparentShader;
    private ComPtr<ID3D11InputLayout> _inputLayout;
    private ComPtr<ID3D11SamplerState> _sampler;
    private ComPtr<ID3D11RasterizerState> _oneSided;
    private ComPtr<ID3D11RasterizerState> _twoSided;
    private ComPtr<ID3D11DepthStencilState> _solidDepth;
    private ComPtr<ID3D11DepthStencilState> _transparentDepth;
    private ComPtr<ID3D11BlendState> _solidBlend;
    private ComPtr<ID3D11BlendState> _transparentBlend;
    private ComPtr<ID3D11Buffer> _viewConstants;

    private int _width;
    private int _height;
    private ComPtr<ID3D11Texture2D> _canvas;
    private ComPtr<ID3D11RenderTargetView> _canvasView;
    private ComPtr<ID3D11Texture2D> _depth;
    private ComPtr<ID3D11DepthStencilView> _depthView;
    private ComPtr<ID3D11Texture2D> _picture;
    private ComPtr<ID3D11ShaderResourceView> _pictureView;

    private readonly List<Mesh> _meshes = [];
    private readonly List<Material> _materials = [];
    private readonly List<Texture> _textures = [];
    // Does not keep the contents of the textures in memory, only what is on the graphics card.
    private readonly ConditionalWeakTable<ViewerTexture, Texture> _knownTextures = [];

    /// <param name="device"> The Direct3D 11 device of the game. </param>
    public ModelRenderer(nint device)
    {
        if (device == 0)
            throw new InvalidOperationException("The graphics card is not ready yet.");

        try
        {
            Check(((IUnknown*)device)->QueryInterface(__uuidof<ID3D11Device>(), (void**)_device.GetAddressOf()));
            Check(_device.Get()->CreateDeferredContext(0, _recorder.GetAddressOf()));
            CreateShaders();
            CreateStates();
            var constants = new ViewConstants();
            _viewConstants = CreateBuffer(new ReadOnlySpan<ViewConstants>(ref constants),
                D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE.D3D11_USAGE_DEFAULT);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary> The drawn picture, for use as an ImGui texture. Zero before the first one. </summary>
    public nint Picture
        => (nint)_pictureView.Get();

    /// <summary> The drawn picture as a texture. </summary>
    public ID3D11Texture2D* PictureTexture
        => _picture.Get();

    /// <summary> Replaces the model. Textures that both models have stay on the graphics card. </summary>
    /// <returns> The textures that the graphics card does not accept, and why. </returns>
    public IReadOnlyList<string> SetModel(ViewerModel? model)
    {
        ClearMeshes();
        if (model == null)
        {
            ReleaseUnusedTextures();
            return [];
        }

        var problems = new List<string>();
        var materials = new Dictionary<ViewerMaterial, Material>(ReferenceEqualityComparer.Instance);
        var failedTextures = new HashSet<ViewerTexture>(ReferenceEqualityComparer.Instance);
        try
        {
            foreach (var mesh in model.Meshes)
            {
                if (!materials.TryGetValue(mesh.Material, out var material))
                    materials[mesh.Material] = material = CreateMaterial(mesh.Material, failedTextures, problems);

                var created = new Mesh
                {
                    Material = material,
                    IndexCount = (uint)mesh.Indices.Length,
                    Center = GetCenter(mesh)
                };
                _meshes.Add(created);
                created.Vertices = CreateBuffer<ViewerVertex>(mesh.Vertices, D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                    D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
                created.Indices = CreateBuffer<ushort>(mesh.Indices, D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
                    D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            }
        }
        catch
        {
            ClearMeshes();
            throw;
        }
        finally
        {
            ReleaseUnusedTextures();
        }

        return problems;
    }

    /// <summary> Draws the model into <see cref="Picture"/>. </summary>
    public void Draw(int width, int height, in ViewerCamera camera, Vector3 background)
    {
        if (width != _width || height != _height)
            CreateTargets(width, height);

        var context = _recorder.Get();
        var clearColor = stackalloc float[] { background.X, background.Y, background.Z, 1f };
        context->ClearRenderTargetView(_canvasView.Get(), clearColor);
        context->ClearDepthStencilView(_depthView.Get(), (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 1f, 0);
        context->OMSetRenderTargets(1, _canvasView.GetAddressOf(), _depthView.Get());
        var viewport = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);

        var constants = CreateView(camera, (float)width / height);
        context->UpdateSubresource((ID3D11Resource*)_viewConstants.Get(), 0, null, &constants, 0, 0);
        context->VSSetConstantBuffers(0, 1, _viewConstants.GetAddressOf());
        context->PSSetConstantBuffers(0, 1, _viewConstants.GetAddressOf());
        context->IASetInputLayout(_inputLayout.Get());
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->VSSetShader(_vertexShader.Get(), null, 0);
        context->PSSetSamplers(0, 1, _sampler.GetAddressOf());

        context->PSSetShader(_solidShader.Get(), null, 0);
        context->OMSetBlendState(_solidBlend.Get(), null, uint.MaxValue);
        context->OMSetDepthStencilState(_solidDepth.Get(), 0);
        foreach (var mesh in _meshes)
            DrawMesh(context, mesh);

        context->PSSetShader(_transparentShader.Get(), null, 0);
        context->OMSetBlendState(_transparentBlend.Get(), null, uint.MaxValue);
        context->OMSetDepthStencilState(_transparentDepth.Get(), 0);
        var position = camera.Position;
        foreach (var mesh in _meshes.Where(mesh => mesh.Material.IsTransparent).OrderBy(mesh => mesh.Material.Layer)
                     .ThenByDescending(mesh => Vector3.DistanceSquared(mesh.Center, position)))
            DrawMesh(context, mesh);

        context->ResolveSubresource((ID3D11Resource*)_picture.Get(), 0, (ID3D11Resource*)_canvas.Get(), 0, ColorFormat);

        using var commands = new ComPtr<ID3D11CommandList>();
        Check(context->FinishCommandList(false, commands.GetAddressOf()));
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        _device.Get()->GetImmediateContext(immediate.GetAddressOf());
        immediate.Get()->ExecuteCommandList(commands.Get(), true);
    }

    public void Dispose()
    {
        ClearMeshes();
        ReleaseUnusedTextures();
        ReleaseTargets();
        _viewConstants.Dispose();
        _transparentBlend.Dispose();
        _solidBlend.Dispose();
        _transparentDepth.Dispose();
        _solidDepth.Dispose();
        _twoSided.Dispose();
        _oneSided.Dispose();
        _sampler.Dispose();
        _inputLayout.Dispose();
        _transparentShader.Dispose();
        _solidShader.Dispose();
        _vertexShader.Dispose();
        _recorder.Dispose();
        _device.Dispose();
    }

    private void DrawMesh(ID3D11DeviceContext* context, Mesh mesh)
    {
        var material = mesh.Material;
        fixed (nint* textures = material.Textures)
            context->PSSetShaderResources(0, TextureSlotCount, (ID3D11ShaderResourceView**)textures);
        var constants = material.Constants.Get();
        context->PSSetConstantBuffers(1, 1, &constants);
        context->RSSetState(material.HidesBackfaces ? _oneSided.Get() : _twoSided.Get());

        var vertices = mesh.Vertices.Get();
        var stride = (uint)sizeof(ViewerVertex);
        var offset = 0u;
        context->IASetVertexBuffers(0, 1, &vertices, &stride, &offset);
        context->IASetIndexBuffer(mesh.Indices.Get(), DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
        context->DrawIndexed(mesh.IndexCount, 0, 0);
    }

    private static ViewConstants CreateView(in ViewerCamera camera, float aspectRatio)
    {
        var distance = Vector3.Distance(camera.Position, camera.Target);
        // Only as much depth as needed, so that thin layers of cloth stay in the right order.
        var near = Math.Max(distance - camera.Range, distance * 0.02f);
        var view = Matrix4x4.CreateLookAt(camera.Position, camera.Target, Vector3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(FieldOfView, aspectRatio, near, distance + camera.Range);

        var backward = Vector3.Normalize(camera.Position - camera.Target);
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
        var up = Vector3.Cross(backward, right);
        return new ViewConstants
        {
            ViewProjection = view * projection,
            CameraPosition = camera.Position,
            Brightness = camera.Brightness,
            KeyLight = new Vector4(Vector3.Normalize(backward + right * 0.6f + up * 0.7f), 0f),
            FillLight = new Vector4(Vector3.Normalize(backward * 0.4f - right + up * 0.1f), 0f),
            Up = new Vector4(up, 0f)
        };
    }

    private static Vector3 GetCenter(ViewerMesh mesh)
    {
        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        foreach (var index in mesh.Indices)
        {
            minimum = Vector3.Min(minimum, mesh.Vertices[index].Position);
            maximum = Vector3.Max(maximum, mesh.Vertices[index].Position);
        }

        return (minimum + maximum) / 2f;
    }

    private Material CreateMaterial(ViewerMaterial source, HashSet<ViewerTexture> failedTextures, List<string> problems)
    {
        var result = new Material
        {
            // The ends of hair are too thin to be either there or not.
            IsTransparent = source.IsTransparent
                            || source.Surface is ViewerSurface.Hair or ViewerSurface.FaceHair or ViewerSurface.Tattoo,
            HidesBackfaces = source.HidesBackfaces,
            // What lies on the skin is below everything else, no matter where it is seen from.
            Layer = source.Surface switch
            {
                ViewerSurface.Tattoo => 0,
                ViewerSurface.FaceHair => 1,
                _ => 2
            }
        };
        _materials.Add(result);
        var flags = (MaterialFlags)0;
        AddTexture(0, source.Normal, MaterialFlags.Normal);
        AddTexture(1, source.Index, MaterialFlags.Index);
        AddTexture(2, source.Mask, MaterialFlags.Mask);
        AddTexture(3, source.Diffuse, MaterialFlags.Diffuse);
        AddTexture(4, source.Specular, MaterialFlags.Specular);
        AddTexture(5, source.FacePaint, MaterialFlags.FacePaint);
        AddTexture(6, source.LegacyTattoo, MaterialFlags.LegacyTattoo);
        if (source.FacePaint is { } facePaint && !HasAlpha(facePaint.Format))
            flags |= MaterialFlags.FacePaintInRed;
        if (source.LegacyTattoo is { } legacyTattoo && !HasAlpha(legacyTattoo.Format))
            flags |= MaterialFlags.LegacyTattooInRed;
        if (source.MirrorsFacePaint)
            flags |= MaterialFlags.MirroredFacePaint;

        var constants = new MaterialConstants
        {
            Surface = (uint)source.Surface,
            SolidOpacity = source.Surface switch
            {
                ViewerSurface.Tattoo => NeverSolidOpacity,
                ViewerSurface.Hair => SolidOpacity,
                _ => result.IsTransparent ? TransparentSolidOpacity : SolidOpacity
            },
            Colors = source.Colors
        };
        if (source.Rows is { Length: RowCount } rows)
        {
            flags |= MaterialFlags.Rows;
            if (source.HasIndexRows && flags.HasFlag(MaterialFlags.Index))
                flags |= MaterialFlags.IndexRows;
            rows.CopyTo(constants.Rows);
        }

        constants.Flags = flags;
        result.Constants = CreateBuffer(new ReadOnlySpan<MaterialConstants>(in constants),
            D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
        return result;

        void AddTexture(int slot, ViewerTexture? texture, MaterialFlags flag)
        {
            if (texture == null || failedTextures.Contains(texture))
                return;

            try
            {
                result.Textures[slot] = GetTexture(texture);
                flags |= flag;
            }
            catch (Exception ex)
            {
                failedTextures.Add(texture);
                problems.Add($"{texture.Width} x {texture.Height} texture ({texture.Format}): {ex.Message}");
            }
        }
    }

    private static bool HasAlpha(DXGI_FORMAT format)
        => format is not (DXGI_FORMAT.DXGI_FORMAT_R8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM
            or DXGI_FORMAT.DXGI_FORMAT_BC1_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC4_UNORM or DXGI_FORMAT.DXGI_FORMAT_BC5_UNORM);

    private nint GetTexture(ViewerTexture source)
    {
        if (!_knownTextures.TryGetValue(source, out var result) || result.View == 0)
        {
            result = new Texture { View = CreateTexture(source) };
            _textures.Add(result);
            _knownTextures.AddOrUpdate(source, result);
        }

        result.IsUsed = true;
        return result.View;
    }

    private nint CreateTexture(ViewerTexture texture)
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)texture.Width,
            Height = (uint)texture.Height,
            MipLevels = (uint)texture.Levels.Count,
            ArraySize = 1,
            Format = texture.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE
        };
        var handles = new System.Buffers.MemoryHandle[texture.Levels.Count];
        try
        {
            var data = stackalloc D3D11_SUBRESOURCE_DATA[texture.Levels.Count];
            for (var i = 0; i < handles.Length; ++i)
            {
                handles[i] = texture.Levels[i].Data.Pin();
                data[i] = new D3D11_SUBRESOURCE_DATA
                {
                    pSysMem = handles[i].Pointer,
                    SysMemPitch = (uint)texture.Levels[i].RowSize
                };
            }

            using var resource = new ComPtr<ID3D11Texture2D>();
            Check(_device.Get()->CreateTexture2D(&description, data, resource.GetAddressOf()));
            ID3D11ShaderResourceView* view;
            Check(_device.Get()->CreateShaderResourceView((ID3D11Resource*)resource.Get(), null, &view));
            return (nint)view;
        }
        finally
        {
            foreach (var handle in handles)
                handle.Dispose();
        }
    }

    /// <summary> Textures stay until <see cref="ReleaseUnusedTextures"/>, in case the next model has them too. </summary>
    private void ClearMeshes()
    {
        foreach (var mesh in _meshes)
        {
            mesh.Vertices.Dispose();
            mesh.Indices.Dispose();
        }

        foreach (var material in _materials)
            material.Constants.Dispose();
        foreach (var texture in _textures)
            texture.IsUsed = false;
        _meshes.Clear();
        _materials.Clear();
    }

    private void ReleaseUnusedTextures()
    {
        foreach (var texture in _textures.Where(texture => !texture.IsUsed))
        {
            ((ID3D11ShaderResourceView*)texture.View)->Release();
            texture.View = 0;
        }

        _textures.RemoveAll(texture => !texture.IsUsed);
    }

    private void CreateTargets(int width, int height)
    {
        ReleaseTargets();
        // Every device with Direct3D 11 supports four samples for each pixel.
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = ColorFormat,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 4 },
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
        };
        var device = _device.Get();
        Check(device->CreateTexture2D(&description, null, _canvas.GetAddressOf()));
        Check(device->CreateRenderTargetView((ID3D11Resource*)_canvas.Get(), null, _canvasView.GetAddressOf()));

        description.Format = DepthFormat;
        description.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL;
        Check(device->CreateTexture2D(&description, null, _depth.GetAddressOf()));
        Check(device->CreateDepthStencilView((ID3D11Resource*)_depth.Get(), null, _depthView.GetAddressOf()));

        description.Format = ColorFormat;
        description.SampleDesc.Count = 1;
        description.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        Check(device->CreateTexture2D(&description, null, _picture.GetAddressOf()));
        Check(device->CreateShaderResourceView((ID3D11Resource*)_picture.Get(), null, _pictureView.GetAddressOf()));
        (_width, _height) = (width, height);
    }

    private void ReleaseTargets()
    {
        (_width, _height) = (0, 0);
        _pictureView.Dispose();
        _picture.Dispose();
        _depthView.Dispose();
        _depth.Dispose();
        _canvasView.Dispose();
        _canvas.Dispose();
    }

    private void CreateShaders()
    {
        using var stream = typeof(ModelRenderer).Assembly.GetManifestResourceStream("ModelViewer.hlsl")
                           ?? throw new InvalidOperationException("The shaders of the viewer are missing.");
        using var reader = new StreamReader(stream);
        var source = Encoding.UTF8.GetBytes(reader.ReadToEnd());

        var device = _device.Get();
        using var vertexCode = Compile(source, "VertexMain", "vs_5_0");
        using var solidCode = Compile(source, "SolidMain", "ps_5_0");
        using var transparentCode = Compile(source, "TransparentMain", "ps_5_0");
        var vertex = vertexCode.Get();
        Check(device->CreateVertexShader(vertex->GetBufferPointer(), vertex->GetBufferSize(), null,
            _vertexShader.GetAddressOf()));
        Check(device->CreatePixelShader(solidCode.Get()->GetBufferPointer(), solidCode.Get()->GetBufferSize(), null,
            _solidShader.GetAddressOf()));
        Check(device->CreatePixelShader(transparentCode.Get()->GetBufferPointer(), transparentCode.Get()->GetBufferSize(),
            null, _transparentShader.GetAddressOf()));

        fixed (byte* position = "POSITION\0"u8, normal = "NORMAL\0"u8, uv = "TEXCOORD\0"u8)
        {
            var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[]
            {
                CreateElement(position, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0),
                CreateElement(normal, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 12),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 24),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 32, 1),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, 40, 2)
            };
            Check(device->CreateInputLayout(elements, 5, vertex->GetBufferPointer(), vertex->GetBufferSize(),
                _inputLayout.GetAddressOf()));
        }

        return;

        static D3D11_INPUT_ELEMENT_DESC CreateElement(byte* name, DXGI_FORMAT format, uint offset, uint number = 0)
            => new()
            {
                SemanticName = (sbyte*)name,
                SemanticIndex = number,
                Format = format,
                AlignedByteOffset = offset,
                InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA
            };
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
            throw new InvalidOperationException($"The shaders of the viewer do not work here: {message}");
        }
    }

    private void CreateStates()
    {
        var device = _device.Get();
        var sampler = D3D11_SAMPLER_DESC.DEFAULT;
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_ANISOTROPIC;
        sampler.MaxAnisotropy = 8;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        Check(device->CreateSamplerState(&sampler, _sampler.GetAddressOf()));

        var rasterizer = D3D11_RASTERIZER_DESC.DEFAULT;
        rasterizer.FrontCounterClockwise = true;
        rasterizer.MultisampleEnable = true;
        Check(device->CreateRasterizerState(&rasterizer, _oneSided.GetAddressOf()));
        rasterizer.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        Check(device->CreateRasterizerState(&rasterizer, _twoSided.GetAddressOf()));

        var depth = D3D11_DEPTH_STENCIL_DESC.DEFAULT;
        Check(device->CreateDepthStencilState(&depth, _solidDepth.GetAddressOf()));
        depth.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        Check(device->CreateDepthStencilState(&depth, _transparentDepth.GetAddressOf()));

        // The picture itself always stays opaque, so only the color is written.
        var blend = D3D11_BLEND_DESC.DEFAULT;
        blend.RenderTarget[0].RenderTargetWriteMask = 7;
        Check(device->CreateBlendState(&blend, _solidBlend.GetAddressOf()));
        blend.RenderTarget[0].BlendEnable = true;
        blend.RenderTarget[0].SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA;
        blend.RenderTarget[0].DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        Check(device->CreateBlendState(&blend, _transparentBlend.GetAddressOf()));
    }

    private ComPtr<ID3D11Buffer> CreateBuffer<T>(ReadOnlySpan<T> contents, D3D11_BIND_FLAG use, D3D11_USAGE usage)
        where T : unmanaged
    {
        var result = new ComPtr<ID3D11Buffer>();
        fixed (T* pointer = contents)
        {
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = checked((uint)(contents.Length * sizeof(T))),
                Usage = usage,
                BindFlags = (uint)use
            };
            var data = new D3D11_SUBRESOURCE_DATA { pSysMem = pointer };
            Check(_device.Get()->CreateBuffer(&description, &data, result.GetAddressOf()));
        }

        return result;
    }

    private static void Check(HRESULT result)
        => Marshal.ThrowExceptionForHR(result);
}
