using Dellow.Services.LookTools;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that dyes a look in the colors of a picture. </summary>
public sealed partial class ModelViewerWindow
{
    /// <param name="Turn"> How often the user wanted the colors on other pieces. </param>
    private sealed record PickedColors(string Name, IReadOnlyList<GameDye> Dyes, int Turn);

    private PickedColors? _pickedColors;
    private string? _pickedColorsError;
    private bool _isReadingColors;
    // Whether the look does not have the colors of a new picture yet.
    private bool _hasNewColors;

    private void DrawPictureColors(JObject design, EquipSlot[] slots, string? problem)
    {
        var scale = ImGuiHelpers.GlobalScale;
        if (AlbumUi.Button("Colors from a picture...", FontAwesomeIcon.Image,
                _isReadingColors ? "The picture is being read..." : problem
                    ?? "Dyes this look in the main colors of a picture, such as a drawing, a flower or a photo.\nWhat is in the middle of it counts more than its edge.",
                disabled: _isReadingColors || problem != null))
            OpenColorPicture();
        if (_pickedColorsError != null)
            ImGui.TextUnformatted(_pickedColorsError);
        if (_pickedColors is not { } picked)
            return;

        ImGui.TextDisabled(picked.Name);
        var size = new Vector2(ImGui.GetFrameHeight());
        foreach (var (index, dye) in picked.Dyes.Index())
        {
            using var id = ImRaii.PushId(index);
            ImGui.ColorButton("##Dye", new Vector4(dye.Color, 1f), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, size);
            Im.Tooltip.OnHover(dye.Name);
            ImGui.SameLine(0f, 4f * scale);
        }

        if (AlbumUi.Button("Use on other pieces", FontAwesomeIcon.Sync, problem ?? "Each click gives the colors to other pieces.",
                disabled: problem != null))
        {
            _pickedColors = picked = picked with { Turn = (picked.Turn + 1) % picked.Dyes.Count };
            UsePickedColors(picked, design, slots);
        }
    }

    /// <summary> The list closes while the user looks for the picture. </summary>
    private void ShowNewColors(JObject design, EquipSlot[] slots, string? problem)
    {
        if (!_hasNewColors || problem != null)
            return;

        _hasNewColors = false;
        if (_pickedColors is { } picked)
            UsePickedColors(picked, design, slots);
        ImGui.OpenPopup(ColorSetsPopupId);
    }

    private void UsePickedColors(PickedColors picked, JObject design, EquipSlot[] slots)
        => UseColorSet(PictureColors.CreateSet(picked.Name, picked.Dyes, slots, picked.Turn), design, slots);

    private void OpenColorPicture()
    {
        var look = _snapshotPath;
        _dellow.FileDialogManager.OpenFileDialog("Open Picture", "Pictures{.png,.jpg,.jpeg,.bmp,.webp}", (isPicked, paths) =>
        {
            if (!isPicked || paths.Count == 0 || look != _snapshotPath)
                return;

            _isReadingColors = true;
            _pickedColorsError = null;
            var known = GameDyes;
            _dellow.ExecuteBackgroundTask(async () =>
            {
                PickedColors? picked = null;
                string? error = null;
                try
                {
                    var picture = await StampPictureReader.ReadAsync(paths[0]).ConfigureAwait(false);
                    var dyes = PictureColors.FindDyes(PictureColors.Find(picture.Pixels, picture.Width, picture.Height), known);
                    if (dyes.Count > 0)
                        picked = new PickedColors(picture.Name, dyes, 0);
                    else
                        error = "No colors were found in this picture.";
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Dyes] The picture could not be read: {ex}");
                    error = $"The picture could not be read: {ex.Message}";
                }

                _dellow.QueueAction(() =>
                {
                    _isReadingColors = false;
                    // The user can be at another look already.
                    if (look != _snapshotPath)
                        return;

                    _pickedColorsError = error;
                    _pickedColors = picked;
                    _hasNewColors = true;
                });
            });
        }, 1);
    }

    private void ForgetPictureColors()
        => (_pickedColors, _pickedColorsError, _hasNewColors) = (null, null, false);
}
