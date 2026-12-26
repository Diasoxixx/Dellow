using Dellow.Services.LookTools;

namespace Dellow.UI.Windows;

/// <summary> The part of the viewer that keeps pictures for the skin and the gear, to use them on other looks. </summary>
public partial class ModelViewerWindow
{
    private const string KeptPicturesPopupId = "Kept Pictures";
    private const int KeptPictureColumns = 3;
    private const float KeptPictureSize = 104f;
    // Most tattoos are dark, and could not be seen on the window.
    private static readonly Vector4 PaperColor = new(0.78f, 0.76f, 0.74f, 1f);

    private string _keptPictureName = string.Empty;
    // Its name was changed, but not stored yet.
    private KeptPicture? _renamedPicture;
    private bool _isPictureMenuOpen;

    private void OpenKeptPictures()
    {
        StopPlacingStamp();
        ImGui.OpenPopup(KeptPicturesPopupId);
        if (_dellow.KeptPictures.Entries == null)
            _dellow.ExecuteBackgroundTask(() =>
            {
                _dellow.KeptPictures.Load();
                return Task.CompletedTask;
            });
    }

    /// <param name="problem"> Why no picture can be added now. </param>
    private void DrawKeptPictures(string? problem)
    {
        // A click somewhere else closes the menu before its text field can say that it is done.
        if (!_isPictureMenuOpen)
            StoreKeptPictureName();
        _isPictureMenuOpen = false;
        using var popup = ImRaii.Popup(KeptPicturesPopupId);
        if (!popup)
            return;

        // The user has to click on the character now, which the popup would take.
        if (IsPlacingStamp)
        {
            ImGui.CloseCurrentPopup();
            return;
        }

        var spacing = ImGui.GetStyle().ItemSpacing;
        var tile = KeptPictureSize * ImGuiHelpers.GlobalScale;
        var width = (tile + spacing.X) * KeptPictureColumns + ImGui.GetStyle().ScrollbarSize;
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
        if (_dellow.KeptPictures.Entries is not { } entries)
        {
            ImGui.TextDisabled("Reading your pictures...");
            return;
        }

        if (entries.Count == 0)
        {
            ImGui.TextUnformatted("You do not keep any pictures yet.");
            ImGui.TextDisabled("Put a picture on a look and press \"Keep for other looks\" below it.");
            return;
        }

        ImGui.TextDisabled(problem ?? "Click to put it on. Right-click for more.");
        var rows = (entries.Count + KeptPictureColumns - 1) / KeptPictureColumns;
        var height = tile + ImGui.GetTextLineHeightWithSpacing() + spacing.Y;
        using var list = ImRaii.Child("##Pictures", new Vector2(width, height * Math.Min(rows, 3)), false);
        if (!list)
            return;

        for (var i = 0; i < entries.Count; ++i)
        {
            if (i % KeptPictureColumns > 0)
                ImGui.SameLine();
            using var id = ImRaii.PushId(entries[i].Folder);
            DrawKeptPicture(entries[i], new Vector2(tile, height - spacing.Y), problem);
        }
    }

    private void DrawKeptPicture(KeptPicture entry, Vector2 size, string? problem)
    {
        var topLeft = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton("##Picture", size) && problem == null)
            UseKeptPicture(entry, true);

        if (ImGui.IsItemVisible())
        {
            var isHovered = ImGui.IsItemHovered();
            var drawList = ImGui.GetWindowDrawList();
            var paper = new Vector2(size.X);
            var margin = 6f * ImGuiHelpers.GlobalScale;
            drawList.AddRectFilled(topLeft, topLeft + paper, ImGui.GetColorU32(PaperColor), margin);
            if (_mainWindow.PreviewCache.Get(entry.Folder) is { } texture)
            {
                var area = paper - new Vector2(margin * 2f);
                var fit = texture.Size * MathF.Min(area.X / texture.Width, area.Y / texture.Height);
                var start = topLeft + (paper - fit) / 2f;
                drawList.AddImage(texture.Handle, start, start + fit);
            }

            if (isHovered)
                drawList.AddRect(topLeft, topLeft + paper, ImGui.GetColorU32(DellowTheme.Accent), margin, ImDrawFlags.None, 2f * ImGuiHelpers.GlobalScale);
            var name = AlbumUi.Shorten(entry.Name, size.X);
            drawList.AddText(topLeft + new Vector2(MathF.Round((size.X - ImGui.CalcTextSize(name).X) / 2f), MathF.Round(paper.Y + 2f)), ImGui.GetColorU32(ImGuiCol.Text), name);
        }

