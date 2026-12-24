using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace Dellow.Services.GameView;

/// <summary>
/// The game puts a gray wall behind its characters. This swaps it for a texture with nothing in it, so that the viewer can
/// show its own background there. Only for the main thread, during the update of the game.
/// </summary>
internal sealed unsafe class GameViewBackdrop : IDisposable
{
    private const int Size = 4;
    // The same as for the other small textures that plugins make. The last one is what the game uses for them.
    private const TextureFlags Flags = TextureFlags.TextureNoSwizzle | TextureFlags.Immutable | TextureFlags.Managed;
    private const uint Usage = 7;

    // Orange, so that it also shows whether the game keeps the colors of the wall.
    private const uint TestColor = 0xFFFF8000;

    private Texture* _empty;
    private Texture* _test;
    private Texture* _current;
    private Texture* _original;
    private uint _place;
    private bool _isUsed;
    private bool _hasFailed;

    /// <summary> Shows a wall in a bright color for a moment, to find out where the character is not. </summary>
    public bool IsTesting { get; set; }

    /// <summary> Has to be called in every update, since the game loads its own one a bit later. </summary>
    public void Hide(uint place)
    {
        var manager = OffscreenRenderingManager.Instance();
        if (_hasFailed || manager == null || !TryCreate())
            return;

        var wanted = IsTesting ? _test : _empty;
        var slots = manager->BackgroundTextures;
        var old = slots[(int)place].Value;
        if (old == wanted)
            return;

        wanted->IncRef();
        slots[(int)place] = wanted;
        if (_isUsed && old == _current)
        {
            old->DecRef();
        }
        else
        {
            PluginLog.Information($"[Game view] The background was {(old == null ? "nothing" : $"{old->ActualWidth}x{old->ActualHeight} {old->TextureFormat}")}.");
            // The place keeps what it had of the old one until that is back.
            _original = old;
        }

        _place = place;
        _isUsed = true;
        _current = wanted;
    }

    /// <summary> Has to be called before the place is given back to the game. </summary>
    public void Restore()
    {
        IsTesting = false;
        if (!_isUsed)
            return;

        _isUsed = false;
        var manager = OffscreenRenderingManager.Instance();
        if (manager != null)
        {
            var slots = manager->BackgroundTextures;
            // Otherwise, the game has put another one there and has let go of this one.
            if (slots[(int)_place].Value == _current)
            {
                slots[(int)_place] = _original;
                _current->DecRef();
            }
        }

        _original = null;
        _current = null;
    }

    public void Dispose()
    {
        Restore();
        // The game waits until it has stopped drawing with it.
        if (_empty != null)
            _empty->DecRef();
        if (_test != null)
            _test->DecRef();
        _empty = null;
        _test = null;
        _hasFailed = true;
    }

    private bool TryCreate()
    {
        if (_empty != null && _test != null)
            return true;

        if (_empty == null)
            _empty = Create(0);
        if (_test == null)
            _test = Create(TestColor);
        if (_empty != null && _test != null)
            return true;

        _hasFailed = true;
        PluginLog.Warning("[Game view] The background of the game could not be removed.");
        return false;
    }

    private static Texture* Create(uint color)
    {
        var texture = Texture.CreateTexture2D(Size, Size, 1, TextureFormat.B8G8R8A8_UNORM, Flags, Usage);
        var pixels = stackalloc uint[Size * Size];
        new Span<uint>(pixels, Size * Size).Fill(color);
        if (texture != null && texture->InitializeContents(pixels))
            return texture;

        if (texture != null)
            texture->DecRef();
        return null;
    }
}
