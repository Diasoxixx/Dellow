using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dellow.Services.ModelViewer;

public sealed unsafe partial class ModelRenderer
{
    private const int BackgroundSlot = 11;
    private const int PlaceShadowSlot = 15;
    private const int PlaceTextureCount = 4;
    private const int PlaceShadowSize = 2048;
    // How far around the model the things of a place throw shadows, in meters.
    private const float PlaceShadowRadius = 45f;
    private const float PlaceShadowDepth = 160f;
    private const int SoftPictureSize = 512;
    // Things that are smaller in the picture than this, compared to its height, are left out.
    private const float MinimumPlaceSize = 0.0015f;
    private const float MinimumFogDistance = 60f;

    // From above, in front of the character and a little to its left.
    private static readonly Vector3 Sun = Vector3.Normalize(new Vector3(0.55f, 0.95f, 0.85f));

    [Flags]
    private enum PlaceFlags : uint
    {
        Diffuse = 1,
        SecondDiffuse = 2,
        Normal = 4,
        SecondNormal = 8,
        CutOut = 16,
        Transparent = 32
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BackgroundConstants
    {
        public Matrix4x4 PlaceTurn;
        public Matrix4x4 InverseViewProjection;
        public Matrix4x4 PlaceShadowProjection;
        public Vector3 Sky;
        public float FogDistance;
        public Vector3 Horizon;
        public float HasFloor;
        public Vector3 Target;
        public float TargetRadius;
        public Vector2 PictureScale;
        public float PictureBlur;
        public float PixelSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlaceMaterialConstants
    {
        public PlaceFlags Flags;
        public Vector3 Unused;
    }

    private struct BackgroundResources
    {
        public ComPtr<ID3D11VertexShader> ScreenShader;
        public ComPtr<ID3D11PixelShader> ColorsShader;
        public ComPtr<ID3D11PixelShader> PictureShader;
        public ComPtr<ID3D11PixelShader> CopyShader;
        public ComPtr<ID3D11PixelShader> SkyShader;
        public ComPtr<ID3D11VertexShader> PlaceVertexShader;
        public ComPtr<ID3D11PixelShader> PlaceShader;
        public ComPtr<ID3D11VertexShader> PlaceShadowVertexShader;
        public ComPtr<ID3D11PixelShader> PlaceShadowShader;
        public ComPtr<ID3D11InputLayout> PlaceLayout;
        public ComPtr<ID3D11SamplerState> PictureSampler;
        public ComPtr<ID3D11RasterizerState> MirroredOneSided;
        public ComPtr<ID3D11RasterizerState> MirroredTwoSided;
        // Leaves out what is not in the scissor rectangle.
        public ComPtr<ID3D11RasterizerState> PartOnly;
        public ComPtr<ID3D11DepthStencilState> NoDepth;
        public ComPtr<ID3D11BlendState> CutOutBlend;
        public ComPtr<ID3D11Buffer> Constants;
        public ComPtr<ID3D11DepthStencilView> PlaceShadowDepth;
        public ComPtr<ID3D11ShaderResourceView> PlaceShadowView;
        // A small copy of the picture for when it is blurred.
        public ComPtr<ID3D11RenderTargetView> SoftPictureTarget;
        public ComPtr<ID3D11ShaderResourceView> SoftPictureView;

        public void Dispose()
        {
            SoftPictureView.Dispose();
            SoftPictureTarget.Dispose();
            PlaceShadowView.Dispose();
            PlaceShadowDepth.Dispose();
            Constants.Dispose();
            CutOutBlend.Dispose();
            NoDepth.Dispose();
            PartOnly.Dispose();
            MirroredTwoSided.Dispose();
            MirroredOneSided.Dispose();
            PictureSampler.Dispose();
            DisposeShaders();
        }

        public void DisposeShaders()
        {
            Release(ref PlaceLayout);
            Release(ref PlaceShadowShader);
            Release(ref PlaceShadowVertexShader);
            Release(ref PlaceShader);
            Release(ref PlaceVertexShader);
            Release(ref SkyShader);
            Release(ref CopyShader);
            Release(ref PictureShader);
            Release(ref ColorsShader);
            Release(ref ScreenShader);
        }
    }

    private sealed class PlaceMesh
    {
        public ComPtr<ID3D11Buffer> Vertices;
        public ComPtr<ID3D11Buffer> Indices;
        public ComPtr<ID3D11Buffer> Instances;
        public ComPtr<ID3D11Buffer> Constants;
        public readonly nint[] Textures = new nint[PlaceTextureCount];
        public uint IndexCount;
        // Around each instance, in the same order as in the buffer. The mirrored ones are at the end.
        public Vector4[] Spheres = [];
        public int FirstMirrored;
        public bool IsCutOut;
        public bool IsTransparent;
        public bool HidesBackfaces;
    }

    private readonly List<PlaceMesh> _placeMeshes = [];
    private ViewerBackground _background = new ViewerBackground.Colors(new Vector3(0.3f), new Vector3(0.3f));
    private nint _pictureView;
    private (int Width, int Height) _softPictureSize;
    private bool _isSoftPictureNew;
    private float _fogDistance = MinimumFogDistance;
    private float? _shadowTurn;
    private Vector3 _roomAbove = Vector3.One;
    private Vector3 _roomAround = Vector3.One;
    private readonly Vector4[] _viewPlanes = new Vector4[5];
    private Vector3 _placeCamera;

    /// <summary> How far a place is turned around the model, around the vertical axis, in radians. </summary>
    public float BackgroundTurn { get; set; }

    /// <summary> How soft a picture is, from zero to one. Does nothing for other backgrounds. </summary>
    public float BackgroundBlur { get; set; }

    private bool IsPlace
        => _background is ViewerBackground.Place;

    /// <summary> Changes what is behind the model. It stays when the model is replaced. </summary>
    /// <returns> The textures that the graphics card does not accept, and why. </returns>
    public IReadOnlyList<string> SetBackground(ViewerBackground background)
    {
        ClearBackground();
        var problems = new List<string>();
        try
        {
            switch (background)
            {
                case ViewerBackground.Picture { Texture: var texture }:
                    _pictureView = GetTexture(texture, CreateTexture, true);
                    CreateSoftPicture(texture);
                    break;
                case ViewerBackground.Place { Scenery: var scenery }:
                    CreatePlace(scenery, problems);
                    break;
            }

            _background = background;
        }
        catch
        {
            ClearBackground();
            throw;
        }
        finally
        {
            ReleaseUnusedTextures();
        }

        return problems;
    }

    private void CreatePlace(ViewerScenery scenery, List<string> problems)
    {
        var failedTextures = new HashSet<ViewerTexture>(ReferenceEqualityComparer.Instance);
        var reach = 0f;
        foreach (var mesh in scenery.Meshes)
        {
            if (mesh.Indices.Length == 0 || mesh.Instances.Count == 0)
                continue;

            var created = new PlaceMesh
            {
                IndexCount = (uint)mesh.Indices.Length,
                IsCutOut = mesh.Material.IsCutOut && mesh.Material.Diffuse != null,
                IsTransparent = mesh.Material.IsTransparent,
                HidesBackfaces = mesh.Material.HidesBackfaces
            };
            _placeMeshes.Add(created);
            var instances = mesh.Instances.OrderBy(instance => instance.GetDeterminant() < 0f).ToArray();
            created.FirstMirrored = instances.Count(instance => instance.GetDeterminant() >= 0f);
            var (center, radius) = GetSphere(mesh);
            created.Spheres = Array.ConvertAll(instances, instance => new Vector4(Vector3.Transform(center, instance),
                radius * MathF.Sqrt(Math.Max(new Vector3(instance.M11, instance.M12, instance.M13).LengthSquared(),
                    Math.Max(new Vector3(instance.M21, instance.M22, instance.M23).LengthSquared(),
                        new Vector3(instance.M31, instance.M32, instance.M33).LengthSquared())))));
            reach = Math.Max(reach, created.Spheres.Max(sphere => sphere.AsVector3().Length() + sphere.W));

            var flags = (created.IsCutOut ? PlaceFlags.CutOut : 0) | (created.IsTransparent ? PlaceFlags.Transparent : 0);
            AddTexture(0, mesh.Material.Diffuse, PlaceFlags.Diffuse);
            AddTexture(1, mesh.Material.SecondDiffuse, PlaceFlags.SecondDiffuse);
            AddTexture(2, mesh.Material.Normal, PlaceFlags.Normal);
            AddTexture(3, mesh.Material.SecondNormal, PlaceFlags.SecondNormal);
            if (!flags.HasFlag(PlaceFlags.Diffuse))
                // Without the texture, all of it would be cut out.
                (created.IsCutOut, created.IsTransparent, flags) =
                    (false, false, flags & ~(PlaceFlags.CutOut | PlaceFlags.Transparent));
            var constants = new PlaceMaterialConstants { Flags = flags };
            created.Constants = CreateBuffer(new ReadOnlySpan<PlaceMaterialConstants>(in constants),
                D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            created.Vertices = CreateBuffer<SceneryVertex>(mesh.Vertices, D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            created.Indices = CreateBuffer<ushort>(mesh.Indices, D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
                D3D11_USAGE.D3D11_USAGE_IMMUTABLE);
            created.Instances = CreateBuffer<Matrix4x4>(instances, D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                D3D11_USAGE.D3D11_USAGE_IMMUTABLE);

            void AddTexture(int slot, ViewerTexture? texture, PlaceFlags flag)
            {
                if (texture == null || failedTextures.Contains(texture))
                    return;

                try
                {
                    created.Textures[slot] = GetTexture(texture, CreateTexture, true);
                    flags |= flag;
                }
                catch (Exception ex)
                {
                    failedTextures.Add(texture);
                    problems.Add($"{texture.Width} x {texture.Height} texture ({texture.Format}): {ex.Message}");
                }
            }
        }

        // The end of what is there disappears in it.
        _fogDistance = Math.Max(reach / 2f, MinimumFogDistance);
        _roomAbove = GetTint(scenery.Sky);
        _roomAround = GetTint(scenery.Horizon);
    }

    /// <summary> Only a part of the color, so that skin and clothes can still be judged. </summary>
    private static Vector3 GetTint(Vector3 color)
    {
        const float strength = 0.3f;
        var light = color * color;
        var brightest = Math.Max(Math.Max(light.X, light.Y), Math.Max(light.Z, 0.001f));
        return Vector3.Lerp(Vector3.One, light / brightest, strength);
    }

    private static (Vector3 Center, float Radius) GetSphere(SceneryMesh mesh)
    {
        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        foreach (var vertex in mesh.Vertices)
        {
            minimum = Vector3.Min(minimum, vertex.Position);
            maximum = Vector3.Max(maximum, vertex.Position);
        }

        return ((minimum + maximum) / 2f, Vector3.Distance(minimum, maximum) / 2f);
    }

    private void CreateSoftPicture(ViewerTexture texture)
    {
        var scale = Math.Min(1f, (float)SoftPictureSize / Math.Max(texture.Width, texture.Height));
        _softPictureSize = (Math.Max(1, (int)(texture.Width * scale)), Math.Max(1, (int)(texture.Height * scale)));
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_softPictureSize.Width,
            Height = (uint)_softPictureSize.Height,
            ArraySize = 1,
            Format = ColorFormat,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS
        };
        var device = Own.Device.Get();
        using var copy = new ComPtr<ID3D11Texture2D>();
        Check(device->CreateTexture2D(&description, null, copy.GetAddressOf()));
        var target = new D3D11_RENDER_TARGET_VIEW_DESC
        {
            Format = ColorFormat,
            ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D
        };
        Check(device->CreateRenderTargetView((ID3D11Resource*)copy.Get(), &target,
            Own.Background.SoftPictureTarget.GetAddressOf()));
        Check(device->CreateShaderResourceView((ID3D11Resource*)copy.Get(), null, Own.Background.SoftPictureView.GetAddressOf()));
        _isSoftPictureNew = true;
    }

    private void ClearBackground()
    {
        foreach (var mesh in _placeMeshes)
        {
            mesh.Vertices.Dispose();
            mesh.Indices.Dispose();
            mesh.Instances.Dispose();
            mesh.Constants.Dispose();
        }

        _placeMeshes.Clear();
        foreach (var texture in _textures)
            texture.IsInBackground = false;
        _pictureView = 0;
        Own.Background.SoftPictureView.Dispose();
        Own.Background.SoftPictureView = default;
        Own.Background.SoftPictureTarget.Dispose();
        Own.Background.SoftPictureTarget = default;
        _isSoftPictureNew = false;
        _shadowTurn = null;
        (_roomAbove, _roomAround) = (Vector3.One, Vector3.One);
        _background = new ViewerBackground.Colors(new Vector3(0.3f), new Vector3(0.3f));
    }

    /// <summary> Everything for the background that is not drawn into the picture itself. </summary>
    private void PrepareBackground(ID3D11DeviceContext* context, in ViewerCamera camera, in ViewConstants view, int width,
        int height)
    {
        var constants = new BackgroundConstants
        {
            PlaceTurn = Matrix4x4.CreateRotationY(BackgroundTurn),
            HasFloor = _floor != null ? 1f : 0f,
            Target = camera.Target,
            TargetRadius = _bounds.IsEmpty ? 1f : Math.Max(Vector3.Distance(_bounds.Minimum, _bounds.Maximum) / 2f, 0.5f),
            FogDistance = _fogDistance,
            PictureBlur = Math.Clamp(BackgroundBlur, 0f, 1f),
            PixelSize = 1f / height
        };
        // The whole body has to be visible, also while the camera looks at only a part of it.
        constants.TargetRadius = Math.Min(constants.TargetRadius, Vector3.Distance(camera.Position, camera.Target));
        Matrix4x4.Invert(view.ViewProjection, out constants.InverseViewProjection);
        var lightView = Matrix4x4.CreateLookAt(Sun * PlaceShadowDepth / 2f, Vector3.Zero, Vector3.UnitY);
        constants.PlaceShadowProjection = lightView
                                          * Matrix4x4.CreateOrthographic(PlaceShadowRadius * 2f, PlaceShadowRadius * 2f, 0f,
                                              PlaceShadowDepth);
        switch (_background)
        {
            case ViewerBackground.Colors colors:
                (constants.Sky, constants.Horizon) = (colors.Top, colors.Bottom);
                break;
            case ViewerBackground.Place { Scenery: var scenery }:
                (constants.Sky, constants.Horizon) = (scenery.Sky, scenery.Horizon);
                break;
            case ViewerBackground.Picture { Texture: var texture }:
                var ratio = (float)width / height * texture.Height / texture.Width;
                constants.PictureScale = new Vector2(Math.Min(1f, ratio), Math.Min(1f, 1f / ratio));
                break;
        }

        context->UpdateSubresource((ID3D11Resource*)Own.Background.Constants.Get(), 0, null, &constants, 0, 0);
        SetBackgroundConstants(context);
        if (_isSoftPictureNew && BackgroundBlur > 0f)
            DrawSoftPicture(context);
        if (!IsPlace)
            return;

        // The place does not change, so its shadows only have to be drawn when it turns.
        if (_shadowTurn != BackgroundTurn)
        {
            DrawPlaceShadows(context, constants);
            _shadowTurn = BackgroundTurn;
        }

        SetViewPlanes(constants.PlaceTurn * view.ViewProjection);
        _placeCamera = Vector3.TransformNormal(camera.Position, Matrix4x4.CreateRotationY(-BackgroundTurn));
    }

    private void SetBackgroundConstants(ID3D11DeviceContext* context)
    {
        context->VSSetConstantBuffers(2, 1, Own.Background.Constants.GetAddressOf());
        context->PSSetConstantBuffers(2, 1, Own.Background.Constants.GetAddressOf());
        context->PSSetSamplers(3, 1, Own.Background.PictureSampler.GetAddressOf());
    }

    private void DrawSoftPicture(ID3D11DeviceContext* context)
    {
        context->OMSetRenderTargets(1, Own.Background.SoftPictureTarget.GetAddressOf(), null);
        var viewport = new D3D11_VIEWPORT { Width = _softPictureSize.Width, Height = _softPictureSize.Height, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        DrawScreen(context, Own.Background.CopyShader.Get(), _pictureView, null);
        context->OMSetRenderTargets(0, null, null);
        context->GenerateMips(Own.Background.SoftPictureView.Get());
        _isSoftPictureNew = false;
    }

    private void DrawPlaceShadows(ID3D11DeviceContext* context, in BackgroundConstants constants)
    {
        var target = Own.Background.PlaceShadowDepth.Get();
        context->ClearDepthStencilView(target, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 1f, 0);
        context->OMSetRenderTargets(0, null, target);
        var viewport = new D3D11_VIEWPORT { Width = PlaceShadowSize, Height = PlaceShadowSize, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        context->OMSetDepthStencilState(Own.ShadowDepthState.Get(), 0);
        context->IASetInputLayout(Own.Background.PlaceLayout.Get());
        context->VSSetShader(Own.Background.PlaceShadowVertexShader.Get(), null, 0);
        SetViewPlanes(constants.PlaceTurn * constants.PlaceShadowProjection);
        // Nothing is too small or too close to the light.
        _viewPlanes[4] = new Vector4(0f, 0f, 0f, 1f);
        _placeCamera = new Vector3(float.NaN);
        foreach (var mesh in _placeMeshes)
        {
            if (mesh.IsTransparent)
                continue;

            context->PSSetShader(mesh.IsCutOut ? Own.Background.PlaceShadowShader.Get() : null, null, 0);
            DrawPlaceMesh(context, mesh, Own.ShadowRasterizer.Get());
        }
    }

    /// <summary> Fills the picture, and draws the solid parts of a place. </summary>
    private void DrawBackground(ID3D11DeviceContext* context)
    {
        if (!IsPlace)
        {
            var isSoft = BackgroundBlur > 0f && !_isSoftPictureNew;
            DrawScreen(context, _pictureView != 0 ? Own.Background.PictureShader.Get() : Own.Background.ColorsShader.Get(),
                isSoft ? (nint)Own.Background.SoftPictureView.Get() : _pictureView, Own.SolidBlend.Get());
            return;
        }

        DrawScreen(context, Own.Background.SkyShader.Get(), 0, Own.SolidBlend.Get());
        context->PSSetShaderResources(PlaceShadowSlot, 1, Own.Background.PlaceShadowView.GetAddressOf());
        context->OMSetDepthStencilState(Own.SolidDepth.Get(), 0);
        StartPlace(context);
        foreach (var mesh in _placeMeshes)
        {
            if (mesh.IsTransparent)
                continue;

            context->OMSetBlendState(mesh.IsCutOut ? Own.Background.CutOutBlend.Get() : Own.SolidBlend.Get(), null, uint.MaxValue);
            DrawPlaceMesh(context, mesh);
        }
    }

    private void DrawTransparentPlace(ID3D11DeviceContext* context)
    {
        if (!IsPlace)
            return;

        StartPlace(context);
        foreach (var mesh in _placeMeshes)
            if (mesh.IsTransparent)
                DrawPlaceMesh(context, mesh);
    }

    private void StartPlace(ID3D11DeviceContext* context)
    {
        context->IASetInputLayout(Own.Background.PlaceLayout.Get());
        context->VSSetShader(Own.Background.PlaceVertexShader.Get(), null, 0);
        context->PSSetShader(Own.Background.PlaceShader.Get(), null, 0);
    }

    private void DrawScreen(ID3D11DeviceContext* context, ID3D11PixelShader* shader, nint picture, ID3D11BlendState* blend)
    {
        context->IASetInputLayout(null);
        context->RSSetState(Own.TwoSided.Get());
        context->OMSetDepthStencilState(Own.Background.NoDepth.Get(), 0);
        context->OMSetBlendState(blend, null, uint.MaxValue);
        context->VSSetShader(Own.Background.ScreenShader.Get(), null, 0);
        context->PSSetShader(shader, null, 0);
        var view = (ID3D11ShaderResourceView*)picture;
        context->PSSetShaderResources(BackgroundSlot, 1, &view);
        context->Draw(3, 0);
        view = null;
        context->PSSetShaderResources(BackgroundSlot, 1, &view);
    }

    private void DrawPlaceMesh(ID3D11DeviceContext* context, PlaceMesh mesh, ID3D11RasterizerState* rasterizer = null)
    {
        var isReady = false;
        for (var start = 0; start < mesh.Spheres.Length; ++start)
        {
            if (!IsInView(mesh.Spheres[start]))
                continue;

            // Neighbors in the list are drawn together, but not over the border to the mirrored ones.
            var limit = start < mesh.FirstMirrored ? mesh.FirstMirrored : mesh.Spheres.Length;
            var end = start + 1;
            while (end < limit && IsInView(mesh.Spheres[end]))
                ++end;

            if (!isReady)
                Prepare();
            isReady = true;
            var isMirrored = start >= mesh.FirstMirrored;
            context->RSSetState(rasterizer != null ? rasterizer
                : mesh.HidesBackfaces ? isMirrored ? Own.Background.MirroredOneSided.Get() : Own.OneSided.Get()
                : isMirrored ? Own.Background.MirroredTwoSided.Get() : Own.TwoSided.Get());
            context->DrawIndexedInstanced(mesh.IndexCount, (uint)(end - start), 0, 0, (uint)start);
            start = end - 1;
        }

        return;

        void Prepare()
        {
            fixed (nint* textures = mesh.Textures)
                context->PSSetShaderResources(BackgroundSlot, PlaceTextureCount, (ID3D11ShaderResourceView**)textures);
            var constants = mesh.Constants.Get();
            context->PSSetConstantBuffers(3, 1, &constants);
            var buffers = stackalloc ID3D11Buffer*[] { mesh.Vertices.Get(), mesh.Instances.Get() };
            var strides = stackalloc uint[] { (uint)sizeof(SceneryVertex), (uint)sizeof(Matrix4x4) };
            var offsets = stackalloc uint[] { 0, 0 };
            context->IASetVertexBuffers(0, 2, buffers, strides, offsets);
            context->IASetIndexBuffer(mesh.Indices.Get(), DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
        }
    }

    /// <summary> The sides of the picture, and the one toward the viewer, in the directions of the place. </summary>
    private void SetViewPlanes(in Matrix4x4 projection)
    {
        var x = new Vector4(projection.M11, projection.M21, projection.M31, projection.M41);
        var y = new Vector4(projection.M12, projection.M22, projection.M32, projection.M42);
        var w = new Vector4(projection.M14, projection.M24, projection.M34, projection.M44);
        (_viewPlanes[0], _viewPlanes[1], _viewPlanes[2], _viewPlanes[3], _viewPlanes[4]) = (w + x, w - x, w + y, w - y, w);
        for (var i = 0; i < _viewPlanes.Length; ++i)
            _viewPlanes[i] /= Math.Max(_viewPlanes[i].AsVector3().Length(), 0.000001f);
    }

    private bool IsInView(Vector4 sphere)
    {
        var center = new Vector4(sphere.AsVector3(), 1f);
        foreach (var plane in _viewPlanes)
            if (Vector4.Dot(plane, center) < -sphere.W)
                return false;

        // Never true without a camera.
        return !(sphere.W < Vector3.Distance(sphere.AsVector3(), _placeCamera) * MinimumPlaceSize);
    }

    private void CreateBackgroundShaders()
    {
        ref var own = ref Own.Background;
        own.DisposeShaders();
        var source = GetSource("ModelViewer.hlsl", "Scenery.hlsl");
        var device = Own.Device.Get();
        CreateVertexShader(source, "ScreenVertexMain", ref own.ScreenShader);
        CreatePixelShader(source, "ColorsMain", ref own.ColorsShader);
        CreatePixelShader(source, "PictureMain", ref own.PictureShader);
        CreatePixelShader(source, "CopyMain", ref own.CopyShader);
        CreatePixelShader(source, "SkyMain", ref own.SkyShader);
        CreatePixelShader(source, "PlaceMain", ref own.PlaceShader);
        CreateVertexShader(source, "PlaceShadowVertexMain", ref own.PlaceShadowVertexShader);
        CreatePixelShader(source, "PlaceShadowMain", ref own.PlaceShadowShader);
        using var vertexCode = Compile(source, "PlaceVertexMain", "vs_5_0");
        var vertex = vertexCode.Get();
        Check(device->CreateVertexShader(vertex->GetBufferPointer(), vertex->GetBufferSize(), null,
            own.PlaceVertexShader.GetAddressOf()));
        fixed (byte* position = "POSITION\0"u8, normal = "NORMAL\0"u8, uv = "TEXCOORD\0"u8, color = "COLOR\0"u8,
               place = "PLACE\0"u8)
        {
            var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[]
            {
                CreateElement(position, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0),
                CreateElement(normal, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 12),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 24),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 32, 1),
                CreateElement(color, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 40),
                CreateElement(place, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 0),
                CreateElement(place, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 16, 1),
                CreateElement(place, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 32, 2),
                CreateElement(place, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 48, 3)
            };
            for (var i = 5; i < 9; ++i)
            {
                elements[i].InputSlot = 1;
                elements[i].InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_INSTANCE_DATA;
                elements[i].InstanceDataStepRate = 1;
            }

            Check(device->CreateInputLayout(elements, 9, vertex->GetBufferPointer(), vertex->GetBufferSize(),
                own.PlaceLayout.GetAddressOf()));
        }
    }

    private void CreateBackgroundResources()
    {
        ref var own = ref Own.Background;
        var device = Own.Device.Get();
        var sampler = D3D11_SAMPLER_DESC.DEFAULT;
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        Check(device->CreateSamplerState(&sampler, own.PictureSampler.GetAddressOf()));

        // Mirrored things have their triangles the other way around.
        var rasterizer = D3D11_RASTERIZER_DESC.DEFAULT;
        rasterizer.MultisampleEnable = true;
        Check(device->CreateRasterizerState(&rasterizer, own.MirroredOneSided.GetAddressOf()));
        rasterizer.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        Check(device->CreateRasterizerState(&rasterizer, own.MirroredTwoSided.GetAddressOf()));
        rasterizer.ScissorEnable = true;
        Check(device->CreateRasterizerState(&rasterizer, own.PartOnly.GetAddressOf()));

        var depth = D3D11_DEPTH_STENCIL_DESC.DEFAULT;
        depth.DepthEnable = false;
        Check(device->CreateDepthStencilState(&depth, own.NoDepth.GetAddressOf()));

        // The edges of leaves cover only some of the samples of a pixel, which keeps them smooth.
        var blend = D3D11_BLEND_DESC.DEFAULT;
        blend.AlphaToCoverageEnable = true;
        blend.IndependentBlendEnable = true;
        blend.RenderTarget[1].RenderTargetWriteMask = 0;
        blend.RenderTarget[0].RenderTargetWriteMask = 7;
        Check(device->CreateBlendState(&blend, own.CutOutBlend.GetAddressOf()));

        CreateShadowMap(PlaceShadowSize, ref own.PlaceShadowDepth, ref own.PlaceShadowView);
        var constants = new BackgroundConstants();
        own.Constants = CreateBuffer(new ReadOnlySpan<BackgroundConstants>(in constants),
            D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, D3D11_USAGE.D3D11_USAGE_DEFAULT);
    }
}