        Im.Tooltip.OnHover($"{entry.Name}\n{entry.Size * Centimeters:0.#} cm, on {(entry.GearPath == null ? "the skin" : "a piece of gear")}");
        using var menu = ImRaii.ContextPopupItem("##Menu");
        if (!menu)
            return;

        if (ImGui.IsWindowAppearing())
            _keptPictureName = entry.Name;
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##Name", "Name", ref _keptPictureName, 100);
        _isPictureMenuOpen = true;
        if (ImGui.IsItemEdited())
            _renamedPicture = entry;
        if (ImGui.IsItemDeactivated())
            StoreKeptPictureName();
        if (ImGui.MenuItem("Put it where it was", string.Empty, false, problem == null))
            UseKeptPicture(entry, true);
        if (ImGui.MenuItem("Put it somewhere else...", string.Empty, false, problem == null))
            UseKeptPicture(entry, false);
        ImGui.Separator();
        // The looks that have it already keep it.
        if (ImGui.MenuItem("Do not keep it anymore"))
            DeleteKeptPicture(entry);
    }

    private void StoreKeptPictureName()
    {
        if (_renamedPicture is not { } entry)
            return;

        _renamedPicture = null;
        var name = _keptPictureName;
        _dellow.ExecuteBackgroundTask(() =>
        {
            try
            {
                _dellow.KeptPictures.Rename(entry, name);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The kept picture could not be renamed: {ex}");
                Notify.Error($"The picture could not be renamed: {ex.Message}");
            }

            return Task.CompletedTask;
        });
    }

    private void DeleteKeptPicture(KeptPicture entry)
    {
        _mainWindow.PreviewCache.Invalidate(entry.Folder);
        _dellow.ExecuteBackgroundTask(() =>
        {
            try
            {
                _dellow.KeptPictures.Delete(entry);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The kept picture could not be deleted: {ex}");
                Notify.Error($"The picture could not be deleted: {ex.Message}");
            }

            return Task.CompletedTask;
        });
    }

    private void KeepPicture(SkinStamp stamp)
        => _dellow.ExecuteBackgroundTask(() =>
        {
            try
            {
                if (_dellow.KeptPictures.Keep(stamp))
                    Notify.Success($"'{stamp.Picture.Name}' is in \"My pictures\" now.");
                else
                    Notify.Info($"'{stamp.Picture.Name}' is in \"My pictures\" already.");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The picture could not be kept: {ex}");
                Notify.Error($"The picture could not be kept: {ex.Message}");
            }

            return Task.CompletedTask;
        });

    /// <param name="usesPlace"> Whether it goes where it was. If there is nothing on this look, the user clicks on a place. </param>
    private void UseKeptPicture(KeptPicture entry, bool usesPlace)
    {
        var snapshotPath = _snapshotPath;
        _isReadingStamp = true;
        _stampError = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            SkinStamp? stamp = null;
            string? error = null;
            try
            {
                stamp = await KeptPictures.ReadAsync(entry).ConfigureAwait(false);
                // The window would stand still for a moment if this was done there.
                _ = stamp.Picture.Texture;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The kept picture could not be read: {ex}");
                error = $"The picture could not be read: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                _isReadingStamp = false;
                _stampError = error;
                // Another look can have been opened in the meantime.
                if (stamp == null || _snapshotPath == null || _snapshotPath != snapshotPath || _adjustments.Stamps.Count >= MaximumStamps)
                    return;

                if (usesPlace && !_labChanged && !_isSavingLab && !_isUpdatingParts && FindKeptPlace(stamp) is { } placed)
                {
                    StopPlacingStamp();
                    SetStamp(_adjustments.Stamps.Count, placed);
                    return;
                }

                PlaceStamp(new StampPlacement(stamp, null));
                if (usesPlace)
                    _placementNote = stamp.GearPath == null
                        ? "This look has no skin in that place, so choose another one."
                        : "This look does not wear that piece of gear, so choose another place.";
            });
        });
    }

    private SkinStamp? FindKeptPlace(SkinStamp stamp)
    {
        if (_shownModel is not { } model || !_showsCharacter)
            return null;

        // Without a pose, like the place.
        var picker = new SkinPicker(model);
        return picker.FindNear(stamp.Position, stamp.Normal, stamp.GearPath) is { } point
            ? stamp with { Position = picker.GetPlace(point).Position }
            : null;
    }
}
