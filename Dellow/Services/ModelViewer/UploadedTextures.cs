using System.Runtime.CompilerServices;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Textures of a model or a background that are on the graphics card before the renderer needs them. Large ones take long enough to be
/// noticed, so this is not done where the game waits for it.
/// </summary>
public sealed unsafe class UploadedTextures : IDisposable
{
    private static readonly ConditionalWeakTable<object, Upload> Uploads = [];

    private readonly List<(object Texture, Upload Upload)> _uploads = [];

    /// <param name="device"> The device of the game, which can be used from every thread. </param>
    /// <param name="isKnown"> Whether the renderer has a texture already. </param>
    /// <param name="background"> What the model is shown in front of, if that is new as well. </param>
    public UploadedTextures(nint device, ViewerModel model, Predicate<object> isKnown, ViewerBackground? background = null)
        : this(device, GetTextures(model).Concat(GetTextures(background)), isKnown)
    { }

    public UploadedTextures(nint device, ViewerBackground background, Predicate<object> isKnown)
        : this(device, GetTextures(background), isKnown)
    { }

    private UploadedTextures(nint device, IEnumerable<object?> textures, Predicate<object> isKnown)
    {
        using var own = new ComPtr<ID3D11Device>();
        if (((IUnknown*)device)->QueryInterface(__uuidof<ID3D11Device>(), (void**)own.GetAddressOf()).FAILED)
            return;

        foreach (var texture in textures.OfType<object>().Distinct(ReferenceEqualityComparer.Instance))
        {
            if (isKnown(texture) || Uploads.TryGetValue(texture, out _))
                continue;

            try
            {
                var upload = new Upload(texture is ViewerTextureArray array
                    ? ModelRenderer.CreateTextureArray(own.Get(), array)
                    : ModelRenderer.CreateTexture(own.Get(), (ViewerTexture)texture));
                Uploads.AddOrUpdate(texture, upload);
                _uploads.Add((texture, upload));
            }
            catch (Exception ex)
            {
                // The renderer tries it again, and says what is wrong.
                PluginLog.Verbose($"[Viewer] A texture could not be sent ahead: {ex.Message}");
            }
        }
    }

    private static IEnumerable<object?> GetTextures(ViewerModel model)
        => model.Meshes.Select(mesh => mesh.Material).Distinct()
            .SelectMany(material => new object?[]
            {
                material.Normal, material.Index, material.Mask, material.Diffuse, material.Specular, material.FacePaint, material.LegacyTattoo
            }).Concat([model.TileNormals, model.TileOrb, model.Spheres]);

    private static IEnumerable<object?> GetTextures(ViewerBackground? background)
        => background switch
        {
            ViewerBackground.Picture { Texture: var texture } => [texture],
            // A place has hundreds of them. Those of things that the renderer leaves out would never be taken.
            ViewerBackground.Place { Scenery: var scenery } => scenery.Meshes.Where(mesh => mesh.Indices.Length > 0 && mesh.Instances.Count > 0)
                .Select(mesh => mesh.Material).SelectMany(material => new object?[]
                {
                    material.Diffuse, material.SecondDiffuse, material.Normal, material.SecondNormal
                }),
            _ => []
        };

    /// <summary> Hands a texture over. Whoever gets it has to release it. </summary>
    /// <returns> Zero if it is not there. </returns>
    internal static nint Take(object texture)
    {
        if (!Uploads.TryGetValue(texture, out var upload))
            return 0;

        Uploads.Remove(texture);
        return upload.Take();
    }

    /// <summary> Frees everything that nobody took. </summary>
    public void Dispose()
    {
        foreach (var (texture, upload) in _uploads)
        {
            upload.Release();
            // Otherwise, it would never be sent ahead again.
            if (Uploads.TryGetValue(texture, out var current) && current == upload)
                Uploads.Remove(texture);
        }
    }

    private sealed class Upload(nint view)
    {
        private nint _view = view;

        // For a look that was not shown after all.
        ~Upload()
            => Release();

        public nint Take()
            => Interlocked.Exchange(ref _view, 0);

        public void Release()
        {
            if (Take() is var view and not 0)
                ((ID3D11ShaderResourceView*)view)->Release();
        }
    }
}
