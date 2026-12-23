using Dalamud.Interface.Windowing;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;

namespace Dellow.UI.Windows;

/// <summary> Shows one piece of the selected snapshot in 3D, without loading the snapshot on anyone. </summary>
public sealed class ModelViewerWindow : Window, IDisposable
{
    private const float DefaultYaw = 0.45f;
    private const float DefaultPitch = 0.15f;
    private const float MaximumPitch = 1.5f;
    private const float MinimumZoom = 0.05f;
    private const float MaximumZoom = 4f;
    // Resizing the window would otherwise make a new picture for every pixel.
    private const int SizeStep = 16;
    private const int MaximumSize = 4096;

    private static readonly Vector3 Background = new(0.27f, 0.28f, 0.31f);

    private readonly Dellow _dellow;
    private readonly MainWindow _mainWindow;
    private readonly ISnapshotChangedItemService _changedItemService;

    // Loading runs in the background. A higher number means that what is loading is not needed anymore.
    private volatile int _version;
    private string? _snapshotPath;
    private SnapshotModelReader? _reader;
    private ViewerPiece? _piece;
    private ViewerModel? _model;
    private bool _isLoading;
    private string? _error;
    private IReadOnlyList<string> _problems = [];

    private ModelRenderer? _renderer;
    private bool _needsDrawing;
    private (int Width, int Height) _drawnSize;
    private float _yaw = DefaultYaw;
    private float _pitch = DefaultPitch;
    private float _zoom = 1f;
    private Vector3 _shift;
    private float _brightness = 1f;

