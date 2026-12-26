using Dellow.Services.LookTools;
using Penumbra.GameData.Enums;

namespace Dellow.UI;

/// <summary> Lets the user choose a picture, and has the dyes that are closest to its colors. </summary>
internal sealed class PictureColorPicker(Dellow dellow, Func<IReadOnlyList<GameDye>> getDyes)
{
    /// <param name="Turn"> How often the user wanted the colors on other pieces. </param>
    private sealed record PickedColors(string Name, IReadOnlyList<GameDye> Dyes, int Turn);

    private PickedColors? _picked;
    private string? _error;
    private bool _isReading;
    private bool _isNew;
    // Pictures that were asked for before the last change are not wanted anymore.
    private int _version;

    /// <summary> The colors as a set for these pieces, or null if there is no picture. </summary>
    public ColorSet? CreateSet(IEnumerable<EquipSlot> slots)
        => _picked is { } picked ? PictureColors.CreateSet(picked.Name, picked.Dyes, slots, picked.Turn) : null;

    /// <summary> Whether a picture was read since the last time. A list that the button is in closes until then. </summary>
    public bool TakeNew()
    {
        var isNew = _isNew;
        _isNew = false;
        return isNew;
    }

    public void Forget()
    {
        ++_version;
        (_picked, _error, _isReading, _isNew) = (null, null, false, false);
    }

    /// <returns> Whether the user wants the colors on other pieces. </returns>
    /// <param name="problem"> Why the colors cannot be used now. </param>
    public bool Draw(string tooltip, string? problem = null)
    {
        if (AlbumUi.Button("Colors from a picture...", FontAwesomeIcon.Image, _isReading ? "The picture is being read..." : problem ?? tooltip,
                disabled: _isReading || problem != null))
            OpenPicture();
        if (_error != null)
            ImGui.TextUnformatted(_error);
        if (_picked is not { } picked)
            return false;

        ImGui.TextDisabled(AlbumUi.Shorten(picked.Name, ColorSetList.Width * ImGuiHelpers.GlobalScale));
        var size = new Vector2(ImGui.GetFrameHeight());
        foreach (var (index, dye) in picked.Dyes.Index())
        {
            using var id = ImRaii.PushId(index);
            ImGui.ColorButton("##Dye", new Vector4(dye.Color, 1f), ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoDragDrop, size);
            Im.Tooltip.OnHover(dye.Name);
            ImGui.SameLine(0f, 4f * ImGuiHelpers.GlobalScale);
        }

        if (!AlbumUi.Button("Use on other pieces", FontAwesomeIcon.Sync, problem ?? "Each click gives the colors to other pieces.",
                disabled: problem != null))
            return false;

        _picked = picked with { Turn = (picked.Turn + 1) % picked.Dyes.Count };
        return true;
    }

    private void OpenPicture()
    {
        var version = ++_version;
        dellow.FileDialogManager.OpenFileDialog("Open Picture", "Pictures{.png,.jpg,.jpeg,.bmp,.webp}", (isPicked, paths) =>
        {
            if (!isPicked || paths.Count == 0 || version != _version)
                return;

            _isReading = true;
            _error = null;
            var known = getDyes();
            dellow.ExecuteBackgroundTask(async () =>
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

                dellow.QueueAction(() =>
                {
                    if (version == _version)
                        (_picked, _error, _isReading, _isNew) = (picked, error, false, true);
                });
            });
        }, 1);
    }
}
