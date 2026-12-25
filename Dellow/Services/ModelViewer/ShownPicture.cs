using TerraFX.Interop.DirectX;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// The picture that a window shows. The interface is only drawn after all windows have said what is in them, and does not
/// keep the pictures alive until then. Without this, the game goes down if the same picture gets another size in between, for
/// example because the viewer moves into a window of its own.
/// </summary>
internal sealed unsafe class ShownPicture
{
    private static readonly List<nint> Old = [];

    /// <summary> Zero without a picture. </summary>
    public nint View { get; private set; }

    /// <param name="view"> A view of a texture, which stays there at least until the next frame. Zero for none. </param>
    public void Set(nint view)
    {
        if (view == View)
            return;

        if (view != 0)
            ((ID3D11ShaderResourceView*)view)->AddRef();
        if (View != 0)
            Old.Add(View);
        View = view;
    }

    /// <summary> Frees what is not shown anymore. Has to be called between two frames, before anything is drawn. </summary>
    public static void ReleaseOld()
    {
        foreach (var view in Old)
            ((ID3D11ShaderResourceView*)view)->Release();
        Old.Clear();
    }
}