    internal ModelViewerWindow(Dellow dellow, MainWindow mainWindow, ISnapshotChangedItemService changedItemService)
        : base("Dellow 3D Viewer", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        Size = new Vector2(520, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(320, 320),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        _dellow = dellow;
        _mainWindow = mainWindow;
        _changedItemService = changedItemService;
    }

    public void Dispose()
        => Reset();

    public override void OnClose()
        => Reset();

    public override void Draw()
    {
        var snapshot = _mainWindow.SelectedSnapshot;
        if (snapshot == null)
        {
            if (_snapshotPath != null)
                Reset();
            Im.Text("Select a snapshot in the main window to look at its gear."u8);
            return;
        }

        if (_snapshotPath != snapshot.FullName)
            OpenSnapshot(snapshot.FullName);

        DrawControls(snapshot);
        DrawStatus();
        DrawView();
    }

    private void DrawControls(Snapshot snapshot)
    {
        Im.Text(snapshot.Name);

        var buttonWidth = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth * 2);
        using (ImRaii.Disabled(_reader is not { Pieces.Count: > 0 }))
        {
            using var combo = ImRaii.Combo("##Piece", _piece?.Name ?? "Nothing to show");
            if (combo)
                foreach (var (index, piece) in (_reader?.Pieces ?? []).Index())
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(piece.Name, piece == _piece) && piece != _piece)
                        OpenPiece(_reader!, piece);
                }
        }

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Reset the view"))
            ResetView();

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Sync, "Read the snapshot again, for example after saving to it"))
            OpenSnapshot(snapshot.FullName);

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - buttonWidth * 2);
        if (ImGui.SliderFloat("Light##Brightness", ref _brightness, 0.3f, 3f, "%.1f"))
            _needsDrawing = true;
    }

    private void DrawStatus()
    {
        if (_isLoading)
        {
            UiHelpers.DrawLoadingText("Loading...");
            return;
        }

        if (_error != null)
        {
            ImGui.TextWrapped(_error);
            return;
        }

        ImGui.AlignTextToFramePadding();
        if (_reader is { Pieces.Count: 0 })
            Im.Text("This look has no gear that could be shown."u8);
        else
            ImGui.TextDisabled("Drag to turn, right-drag to move, scroll to zoom.");

        if (_problems.Count == 0)
            return;

        ImGui.SameLine();
        UiHelpers.DrawStatusIcon(FontAwesomeIcon.ExclamationTriangle, new Vector4(1f, 0.75f, 0.2f, 1f));
        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover($"Some of it could not be read, so it may look different:\n{string.Join('\n', _problems)}");
    }

    private void DrawView()
    {
        var area = ImGui.GetContentRegionAvail();
        if (_model is not { Meshes.Count: > 0 } model || _renderer == null || area.X < 1f || area.Y < 1f)
            return;

        var topLeft = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##View", area, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        HandleMouse(model, area);

        var size = (GetPictureSize(area.X), GetPictureSize(area.Y));
        if (_needsDrawing || size != _drawnSize)
            try
            {
                var target = model.Center + _shift;
                _renderer.Draw(size.Item1, size.Item2,
                    new ViewerCamera(target + GetBackward() * GetDistance(model, area), target,
                        model.Radius * 1.1f + _shift.Length(), _brightness), Background);
                _drawnSize = size;
                _needsDrawing = false;
            }
            catch (Exception ex)
            {
                Fail("The piece could not be drawn", ex);
                return;
            }

        ImGui.GetWindowDrawList().AddImage(new ImTextureID(_renderer.Picture), topLeft, topLeft + area);
    }

    private static int GetPictureSize(float size)
        => Math.Clamp((int)MathF.Ceiling(size / SizeStep) * SizeStep, SizeStep, MaximumSize);

    private void HandleMouse(ViewerModel model, Vector2 area)
    {
        var io = ImGui.GetIO();
        if (ImGui.IsItemActive() && io.MouseDelta != Vector2.Zero)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                const float turnPerPixel = 0.01f;
                _yaw = (_yaw - io.MouseDelta.X * turnPerPixel) % (MathF.PI * 2f);
                _pitch = Math.Clamp(_pitch + io.MouseDelta.Y * turnPerPixel, -MaximumPitch, MaximumPitch);
            }
            else
            {
                // The point under the mouse stays there.
                var unitsPerPixel = 2f * GetDistance(model, area) * MathF.Tan(ModelRenderer.FieldOfView / 2f) / area.Y;
                var backward = GetBackward();
                var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
                var up = Vector3.Cross(backward, right);
                _shift += (up * io.MouseDelta.Y - right * io.MouseDelta.X) * unitsPerPixel;
                if (_shift.Length() > model.Radius * 2f)
                    _shift = Vector3.Normalize(_shift) * model.Radius * 2f;
            }

            _needsDrawing = true;
        }

        if (ImGui.IsItemHovered() && io.MouseWheel != 0f)
        {
            _zoom = Math.Clamp(_zoom * MathF.Pow(0.88f, io.MouseWheel), MinimumZoom, MaximumZoom);
            _needsDrawing = true;
        }
    }

    private Vector3 GetBackward()
        => new(MathF.Sin(_yaw) * MathF.Cos(_pitch), MathF.Sin(_pitch), MathF.Cos(_yaw) * MathF.Cos(_pitch));

    /// <summary> Far enough for the whole piece to fit, also in a narrow window. </summary>
    private float GetDistance(ViewerModel model, Vector2 area)
    {
        var narrowness = Math.Max(1f, area.Y / area.X);
        return model.Radius / MathF.Sin(ModelRenderer.FieldOfView / 2f) * narrowness * _zoom;
    }

    private void ResetView()
    {
        (_yaw, _pitch, _zoom, _shift) = (DefaultYaw, DefaultPitch, 1f, Vector3.Zero);
        _needsDrawing = true;
    }

    private void OpenSnapshot(string path)
    {
        // Another snapshot is most useful to compare with if it shows the same slot.
        var slot = _piece?.Slot;
        var version = BeginLoading();
        _snapshotPath = path;
        _reader = null;
        _piece = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            try
            {
                var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _changedItemService, path)
                    .ConfigureAwait(false);
                Finish(version, () =>
                {
                    _reader = reader;
                    var piece = reader.Pieces.FirstOrDefault(piece => piece.Slot == slot)
                                ?? reader.Pieces.FirstOrDefault(piece => piece.IsModded)
                                ?? reader.Pieces.FirstOrDefault();
                    if (piece != null)
                        OpenPiece(reader, piece);
                });
            }
            catch (Exception ex)
            {
                Finish(version, () => Fail("The snapshot could not be read", ex));
            }
        });
    }

    private void OpenPiece(SnapshotModelReader reader, ViewerPiece piece)
    {
        var version = BeginLoading();
        _piece = piece;
        _dellow.ExecuteBackgroundTask(() =>
        {
            try
            {
                ViewerModel model;
                // Quickly picking another piece starts a second task while the first one is still reading.
                lock (reader)
                {
                    if (version != _version)
                        return Task.CompletedTask;
                    model = reader.Read(piece);
                }

                Finish(version, () => ShowModel(model));
            }
            catch (Exception ex)
            {
                Finish(version, () => Fail($"{piece.Name} could not be read", ex));
            }

            return Task.CompletedTask;
        });
    }

    private void ShowModel(ViewerModel model)
    {
        try
        {
            _renderer ??= new ModelRenderer(Svc.PluginInterface.UiBuilder.DeviceHandle);
            _problems = [.. model.Problems, .. _renderer.SetModel(model)];
            _model = model;
            if (model.Meshes.Count == 0)
                _error = "All parts of this piece are turned off in this look.";
            ResetView();
        }
        catch (Exception ex)
        {
            Fail("The piece could not be shown", ex);
        }
    }

    private int BeginLoading()
    {
        _model = null;
        _error = null;
        _problems = [];
        _isLoading = true;
        return ++_version;
    }

    private void Finish(int version, Action action)
        => _dellow.QueueAction(() =>
        {
            if (version != _version)
                return;

            _isLoading = false;
            action();
        });

    private void Fail(string text, Exception exception)
    {
        PluginLog.Error($"[Viewer] {text}: {exception}");
        _error = $"{text}: {exception.Message}";
        _model = null;
        _renderer?.Dispose();
        _renderer = null;
    }

    private void Reset()
    {
        ++_version;
        _snapshotPath = null;
        _reader = null;
        _piece = null;
        _model = null;
        _isLoading = false;
        _renderer?.Dispose();
        _renderer = null;
    }
}
