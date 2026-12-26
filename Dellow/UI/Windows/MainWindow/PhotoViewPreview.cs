using Dalamud.Bindings.ImGui;
using Dellow.Services.ModelViewer;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> Shows how automatic photos will look, while their settings are changed. Only for the main thread. </summary>
internal sealed class PhotoViewPreview(Dellow dellow) : IDisposable
{
    // It needs memory on the graphics card, so it does not stay for long when nobody sees it.
    private const long LifetimeMs = 2_000;
    private const float TurnPerPixel = 0.01f;

    private readonly ShownPicture _shown = new();
    private ModelRenderer? _renderer;
    private SyncedLookPhotographer.LoadedLook? _look;
    private string? _folder;
    // A higher number means that what is loading is not needed anymore.
    private int _version;
    private string? _error;
    private long _lastUsed;
    private (PhotoView View, Vector2 Size)? _drawn;

    /// <param name="folder"> The look to show. </param>
    /// <param name="view"> Can be changed with the mouse. </param>
    /// <returns> Whether someone has finished changing the view. </returns>
    public bool Draw(string folder, Vector2 area, ref PhotoView view)
    {
        _lastUsed = Environment.TickCount64;
        if (_folder != folder)
            Load(folder);

        var topLeft = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##PhotoViewPreview", area);
        var hasEnded = HandleMouse(ref view);
        ImGui.GetWindowDrawList().AddRectFilled(topLeft, topLeft + area, ImGui.GetColorU32(DellowTheme.Control), 4f * ImGuiHelpers.GlobalScale);
        if (_look == null || _renderer == null || _error != null)
        {
            var text = AlbumUi.Shorten(_error ?? "Loading the look...", area.X);
            ImGui.GetWindowDrawList().AddText(topLeft + (area - ImGui.CalcTextSize(text)) / 2f, ImGui.GetColorU32(DellowTheme.MutedText), text);
            return hasEnded;
        }

        var length = (int)MathF.Ceiling(MathF.Max(area.X, area.Y));
        var (width, height) = SyncedLookPhotographer.GetSize(dellow.Configuration.Photo.Settings.GetValid(), Math.Clamp(length, 64, 1024));
        var size = new Vector2(width, height);
        if (_drawn != (view, size))
            try
            {
                _renderer.Draw(width, height, _look.Framing.GetCamera(view, size.X / size.Y));
                _shown.Set(_renderer.Picture);
                _drawn = (view, size);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return hasEnded;
            }

        var shown = size * MathF.Min(area.X / size.X, area.Y / size.Y);
        topLeft += (area - shown) / 2f;
        ImGui.GetWindowDrawList().AddImage(new ImTextureID(_shown.View), topLeft, topLeft + shown);
        return hasEnded;
    }

    private bool HandleMouse(ref PhotoView view)
    {
        ImGuiP.SetItemUsingMouseWheel();
        var io = ImGui.GetIO();
        var hasEnded = false;
        if (ImGui.IsItemActive() && io.MouseDelta != Vector2.Zero)
            view = view with
            {
                Turn = MathF.IEEERemainder(view.Turn - io.MouseDelta.X * TurnPerPixel, MathF.PI * 2f),
                Tilt = Math.Clamp(view.Tilt + io.MouseDelta.Y * TurnPerPixel, -PhotoView.MaximumTilt, PhotoView.MaximumTilt)
            };
        hasEnded |= ImGui.IsItemDeactivated();
        if (ImGui.IsItemHovered() && io.MouseWheel != 0f)
        {
            view = view with { Zoom = Math.Clamp(view.Zoom * MathF.Pow(1.08f, io.MouseWheel), PhotoView.ShortestZoom, PhotoView.LongestZoom) };
            hasEnded = true;
        }

        return hasEnded;
    }

    private void Load(string folder)
    {
        Close();
        _folder = folder;
        var version = _version;
        dellow.ExecuteBackgroundTask(async () =>
        {
            SyncedLookPhotographer.LoadedLook? look = null;
            Exception? error = null;
            try
            {
                look = await dellow.SyncedLookPhotographer.LoadAsync(folder, false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            dellow.QueueAction(() =>
            {
                if (version != _version)
                {
                    look?.Dispose();
                    return;
                }

                if (look == null)
                {
                    Fail(error ?? new FileNotFoundException("The files of this look are gone."));
                    return;
                }

                try
                {
                    _look = look;
                    _renderer = new ModelRenderer(Svc.PluginInterface.UiBuilder.DeviceHandle);
                    SyncedLookPhotographer.Show(_renderer, look);
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
            });
        });
    }

    private void Fail(Exception ex)
    {
        PluginLog.Warning($"The preview for automatic photos did not work: {ex}");
        var folder = _folder;
        Close();
        // Not again and again.
        (_folder, _error) = (folder, "This look cannot be shown.");
    }

    /// <summary> Has to be called in every frame, also when this is not shown. </summary>
    public void Update()
    {
        if (_folder != null && Environment.TickCount64 - _lastUsed > LifetimeMs)
            Close();
    }

    private void Close()
    {
        ++_version;
        (_folder, _error, _drawn) = (null, null, null);
        _shown.Set(0);
        _renderer?.Dispose();
        _renderer = null;
        _look?.Dispose();
        _look = null;
    }

    public void Dispose()
        => Close();
}
