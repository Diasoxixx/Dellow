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
public readonly record struct ViewerCamera(Vector3 Position, Vector3 Target, float Brightness);

/// <summary>
/// Draws models into a texture of its own. It shares the graphics card with the game, so all commands are recorded
/// separately and run in one go, which leaves the settings of the game as they were. Only use this from the main thread.
/// </summary>
public sealed unsafe partial class ModelRenderer : IDisposable
{
    public const float FieldOfView = 30f * MathF.PI / 180f;

    private const DXGI_FORMAT ColorFormat = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
    private const DXGI_FORMAT DepthFormat = DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT;
    private const DXGI_FORMAT ShadowFormat = DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS;
    private const DXGI_FORMAT ShadowViewFormat = DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT;
    private const int TextureSlotCount = 7;
    // The slots after the ones of the materials.
    private const int TileNormalsSlot = 7;
    private const int TileOrbSlot = 8;
    private const int ShadowSlot = 9;
    private const int FloorSlot = 10;
    // The ones in between are for the background.
    private const int SpheresSlot = 16;
    private const int ShadowSize = 2048;
    private const int FloorSize = 512;
    // What is higher above the floor than this does not darken it, in meters.
    private const float FloorShadowHeight = 0.4f;
    // Heels can reach a little below the floor.
    private const float MaximumFloorDepth = 0.05f;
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
        LegacyTattooInRed = 2048,
        TileNormals = 4096,
        TileOrb = 8192,
        Spheres = 16384,
        VertexColors = 32768
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ViewConstants
    {
        public Matrix4x4 ViewProjection;
        public Vector3 CameraPosition;
        public float Brightness;
        public Vector4 KeyLight;
        public Vector4 FillLight;
        public Vector3 Up;
        public float HasPose;
        public Matrix4x4 ShadowProjection;
        // The point below the model, and how far the shadow around it reaches.
        public Vector3 Floor;
        public float FloorRadius;
        public float ShadowRadius;
        public float FloorShadowHeight;
        public Vector2 Unused;
        public Vector4 RoomAbove;
        public Vector4 RoomAround;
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
        // Which pictures are on it.
        public float StampNumber;
        public ViewerColors Colors;
        public Vector4 Glow;
        public Vector4 EyeWhite;
        // The last number is how strong the normal map is.
        public Vector4 Tint;
        public Vector4 SkinTile;
        // The last number is the roughness of the lips.
        public Vector4 Sheen;
        // Which ball an eye reflects, how much, and how deep the iris is.
        public Vector4 Eye;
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

    /// <summary> Around all points that follow a bone, before it moves. </summary>
    private struct BoneBox
    {
        public Vector3 Minimum = new(float.MaxValue);
        public Vector3 Maximum = new(float.MinValue);

        public BoneBox()
        { }

        public readonly bool IsEmpty
            => Minimum.X > Maximum.X;

        public void Add(Vector3 point)
        {
            Minimum = Vector3.Min(Minimum, point);
            Maximum = Vector3.Max(Maximum, point);
        }

        public void Add(in BoneBox box, in Matrix4x4 movement)
        {
            if (box.IsEmpty)
                return;

            for (var i = 0; i < 8; ++i)
            {
                Add(Vector3.Transform(new Vector3((i & 1) == 0 ? box.Minimum.X : box.Maximum.X,
                    (i & 2) == 0 ? box.Minimum.Y : box.Maximum.Y, (i & 4) == 0 ? box.Minimum.Z : box.Maximum.Z), movement));
            }
        }
    }

    private sealed class Material
    {
        public ComPtr<ID3D11Buffer> Constants;
        public readonly nint[] Textures = new nint[TextureSlotCount];
        public bool IsTransparent;
        public bool HidesBackfaces;
        public bool CastsShadow;
        public bool IsGlowing;
        public int Layer;
    }

    private sealed class Texture
    {
        public nint View;
        public bool IsUsed;
        public bool IsInBackground;
    }

    /// <summary> Everything that Direct3D writes to directly. </summary>
    private struct Resources
    {
        public ComPtr<ID3D11Device> Device;
        public ComPtr<ID3D11DeviceContext> Recorder;
        public ComPtr<ID3D11VertexShader> VertexShader;
        public ComPtr<ID3D11PixelShader> SolidShader;
        public ComPtr<ID3D11PixelShader> TransparentShader;
        public ComPtr<ID3D11VertexShader> ShadowVertexShader;
        public ComPtr<ID3D11PixelShader> ShadowShader;
        public ComPtr<ID3D11VertexShader> HeightVertexShader;
        public ComPtr<ID3D11VertexShader> FloorVertexShader;
        public ComPtr<ID3D11PixelShader> FloorShader;
        public ComPtr<ID3D11InputLayout> InputLayout;
        public ComPtr<ID3D11SamplerState> Sampler;
        public ComPtr<ID3D11SamplerState> ShadowSampler;
        public ComPtr<ID3D11SamplerState> FloorSampler;
        public ComPtr<ID3D11RasterizerState> ShadowRasterizer;
        public ComPtr<ID3D11RasterizerState> OneSided;
        public ComPtr<ID3D11RasterizerState> TwoSided;
        public ComPtr<ID3D11DepthStencilState> ShadowDepthState;
        public ComPtr<ID3D11DepthStencilState> SolidDepth;
        public ComPtr<ID3D11DepthStencilState> TransparentDepth;
        public ComPtr<ID3D11BlendState> SolidBlend;
        public ComPtr<ID3D11BlendState> TransparentBlend;
        public ComPtr<ID3D11BlendState> ModelBlend;
        public ComPtr<ID3D11BlendState> TransparentModelBlend;
        public ComPtr<ID3D11SamplerState> StampSampler;
        public ComPtr<ID3D11Buffer> StampConstants;
        public ComPtr<ID3D11Buffer> ViewConstants;
        public ComPtr<ID3D11DepthStencilView> ShadowDepth;
        public ComPtr<ID3D11ShaderResourceView> ShadowView;
        public ComPtr<ID3D11DepthStencilView> FloorDepth;
        public ComPtr<ID3D11ShaderResourceView> FloorView;
        public ComPtr<ID3D11Buffer> BoneBuffer;
        public ComPtr<ID3D11ShaderResourceView> BoneView;
        public BackgroundResources Background;
        public PostResources Post;
        public EffectResources Effects;
    }

    // Pinned, because Direct3D gets the address of these fields, and the garbage collector could move them in the meantime.
    private readonly Resources[] _resources = GC.AllocateArray<Resources>(1, true);

    private ref Resources Own
        => ref _resources[0];

    private readonly List<Mesh> _meshes = [];
    private readonly List<Material> _materials = [];
    private readonly List<Texture> _textures = [];
    // Does not keep the contents of the textures in memory, only what is on the graphics card.
    private readonly ConditionalWeakTable<object, Texture> _knownTextures = [];
    private nint _tileNormals;
    private nint _tileOrb;
    private nint _spheres;

    private Matrix4x4[] _pose = [];
    private BoneBox[] _boneBoxes = [];
    // Around the points that do not follow any bone.
    private BoneBox _fixedBox = new();
    private BoneBox _bounds = new();
    private float? _floor;
    private bool _hasPose;
    private bool _isPoseNew;

    /// <param name="device"> The Direct3D 11 device of the game. </param>
    public ModelRenderer(nint device)
    {
        if (device == 0)
            throw new InvalidOperationException("The graphics card is not ready yet.");

        try
        {
            Check(((IUnknown*)device)->QueryInterface(__uuidof<ID3D11Device>(), (void**)Own.Device.GetAddressOf()));
            Check(Own.Device.Get()->CreateDeferredContext(0, Own.Recorder.GetAddressOf()));
            CreateStates();
            CreateStampResources();
            CreateBackgroundResources();
            try
            {
                CreateShaders();
                CreateBackgroundShaders();
                CreatePostResources();
            }
            catch (Exception ex)
            {
                UsePlainPicture(ex);
            }

            AddPostPasses();
            CreateShadowMap(ShadowSize, ref Own.ShadowDepth, ref Own.ShadowView);
            CreateShadowMap(FloorSize, ref Own.FloorDepth, ref Own.FloorView);
            var constants = new ViewConstants();
            Own.ViewConstants = CreateBuffer(new ReadOnlySpan<ViewConstants>(ref constants),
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
        => _targets == null ? 0 : (nint)_targets.Picture.View;

    /// <summary> The drawn picture as a texture. </summary>
    public ID3D11Texture2D* PictureTexture
        => _targets == null ? null : _targets.Picture.Texture;

    /// <summary> Whether the model itself is drawn. Without it, there is still the background with the shadow of the model. </summary>
    public bool ShowsModel { get; set; } = true;

    /// <summary> Replaces the model, without a pose. Textures that both models have stay on the graphics card. </summary>
    /// <returns> The textures that the graphics card does not accept, and why. </returns>
    public IReadOnlyList<string> SetModel(ViewerModel? model)
    {
        ClearMeshes();
        KeepStampPictures();
        if (model == null)
        {
            ReleaseUnusedTextures();
            return [];
        }

        var problems = new List<string>();
        // Two pieces can share a material, but not the pictures on it.
        var materials = new Dictionary<ViewerMaterial, Dictionary<int, Material>>(ReferenceEqualityComparer.Instance);
        var failedTextures = new HashSet<ViewerTexture>(ReferenceEqualityComparer.Instance);
        try
        {
            _tileNormals = GetTiles(model.TileNormals, problems);
            _tileOrb = GetTiles(model.TileOrb, problems);
            _spheres = GetTiles(model.Spheres, problems);
            var sizes = Sizes.GetValue(model, MeasureNow);
            CreateBones(model, sizes);
            foreach (var (number, mesh) in model.Meshes.Index())
            {
                if (!materials.TryGetValue(mesh.Material, out var variants))
                    materials[mesh.Material] = variants = [];
                var stampNumber = GetStampNumber(mesh);
                if (!variants.TryGetValue(stampNumber, out var material))
                    variants[stampNumber] = material = CreateMaterial(mesh.Material, stampNumber, failedTextures, problems);

                var created = new Mesh
                {
                    Material = material,
                    IndexCount = (uint)mesh.Indices.Length,
                    Center = sizes.Centers[number]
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

    /// <summary> Moves the bones of the model. </summary>
    /// <param name="bones">
    /// For each of <see cref="ViewerModel.Bones"/>, the change from where it is in the model to where it should be, for
    /// row vectors. Bones without one stay where they are, so an empty list brings back the original pose.
    /// </param>
    public void SetPose(ReadOnlySpan<Matrix4x4> bones)
    {
        _hasPose = bones.Length > 0 && _pose.Length > 0;
        if (!_hasPose)
        {
            Array.Fill(_pose, Matrix4x4.Identity);
        }
        else
        {
            var count = Math.Min(bones.Length, _pose.Length);
            bones[..count].CopyTo(_pose);
            _pose.AsSpan(count).Fill(Matrix4x4.Identity);
        }

        _isPoseNew = _hasPose;
        _bounds = _fixedBox;
        for (var i = 0; i < _pose.Length; ++i)
            _bounds.Add(_boneBoxes[i], _pose[i]);
    }

    /// <summary> Draws the model into <see cref="Picture"/>. </summary>
    public void Draw(int width, int height, in ViewerCamera camera)
    {
        if (_targets == null || width != _targets.Width || height != _targets.Height)
            CreateTargets(width, height);
        Draw(_targets!, camera);
    }

    private void Draw(PictureTargets targets, in ViewerCamera camera)
    {
        var (width, height) = (targets.SceneWidth, targets.SceneHeight);
        var context = Own.Recorder.Get();
        var constants = CreateView(camera, (float)targets.Width / targets.Height);
        var postView = CreatePostView(camera, (float)targets.Width / targets.Height);
        try
        {
            context->UpdateSubresource((ID3D11Resource*)Own.ViewConstants.Get(), 0, null, &constants, 0, 0);
            if (_isPoseNew)
            {
                fixed (Matrix4x4* pose = _pose)
                    context->UpdateSubresource((ID3D11Resource*)Own.BoneBuffer.Get(), 0, null, pose, 0, 0);
                _isPoseNew = false;
            }

            UpdateStamps(context);
            StartScene(context);
            context->OMSetDepthStencilState(Own.ShadowDepthState.Get(), 0);
            DrawShadowMap(context, Own.ShadowDepth.Get(), ShadowSize, Own.ShadowVertexShader.Get(), Own.ShadowShader.Get());
            if (_floor != null)
                DrawShadowMap(context, Own.FloorDepth.Get(), FloorSize, Own.HeightVertexShader.Get(), null);

            PrepareBackground(context, camera, constants, width, height);
            if (ShowsModel)
                PrepareEffects(camera);
            for (var top = 0; top < height; top += targets.Canvas.Height)
            for (var left = 0; left < width; left += targets.Canvas.Width)
            {
                if (top > 0 || left > 0)
                {
                    // Large pictures take a while, and the graphics card does nothing else during a single list.
                    Execute(context);
                    StartScene(context);
                    SetBackgroundConstants(context);
                }

                DrawScene(context, targets, camera, left, top);
                if (!targets.IsPlain)
                    ResolveScene(context, targets, postView, left, top);
            }

            if (targets.IsPlain)
                context->ResolveSubresource((ID3D11Resource*)targets.Picture.Texture, 0, (ID3D11Resource*)targets.Canvas.Texture, 0,
                    ColorFormat);
            else
                DrawPostPasses(context, targets, postView, camera);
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

    /// <summary> Runs what was recorded. The recorder has none of its settings after that. </summary>
    private void Execute(ID3D11DeviceContext* context)
    {
        using var commands = new ComPtr<ID3D11CommandList>();
        Check(context->FinishCommandList(false, commands.GetAddressOf()));
        using var immediate = new ComPtr<ID3D11DeviceContext>();
        Own.Device.Get()->GetImmediateContext(immediate.GetAddressOf());
        immediate.Get()->ExecuteCommandList(commands.Get(), true);
    }

    /// <summary> What all parts of the scene need. </summary>
    private void StartScene(ID3D11DeviceContext* context)
    {
        context->VSSetConstantBuffers(0, 1, Own.ViewConstants.GetAddressOf());
        context->PSSetConstantBuffers(0, 1, Own.ViewConstants.GetAddressOf());
        context->VSSetShaderResources(0, 1, Own.BoneView.GetAddressOf());
        context->PSSetSamplers(0, 1, Own.Sampler.GetAddressOf());
        context->PSSetSamplers(1, 1, Own.ShadowSampler.GetAddressOf());
        context->PSSetSamplers(2, 1, Own.FloorSampler.GetAddressOf());
        BindStamps(context);
        context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->IASetInputLayout(Own.InputLayout.Get());
    }

    /// <summary> Draws the part of the scene that starts at a pixel of it, and is as large as the canvas. </summary>
    private void DrawScene(ID3D11DeviceContext* context, PictureTargets targets, in ViewerCamera camera, int left, int top)
    {
        var hidesBackground = HidesBackground && !IsPlace;
        // Only the model writes the opacity after this.
        var clearColor = stackalloc float[] { 0f, 0f, 0f, hidesBackground ? 0f : 1f };
        context->ClearRenderTargetView(targets.Canvas.Target, clearColor);
        context->ClearDepthStencilView(targets.Depth.DepthTarget, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0f, 0);
        var outputs = stackalloc ID3D11RenderTargetView*[] { targets.Canvas.Target, null };
        if (targets.Details != null)
        {
            // Places get ambient occlusion, but no direction.
            var clearDetails = stackalloc float[] { 1f, 0f, 0f, 0f };
            context->ClearRenderTargetView(targets.Details.Target, clearDetails);
            outputs[1] = targets.Details.Target;
        }

        context->OMSetRenderTargets(targets.Details == null ? 1u : 2u, outputs, targets.Depth.DepthTarget);
        var viewport = new D3D11_VIEWPORT
        {
            TopLeftX = -left, TopLeftY = -top, Width = targets.SceneWidth, Height = targets.SceneHeight, MaxDepth = 1f
        };
        context->RSSetViewports(1, &viewport);
        var shared = stackalloc ID3D11ShaderResourceView*[]
        {
            (ID3D11ShaderResourceView*)_tileNormals, (ID3D11ShaderResourceView*)_tileOrb, Own.ShadowView.Get(), Own.FloorView.Get()
        };
        context->PSSetShaderResources(TileNormalsSlot, FloorSlot - TileNormalsSlot + 1, shared);
        var spheres = (ID3D11ShaderResourceView*)_spheres;
        context->PSSetShaderResources(SpheresSlot, 1, &spheres);
        if (!hidesBackground)
            DrawBackground(context);

        context->IASetInputLayout(Own.InputLayout.Get());
        context->VSSetShader(Own.VertexShader.Get(), null, 0);

        context->PSSetShader(Own.SolidShader.Get(), null, 0);
        context->OMSetBlendState(Own.ModelBlend.Get(), null, uint.MaxValue);
        context->OMSetDepthStencilState(Own.SolidDepth.Get(), 0);
        if (ShowsModel)
            foreach (var mesh in _meshes)
                DrawMesh(context, mesh);

        context->OMSetBlendState(Own.TransparentBlend.Get(), null, uint.MaxValue);
        context->OMSetDepthStencilState(Own.TransparentDepth.Get(), 0);
        DrawTransparentPlace(context);
        // The ground of a place has this shadow already.
        if (_floor != null && !IsPlace && !hidesBackground)
        {
            // The corners follow from the number of the vertex. The floor cannot be seen from below.
            context->IASetInputLayout(null);
            context->RSSetState(Own.OneSided.Get());
            context->VSSetShader(Own.FloorVertexShader.Get(), null, 0);
            context->PSSetShader(Own.FloorShader.Get(), null, 0);
            context->Draw(6, 0);
        }

        context->IASetInputLayout(Own.InputLayout.Get());
        context->VSSetShader(Own.VertexShader.Get(), null, 0);
        context->PSSetShader(Own.TransparentShader.Get(), null, 0);
        context->OMSetBlendState(Own.TransparentModelBlend.Get(), null, uint.MaxValue);
        var position = camera.Position;
        foreach (var mesh in _meshes.Where(mesh => ShowsModel && mesh.Material.IsTransparent).OrderBy(mesh => mesh.Material.Layer)
                     .ThenByDescending(mesh => Vector3.DistanceSquared(mesh.Center, position)))
            DrawMesh(context, mesh);
        // Without the model, they are drawn over the picture that has it.
        if (ShowsModel)
            DrawEffects(context, Own.Effects.PixelShader.Get());

        // The canvas is read next.
        context->OMSetRenderTargets(0, null, null);
    }

    public void Dispose()
    {
        ClearMeshes();
        ClearEffectShapes();
        ClearBackground();
        ReleaseUnusedTextures();
        ReleaseTargets();
        ReleaseOverlay();
        ReleasePostPasses();
        Own.Effects.Dispose();
        Own.Post.Dispose();
        Own.Background.Dispose();
        Own.FloorView.Dispose();
        Own.FloorDepth.Dispose();
        Own.ShadowView.Dispose();
        Own.ShadowDepth.Dispose();
        Own.ViewConstants.Dispose();
        Own.StampConstants.Dispose();
        Own.StampSampler.Dispose();
        Own.TransparentModelBlend.Dispose();
        Own.ModelBlend.Dispose();
        Own.TransparentBlend.Dispose();
        Own.SolidBlend.Dispose();
        Own.TransparentDepth.Dispose();
        Own.SolidDepth.Dispose();
        Own.ShadowDepthState.Dispose();
        Own.ShadowRasterizer.Dispose();
        Own.TwoSided.Dispose();
        Own.OneSided.Dispose();
        Own.FloorSampler.Dispose();
        Own.ShadowSampler.Dispose();
        Own.Sampler.Dispose();
        ReleaseShaders();
        Own.Recorder.Dispose();
        Own.Device.Dispose();
    }

    /// <summary> Draws how far everything that casts a shadow is away. </summary>
    private void DrawShadowMap(ID3D11DeviceContext* context, ID3D11DepthStencilView* target, int size,
        ID3D11VertexShader* vertexShader, ID3D11PixelShader* pixelShader)
    {
        context->ClearDepthStencilView(target, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 1f, 0);
        context->OMSetRenderTargets(0, null, target);
        var viewport = new D3D11_VIEWPORT { Width = size, Height = size, MaxDepth = 1f };
        context->RSSetViewports(1, &viewport);
        context->VSSetShader(vertexShader, null, 0);
        context->PSSetShader(pixelShader, null, 0);
        foreach (var mesh in _meshes.Where(mesh => mesh.Material.CastsShadow))
            DrawMesh(context, mesh, Own.ShadowRasterizer.Get());
    }

    private void DrawMesh(ID3D11DeviceContext* context, Mesh mesh, ID3D11RasterizerState* rasterizer = null)
    {
        var material = mesh.Material;
        fixed (nint* textures = material.Textures)
            context->PSSetShaderResources(0, TextureSlotCount, (ID3D11ShaderResourceView**)textures);
        var constants = material.Constants.Get();
        context->PSSetConstantBuffers(1, 1, &constants);
        context->RSSetState(rasterizer != null ? rasterizer
            : material.HidesBackfaces ? Own.OneSided.Get() : Own.TwoSided.Get());

        var vertices = mesh.Vertices.Get();
        var stride = (uint)sizeof(ViewerVertex);
        var offset = 0u;
        context->IASetVertexBuffers(0, 1, &vertices, &stride, &offset);
        context->IASetIndexBuffer(mesh.Indices.Get(), DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
        context->DrawIndexed(mesh.IndexCount, 0, 0);
    }

    /// <summary> Everything closer than this is cut off. </summary>
    private static float GetNear(in ViewerCamera camera)
        => Vector3.Distance(camera.Position, camera.Target) * 0.02f;

    private ViewConstants CreateView(in ViewerCamera camera, float aspectRatio)
    {
        var bounds = _bounds.IsEmpty
            ? new ViewerBounds(Vector3.Zero, Vector3.Zero)
            : new ViewerBounds(_bounds.Minimum, _bounds.Maximum);
        // Near things get large numbers and the horizon gets zero. That is how the numbers are precise enough for thin layers
        // of cloth and for a place that has no end.
        var near = GetNear(camera);
        var view = Matrix4x4.CreateLookAt(camera.Position, camera.Target, Vector3.UnitY);
        var scale = 1f / MathF.Tan(FieldOfView / 2f);
        var projection = new Matrix4x4(scale / aspectRatio, 0f, 0f, 0f, 0f, scale, 0f, 0f, 0f, 0f, 0f, -1f, 0f, 0f, near, 0f);

        var backward = Vector3.Normalize(camera.Position - camera.Target);
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
        var up = Vector3.Cross(backward, right);
        var keyLight = IsPlace ? Sun : Vector3.Normalize(backward + right * 0.6f + up * 0.7f);
        var radius = bounds.Radius * 1.02f;
        // The light never comes from straight above, since the camera does not either.
        var lightView = Matrix4x4.CreateLookAt(bounds.Center + keyLight * radius, bounds.Center, up);
        return new ViewConstants
        {
            ViewProjection = view * projection,
            CameraPosition = camera.Position,
            Brightness = camera.Brightness,
            KeyLight = new Vector4(keyLight, 0f),
            // The sun can be behind what is in view, so there is more light from the camera.
            FillLight = new Vector4(Vector3.Normalize(IsPlace ? backward - right * 0.3f : backward * 0.4f - right + up * 0.1f), 0f),
            Up = IsPlace ? Vector3.UnitY : up,
            HasPose = _hasPose ? 1f : 0f,
            ShadowProjection = lightView * Matrix4x4.CreateOrthographic(radius * 2f, radius * 2f, 0f, radius * 2f),
            ShadowRadius = radius,
            Floor = bounds.Center with { Y = _floor ?? 0f },
            FloorRadius = Math.Max(bounds.Maximum.X - bounds.Minimum.X, bounds.Maximum.Z - bounds.Minimum.Z) / 2f
                          + FloorShadowHeight,
            FloorShadowHeight = FloorShadowHeight,
            RoomAbove = new Vector4(_roomAbove, 0f),
            RoomAround = new Vector4(_roomAround, 0f)
        };
    }

    /// <summary> Measures a model ahead, as it takes a moment to go through all of its points. Can be used from every thread. </summary>
    internal static void Measure(ViewerModel model)
        => Sizes.GetValue(model, MeasureNow);

    // The same model is shown again after others, such as when the fixed gear is compared with the old one.
    private static readonly ConditionalWeakTable<ViewerModel, ModelSizes> Sizes = [];

    /// <param name="BoneBoxes"> How far each bone reaches. </param>
    /// <param name="FixedBox"> The points that have no bones. </param>
    /// <param name="Centers"> The middle of each mesh. </param>
    private sealed record ModelSizes(BoneBox[] BoneBoxes, BoneBox FixedBox, Vector3[] Centers);

    private static ModelSizes MeasureNow(ViewerModel model)
    {
        var boxes = new List<BoneBox>();
        foreach (var _ in model.Bones)
            boxes.Add(new BoneBox());
        var fixedBox = new BoneBox();
        // Meshes keep the points of the parts that are not shown, and those must not count.
        foreach (var vertex in model.Meshes.SelectMany(GetUsedVertices))
        {
            var hasBone = false;
            for (var i = 0; i < ViewerBoneWeights.Count; ++i)
            {
                if (vertex.Weights.Amounts[i] == 0)
                    continue;

                hasBone = true;
                var bone = vertex.Weights.Bones[i];
                while (boxes.Count <= bone)
                    boxes.Add(new BoneBox());
                CollectionsMarshal.AsSpan(boxes)[bone].Add(vertex.Position);
            }

            if (!hasBone)
                fixedBox.Add(vertex.Position);
        }

        return new ModelSizes([.. boxes], fixedBox, [.. model.Meshes.Select(GetCenter)]);
    }

    /// <summary> Prepares the bones for the vertex shader. </summary>
    private void CreateBones(ViewerModel model, ModelSizes sizes)
    {
        (_boneBoxes, _fixedBox) = (sizes.BoneBoxes, sizes.FixedBox);
        _pose = new Matrix4x4[_boneBoxes.Length];
        SetPose([]);
        // Only characters stand on something.
        _floor = model.Face != null && !_bounds.IsEmpty ? Math.Clamp(_bounds.Minimum.Y, -MaximumFloorDepth, 0f) : null;
        if (_pose.Length == 0)
            return;

        var description = new D3D11_BUFFER_DESC
        {
            ByteWidth = checked((uint)(_pose.Length * sizeof(Matrix4x4))),
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
            StructureByteStride = (uint)sizeof(Matrix4x4)
        };
        Check(Own.Device.Get()->CreateBuffer(&description, null, Own.BoneBuffer.GetAddressOf()));
        Check(Own.Device.Get()->CreateShaderResourceView((ID3D11Resource*)Own.BoneBuffer.Get(), null, Own.BoneView.GetAddressOf()));
    }

    private static IEnumerable<ViewerVertex> GetUsedVertices(ViewerMesh mesh)
    {
        var isUsed = new bool[mesh.Vertices.Length];
        foreach (var index in mesh.Indices)
        {
            if (isUsed[index])
                continue;

            isUsed[index] = true;
            yield return mesh.Vertices[index];
        }
    }

    private void CreateShadowMap(int size, ref ComPtr<ID3D11DepthStencilView> target,
        ref ComPtr<ID3D11ShaderResourceView> view)
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)size,
            Height = (uint)size,
            MipLevels = 1,
            ArraySize = 1,
            Format = ShadowFormat,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE)
        };
        using var texture = new ComPtr<ID3D11Texture2D>();
        Check(Own.Device.Get()->CreateTexture2D(&description, null, texture.GetAddressOf()));
        var targetDescription = new D3D11_DEPTH_STENCIL_VIEW_DESC
        {
            Format = DepthFormat,
            ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D
        };
        Check(Own.Device.Get()->CreateDepthStencilView((ID3D11Resource*)texture.Get(), &targetDescription,
            target.GetAddressOf()));
        var viewDescription = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = ShadowViewFormat,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D
        };
        viewDescription.Texture2D.MipLevels = 1;
        Check(Own.Device.Get()->CreateShaderResourceView((ID3D11Resource*)texture.Get(), &viewDescription,
            view.GetAddressOf()));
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

    private Material CreateMaterial(ViewerMaterial source, int stampNumber, HashSet<ViewerTexture> failedTextures, List<string> problems)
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
        // Eyelashes and the like would only leave stains, and glass lets the light through.
        result.CastsShadow = !source.IsTransparent
                             && source.Surface is not (ViewerSurface.Tattoo or ViewerSurface.FaceHair)
                             || source.Surface == ViewerSurface.Hair;
        result.IsGlowing = source.Glow != Vector3.Zero || source.Rows?.Any(row => row.Emissive != Vector3.Zero) == true;
        _materials.Add(result);
        var flags = (MaterialFlags)0;
        AddTexture(0, source.Normal, MaterialFlags.Normal);
        AddTexture(1, source.Index, MaterialFlags.Index);
        AddTexture(2, source.Mask, MaterialFlags.Mask);
        AddTexture(3, source.Diffuse, MaterialFlags.Diffuse);
        AddTexture(4, source.Specular, MaterialFlags.Specular);
        AddTexture(5, source.FacePaint, MaterialFlags.FacePaint);
        AddTexture(6, source.LegacyTattoo, MaterialFlags.LegacyTattoo);
        if (source.FacePaint is { } facePaint && !HasOnlyAlpha(facePaint.Format))
            flags |= MaterialFlags.FacePaintInRed;
        if (source.LegacyTattoo is { } legacyTattoo && !HasOnlyAlpha(legacyTattoo.Format))
            flags |= MaterialFlags.LegacyTattooInRed;
        if (source.MirrorsFacePaint)
            flags |= MaterialFlags.MirroredFacePaint;

        var constants = new MaterialConstants
        {
            Surface = (uint)source.Surface,
            StampNumber = stampNumber,
            SolidOpacity = source.Surface switch
            {
                ViewerSurface.Tattoo => NeverSolidOpacity,
                ViewerSurface.Hair => SolidOpacity,
                _ when result.IsTransparent => TransparentSolidOpacity,
                ViewerSurface.Gear => source.AlphaThreshold,
                _ => SolidOpacity
            },
            Colors = source.Colors,
            Glow = new Vector4(source.Glow, 0f),
            EyeWhite = new Vector4(source.EyeWhite, 0f),
            Tint = new Vector4(source.Tint, source.NormalScale),
            SkinTile = source.SkinTile,
            Sheen = new Vector4(source.Sheen, source.LipRoughness),
            Eye = new Vector4(source.EyeSphere, source.IrisDepth, 0f)
        };
        if (source.HasVertexColors)
            flags |= MaterialFlags.VertexColors;
        if (_spheres != 0)
            flags |= MaterialFlags.Spheres;
        if (source.Rows != null || source.SkinTile.Y > 0f)
        {
            if (_tileNormals != 0)
                flags |= MaterialFlags.TileNormals;
            if (_tileOrb != 0)
                flags |= MaterialFlags.TileOrb;
        }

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
                result.Textures[slot] = GetTexture(texture, CreateTexture);
                flags |= flag;
            }
            catch (Exception ex)
            {
                failedTextures.Add(texture);
                problems.Add($"{texture.Width} x {texture.Height} texture ({texture.Format}): {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The game reads face paint from the red channel. Mods often use formats with an alpha channel that is opaque everywhere.
    /// </summary>
    private static bool HasOnlyAlpha(DXGI_FORMAT format)
        => format == DXGI_FORMAT.DXGI_FORMAT_A8_UNORM;

    /// <summary> The model is still worth showing without them. </summary>
    private nint GetTiles(ViewerTextureArray? source, List<string> problems)
    {
        if (source == null)
            return 0;

        try
        {
            return GetTexture(source, CreateTextureArray);
        }
        catch (Exception ex)
        {
            problems.Add($"{source.Width} x {source.Height} fabric patterns ({source.Format}): {ex.Message}");
            return 0;
        }
    }

    private nint GetTexture<T>(T source, Func<T, nint> create, bool isInBackground = false) where T : class
    {
        if (!_knownTextures.TryGetValue(source, out var result) || result.View == 0)
        {
            var view = UploadedTextures.Take(source);
            result = new Texture { View = view != 0 ? view : create(source) };
            _textures.Add(result);
            _knownTextures.AddOrUpdate(source, result);
        }

        if (isInBackground)
            result.IsInBackground = true;
        else
            result.IsUsed = true;
        return result.View;
    }

    /// <summary> Whether a texture is on the graphics card already. Can be asked from every thread. </summary>
    public bool Knows(object texture)
        => _knownTextures.TryGetValue(texture, out var known) && known.View != 0;

    private nint CreateTexture(ViewerTexture texture)
        => CreateTexture(Own.Device.Get(), texture);

    private nint CreateTextureArray(ViewerTextureArray texture)
        => CreateTextureArray(Own.Device.Get(), texture);

    internal static nint CreateTexture(ID3D11Device* device, ViewerTexture texture)
        => CreateTexture(device, texture.Width, texture.Height, texture.Format, texture.Levels.Count, null,
            texture.Levels.Select(level => (level.Data, level.RowSize)).ToArray());

    internal static nint CreateTextureArray(ID3D11Device* device, ViewerTextureArray texture)
        => CreateTexture(device, texture.Width, texture.Height, texture.Format, texture.Levels.Count, texture.LayerCount,
            Enumerable.Range(0, texture.LayerCount).SelectMany(layer => texture.Levels.Select(level =>
                (level.Data.Slice(layer * level.LayerSize, level.LayerSize), level.RowSize))).ToArray());

    /// <param name="layerCount"> Null for a texture that is not an array. </param>
    /// <param name="parts"> All levels of the first layer, then those of the next one. </param>
    private static nint CreateTexture(ID3D11Device* device, int width, int height, DXGI_FORMAT format, int levelCount, int? layerCount,
        (ReadOnlyMemory<byte> Data, int RowSize)[] parts)
    {
        var description = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = (uint)levelCount,
            ArraySize = (uint)(layerCount ?? 1),
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE
        };
        // An array with a single layer would otherwise look like a plain texture to the shader.
        var viewDescription = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = format,
            ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2DARRAY
        };
        viewDescription.Texture2DArray.MipLevels = (uint)levelCount;
        viewDescription.Texture2DArray.ArraySize = (uint)(layerCount ?? 1);
        var handles = new System.Buffers.MemoryHandle[parts.Length];
        var data = new D3D11_SUBRESOURCE_DATA[parts.Length];
        try
        {
            for (var i = 0; i < handles.Length; ++i)
            {
                handles[i] = parts[i].Data.Pin();
                data[i] = new D3D11_SUBRESOURCE_DATA { pSysMem = handles[i].Pointer, SysMemPitch = (uint)parts[i].RowSize };
            }

            using var resource = new ComPtr<ID3D11Texture2D>();
            fixed (D3D11_SUBRESOURCE_DATA* contents = data)
                Check(device->CreateTexture2D(&description, contents, resource.GetAddressOf()));
            ID3D11ShaderResourceView* view;
            Check(device->CreateShaderResourceView((ID3D11Resource*)resource.Get(),
                layerCount == null ? null : &viewDescription, &view));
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
        _gearNumbers.Clear();
        Own.BoneView.Dispose();
        Own.BoneView = default;
        Own.BoneBuffer.Dispose();
        Own.BoneBuffer = default;
        (_tileNormals, _tileOrb, _spheres) = (0, 0, 0);
        (_pose, _boneBoxes, _floor) = ([], [], null);
        (_fixedBox, _bounds) = (new BoneBox(), new BoneBox());
        (_hasPose, _isPoseNew) = (false, false);
    }

    private void ReleaseUnusedTextures()
    {
        foreach (var texture in _textures.Where(texture => !texture.IsUsed && !texture.IsInBackground))
        {
            ((ID3D11ShaderResourceView*)texture.View)->Release();
            texture.View = 0;
        }

        _textures.RemoveAll(texture => texture.View == 0);
    }

    private void CreateShaders()
    {
        ReleaseShaders();
        var source = GetSource("ModelViewer.hlsl");

        var device = Own.Device.Get();
        var vertex = ShaderCache.Get(source, "VertexMain", "vs_5_0");
        Check(device->CreateVertexShader(vertex.Pointer, vertex.Size, null,
            Own.VertexShader.GetAddressOf()));
        CreateVertexShader(source, "ShadowVertexMain", ref Own.ShadowVertexShader);
        CreateVertexShader(source, "HeightVertexMain", ref Own.HeightVertexShader);
        CreateVertexShader(source, "FloorVertexMain", ref Own.FloorVertexShader);
        CreatePixelShader(source, "SolidMain", ref Own.SolidShader);
        CreatePixelShader(source, "TransparentMain", ref Own.TransparentShader);
        CreatePixelShader(source, "ShadowMain", ref Own.ShadowShader);
        CreatePixelShader(source, "FloorMain", ref Own.FloorShader);

        fixed (byte* position = "POSITION\0"u8, normal = "NORMAL\0"u8, uv = "TEXCOORD\0"u8, bones = "BLENDINDICES\0"u8,
               amounts = "BLENDWEIGHT\0"u8, upward = "BINORMAL\0"u8, color = "COLOR\0"u8)
        {
            var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[]
            {
                CreateElement(position, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0),
                CreateElement(normal, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 12),
                CreateElement(upward, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 24),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 40),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 48, 1),
                CreateElement(uv, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 56, 2),
                CreateElement(bones, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UINT, 64),
                CreateElement(bones, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UINT, 72, 1),
                CreateElement(amounts, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 80),
                CreateElement(amounts, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, 84, 1),
                CreateElement(color, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 88)
            };
            Check(device->CreateInputLayout(elements, 11, vertex.Pointer, vertex.Size,
                Own.InputLayout.GetAddressOf()));
        }
    }

    private void ReleaseShaders()
    {
        Own.Effects.ReleaseShaders();
        Release(ref Own.InputLayout);
        Release(ref Own.FloorShader);
        Release(ref Own.FloorVertexShader);
        Release(ref Own.HeightVertexShader);
        Release(ref Own.ShadowShader);
        Release(ref Own.ShadowVertexShader);
        Release(ref Own.TransparentShader);
        Release(ref Own.SolidShader);
        Release(ref Own.VertexShader);
    }

    private static void Release<T>(ref ComPtr<T> pointer) where T : unmanaged, IUnknown.Interface
    {
        pointer.Dispose();
        pointer = default;
    }

    private void CreateVertexShader(byte[] source, string entryPoint, ref ComPtr<ID3D11VertexShader> shader)
    {
        var code = ShaderCache.Get(source, entryPoint, "vs_5_0");
        Check(Own.Device.Get()->CreateVertexShader(code.Pointer, code.Size, null,
            shader.GetAddressOf()));
    }

    private void CreatePixelShader(byte[] source, string entryPoint, ref ComPtr<ID3D11PixelShader> shader)
    {
        var code = ShaderCache.Get(source, entryPoint, "ps_5_0");
        Check(Own.Device.Get()->CreatePixelShader(code.Pointer, code.Size, null,
            shader.GetAddressOf()));
    }

    private static D3D11_INPUT_ELEMENT_DESC CreateElement(byte* name, DXGI_FORMAT format, uint offset, uint number = 0)
        => new()
        {
            SemanticName = (sbyte*)name,
            SemanticIndex = number,
            Format = format,
            AlignedByteOffset = offset,
            InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA
        };

    /// <summary> The files one after the other. What they write depends on whether there is a way from light to the picture. </summary>
    private byte[] GetSource(params ReadOnlySpan<string> names)
        => GetSource(_hasLight, names);

    private static byte[] GetSource(bool hasLight, params ReadOnlySpan<string> names)
    {
        var result = new StringBuilder();
        if (hasLight)
            result.Append("#define HDR 1\n");
        foreach (var name in names)
            result.Append(ReadSource(name)).Append('\n');
        return Encoding.UTF8.GetBytes(result.ToString());
    }

    internal static string ReadSource(string name)
    {
        using var stream = typeof(ModelRenderer).Assembly.GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException("The shaders of the viewer are missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Makes everything ready that the renderer needs, so that creating one does not stop the game. Only the first time takes
    /// a while.
    /// </summary>
    public static Task PrepareAsync()
        => _preparation is { IsCompletedSuccessfully: true } or { IsCompleted: false } ? _preparation : _preparation = Task.Run(() =>
        {
            byte[][] sources =
            [
                GetSource(true, "ModelViewer.hlsl"), GetSource(true, "ModelViewer.hlsl", "Scenery.hlsl"),
                GetSource(true, "ModelViewer.hlsl", "Scenery.hlsl", "Post.hlsl"), GetSource(true, "ModelViewer.hlsl", "Effects.hlsl"),
                GetSource(false, "ModelViewer.hlsl", "Effects.hlsl"), Encoding.UTF8.GetBytes(ReadSource("PhotoEffects.hlsl")),
                Encoding.UTF8.GetBytes(ReadSource("GameView.hlsl"))
            ];
            // The rest of the game needs some of the processor, too.
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };
            // Without one of these, the renderer finds out itself what to do.
            Parallel.ForEach(Shaders, options, shader =>
            {
                try
                {
                    ShaderCache.Get(sources[shader.Source], shader.EntryPoint, shader.Target);
                }
                catch (Exception ex)
                {
                    PluginLog.Warning($"[Viewer] {shader.EntryPoint} is not ready: {ex.Message}");
                }
            });
        });

    private static Task? _preparation;

    /// <summary> Everything that is in use with the full range of light. The numbers are the list of files above that it needs. </summary>
    private static readonly (int Source, string EntryPoint, string Target)[] Shaders =
    [
        (0, "SolidMain", "ps_5_0"), (0, "TransparentMain", "ps_5_0"), (0, "ShadowMain", "ps_5_0"), (0, "FloorMain", "ps_5_0"),
        (0, "VertexMain", "vs_5_0"), (0, "ShadowVertexMain", "vs_5_0"), (0, "HeightVertexMain", "vs_5_0"), (0, "FloorVertexMain", "vs_5_0"),
        (1, "PlaceMain", "ps_5_0"), (1, "ColorsMain", "ps_5_0"), (1, "PictureMain", "ps_5_0"), (1, "CopyMain", "ps_5_0"),
        (1, "SkyMain", "ps_5_0"), (1, "PlaceShadowMain", "ps_5_0"), (1, "ScreenVertexMain", "vs_5_0"),
        (1, "PlaceShadowVertexMain", "vs_5_0"), (1, "PlaceVertexMain", "vs_5_0"),
        (2, "ResolveMain", "ps_5_0"), (2, "OcclusionMain", "ps_5_0"), (2, "SmoothOcclusionMain", "ps_5_0"), (2, "GlowMain", "ps_5_0"),
        (2, "ShrinkMain", "ps_5_0"), (2, "SpreadMain", "ps_5_0"), (2, "JoinGlowMain", "ps_5_0"), (2, "CombineMain", "ps_5_0"),
        (2, "ToneMapMain", "ps_5_0"), (2, "PictureOutMain", "ps_5_0"),
        (3, "EffectVertexMain", "vs_5_0"), (3, "EffectMain", "ps_5_0"), (4, "EffectMain", "ps_5_0"), (4, "EffectCopyVertexMain", "vs_5_0"),
        (4, "EffectCopyMain", "ps_5_0"),
        // Those of PhotoEffects and GameViewComposer, which photos and the picture of the game need.
        (5, "FullMain", "vs_5_0"), (5, "FocusMain", "ps_5_0"), (5, "CircleMain", "ps_5_0"), (5, "SplitMain", "ps_5_0"),
        (5, "TileMain", "ps_5_0"), (5, "FarMain", "ps_5_0"), (5, "NearMain", "ps_5_0"), (5, "BrightMain", "ps_5_0"),
        (5, "SmallerMain", "ps_5_0"), (5, "LargerMain", "ps_5_0"), (5, "FinishMain", "ps_5_0"),
        (6, "ScreenMain", "vs_5_0"), (6, "ComposeMain", "ps_5_0"), (6, "MeasureMain", "ps_5_0"), (6, "SampleMain", "ps_5_0"),
        (6, "CutMain", "ps_5_0"), (6, "CutSlopeMain", "ps_5_0"), (6, "ProbeMain", "ps_5_0")
    ];

    private void CreateStates()
    {
        var device = Own.Device.Get();
        var sampler = D3D11_SAMPLER_DESC.DEFAULT;
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_ANISOTROPIC;
        sampler.MaxAnisotropy = 8;
        sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        Check(device->CreateSamplerState(&sampler, Own.Sampler.GetAddressOf()));

        sampler = D3D11_SAMPLER_DESC.DEFAULT;
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        sampler.AddressU = sampler.AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_BORDER;
        sampler.BorderColor[0] = 1f;
        Check(device->CreateSamplerState(&sampler, Own.FloorSampler.GetAddressOf()));
        sampler.Filter = D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
        sampler.ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL;
        Check(device->CreateSamplerState(&sampler, Own.ShadowSampler.GetAddressOf()));

        var rasterizer = D3D11_RASTERIZER_DESC.DEFAULT;
        rasterizer.FrontCounterClockwise = true;
        rasterizer.MultisampleEnable = true;
        Check(device->CreateRasterizerState(&rasterizer, Own.OneSided.GetAddressOf()));
        rasterizer.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        Check(device->CreateRasterizerState(&rasterizer, Own.TwoSided.GetAddressOf()));
        rasterizer.MultisampleEnable = false;
        rasterizer.SlopeScaledDepthBias = 1.5f;
        Check(device->CreateRasterizerState(&rasterizer, Own.ShadowRasterizer.GetAddressOf()));

        var depth = D3D11_DEPTH_STENCIL_DESC.DEFAULT;
        Check(device->CreateDepthStencilState(&depth, Own.ShadowDepthState.GetAddressOf()));
        // Only the shadows have small numbers for what is close.
        depth.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER;
        Check(device->CreateDepthStencilState(&depth, Own.SolidDepth.GetAddressOf()));
        depth.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        Check(device->CreateDepthStencilState(&depth, Own.TransparentDepth.GetAddressOf()));

        // What is behind the model is opaque and has no details, so only the color is written.
        var blend = D3D11_BLEND_DESC.DEFAULT;
        blend.IndependentBlendEnable = true;
        blend.RenderTarget[0].RenderTargetWriteMask = 7;
        blend.RenderTarget[1].RenderTargetWriteMask = 0;
        Check(device->CreateBlendState(&blend, Own.SolidBlend.GetAddressOf()));
        blend.RenderTarget[0].BlendEnable = true;
        blend.RenderTarget[0].SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA;
        blend.RenderTarget[0].DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        Check(device->CreateBlendState(&blend, Own.TransparentBlend.GetAddressOf()));

        // The colors have the opacity multiplied into them after this.
        blend.RenderTarget[0].RenderTargetWriteMask = 15;
        blend.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
        blend.RenderTarget[0].DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        // The direction stays the one of what is behind it.
        blend.RenderTarget[1] = blend.RenderTarget[0];
        blend.RenderTarget[1].RenderTargetWriteMask = 3;
        Check(device->CreateBlendState(&blend, Own.TransparentModelBlend.GetAddressOf()));
        blend = D3D11_BLEND_DESC.DEFAULT;
        Check(device->CreateBlendState(&blend, Own.ModelBlend.GetAddressOf()));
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
            Check(Own.Device.Get()->CreateBuffer(&description, &data, result.GetAddressOf()));
        }

        return result;
    }

    internal static void Check(HRESULT result)
        => Marshal.ThrowExceptionForHR(result);
}
