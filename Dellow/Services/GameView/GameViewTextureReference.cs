using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using System.Runtime.InteropServices;

namespace Dellow.Services.GameView;

/// <summary> Keeps the picture alive until windows that still show it are drawn, even if the game replaces it. </summary>
internal sealed unsafe class GameViewTextureReference : IDisposable
{
    private const int FramesUntilRelease = 5;

    private readonly Queue<(nint View, long Frame)> _old = new();
    private nint _view;
    private long _frame;

    public nint Get(Texture* texture)
    {
        var view = texture == null ? nint.Zero : (nint)texture->D3D11ShaderResourceView;
        if (view == _view)
            return view;

        Forget();
        if (view != nint.Zero)
            Marshal.AddRef(view);
        return _view = view;
    }

    /// <summary> Has to be called once in every frame. </summary>
    public void Update()
    {
        ++_frame;
        while (_old.TryPeek(out var old) && _frame - old.Frame > FramesUntilRelease)
            Marshal.Release(_old.Dequeue().View);
    }

    public void Forget()
    {
        if (_view != nint.Zero)
            _old.Enqueue((_view, _frame));
        _view = nint.Zero;
    }

    public void Dispose()
    {
        Forget();
        while (_old.TryDequeue(out var old))
            Marshal.Release(old.View);
    }
}
