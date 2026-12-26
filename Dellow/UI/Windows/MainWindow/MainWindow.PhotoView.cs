using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> The settings for photos that are taken by themselves, and the photos from around a look. </summary>
public partial class MainWindow
{
    private static readonly (PhotoPart Part, string Name)[] PhotoParts =
        [(PhotoPart.WholeBody, "Whole body"), (PhotoPart.UpperBody, "Upper body"), (PhotoPart.Face, "Face")];

    private const string LargePhotoPopupId = "Photo##Large";
    private const string NewViewPopupId = "New view##Photo";

    private string _viewName = string.Empty;
    private (string Folder, string Name)? _largePhoto;
    private bool _opensLargePhoto;
    private LookPhotoView? _largePhotoView;
    private PhotoViewPreview? _photoViewPreview;
    private LookPhotoView? _lookPhotoView;
    private LookPhotoView? _friendPhotoView;
    private LookPhotoView? _racePhotoView;
    // The ones whose files are missing are not tried in every frame.
    private readonly HashSet<string> _friendSidesTried = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Path, string Version)> _albumSidesTried = [];

    private void DrawPhotoViewSettings()
    {
        DellowTheme.DrawTitle("Automatic photos");
        AlbumUi.DrawMessage("Where the camera is for photos of friends' looks, and for the 3D photos of looks in your album.");
        var preferences = _dellow.Configuration.Photo;
        var view = preferences.View.GetValid();
        var before = view;
        var hasEnded = false;
        const float degrees = 180f / MathF.PI;
        var entries = _dellow.SyncedLooks.Entries;
        if ((entries.FirstOrDefault(entry => entry.Folder == _friendLookFolder) ?? entries.FirstOrDefault()) is { } look)
        {
            var width = ImGui.GetContentRegionAvail().X;
            hasEnded |= (_photoViewPreview ??= new PhotoViewPreview(_dellow)).Draw(look.Folder,
                new Vector2(width, Math.Min(width, 260f * ImGuiHelpers.GlobalScale)), ref view);
            if (!ImGui.IsItemActive())
                Im.Tooltip.OnHover("Drag to turn, scroll to go closer.");
        }

        using (ImRaii.ItemWidth(ImGui.GetContentRegionAvail().X * 0.6f))
        {
            DrawViewPresets(preferences, ref view, ref hasEnded);
            using (var combo = ImRaii.Combo("Shows", PhotoParts.First(part => part.Part == view.Part).Name))
            {
                if (combo)
                    foreach (var (part, name) in PhotoParts)
                        if (ImGui.Selectable(name, part == view.Part))
                            // The height was for the other part.
                            (view, hasEnded) = (view with { Part = part, Height = 0f }, true);
            }

            view = view with
            {
                Zoom = DrawSlider("Closeness", "Higher is closer. With 100%, all of it is just in the photo.", view.Zoom, PhotoView.ShortestZoom,
                    PhotoView.LongestZoom, "%.0f%%", 100f),
                Height = DrawSlider("Up and down", "Moves the camera up or down.", view.Height, -1f, 1f, "%.0f%%", 100f),
                Turn = DrawSlider("Turn", "From which side the first photo is taken. Zero is the front.", view.Turn, -MathF.PI, MathF.PI, "%.0f°", degrees),
                Tilt = DrawSlider("From above", "Below zero, the camera looks up.", view.Tilt, -PhotoView.MaximumTilt, PhotoView.MaximumTilt,
                    "%.0f°", degrees)
            };

            var count = view.SideCount;
            if (ImGui.SliderInt("Photos", ref count, 1, PhotoView.MaximumSideCount, count == 1 ? "Only one" : "%d from all sides", ImGuiSliderFlags.AlwaysClamp))
                view = view with { SideCount = count };
            hasEnded |= ImGui.IsItemDeactivatedAfterEdit();
            Im.Tooltip.OnHover("Each one is a photo of its own. Scroll or drag on the photo of a look to go around it.");
        }

        if (view != before)
            preferences.View = view;
        if (hasEnded)
            _dellow.Configuration.Save();
        DrawGameGraphicsSwitch(_dellow.Configuration);

        var half = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0f);
        if (AlbumUi.Button("Reset", FontAwesomeIcon.Undo, "Back to how it was at first.", half, disabled: view == PhotoView.Default))
        {
            preferences.View = PhotoView.Default;
            _dellow.Configuration.Save();
        }

        ImGui.SameLine();
        var photographer = _dellow.SyncedLookPhotographer;
        if (photographer.WaitingCount is var waiting and > 0)
        {
            if (AlbumUi.Button($"Stop ({waiting} left)", FontAwesomeIcon.Times, "The new photos so far stay.", half))
                photographer.Stop();
        }
        else if (AlbumUi.Button($"Take all {entries.Count} again", FontAwesomeIcon.Camera,
                     "Hold Ctrl to take new photos of all looks on the Friends page with this view, in the background.\n"
                     + "They replace the photos that are there, also the ones that you took yourself. Looks with missing files keep theirs.", half,
                     disabled: entries.Count == 0 || !ImGui.GetIO().KeyCtrl))
        {
            foreach (var entry in entries)
                photographer.Replace(entry.Folder, true);
        }

        return;

        float DrawSlider(string name, string tooltip, float value, float minimum, float maximum, string format, float scale)
        {
            var shown = value * scale;
            var hasChanged = ImGui.SliderFloat(name, ref shown, minimum * scale, maximum * scale, format, ImGuiSliderFlags.AlwaysClamp);
            hasEnded |= ImGui.IsItemDeactivatedAfterEdit();
            if (!ImGui.IsItemActive())
                Im.Tooltip.OnHover(tooltip);
            return hasChanged ? MathF.Round(shown) / scale : value;
        }
    }

    /// <summary> Whether looks of friends get photos at all. </summary>
    internal static void DrawFriendPhotoSwitch(Dellow dellow)
    {
        var hasNone = !dellow.Configuration.TakesPicturesOfFriends();
        if (Im.Checkbox("Save friends' looks without pictures", ref hasNone))
        {
            dellow.Configuration.TakePictureOfFriends = !hasNone;
            dellow.Configuration.Save();
            if (!hasNone)
                foreach (var entry in dellow.SyncedLooks.Entries)
                    dellow.SyncedLookPhotographer.Add(entry.Folder, true);
            else
                dellow.SyncedLookPhotographer.StopAutomatic(false);
        }

        Im.Tooltip.OnHover("Dellow still remembers what your friends wear, but takes no pictures of it, not even later.\n"
                           + "Pictures that are there already stay, and you can still take one yourself.");
    }

    internal static void DrawGameGraphicsSwitch(Configuration configuration)
    {
        var usesGame = configuration.Photo.UsesGameGraphics;
        if (ImGui.Checkbox("Take them with Game graphics", ref usesGame))
        {
            configuration.Photo.UsesGameGraphics = usesGame;
            configuration.Save();
        }

        Im.Tooltip.OnHover("The game itself draws the character for automatic photos, so that they look like in the game.\n"
                           + "That takes about 10 seconds for each look, and waits while the 3D page is open.\n"
                           + "If the game cannot do it, Dellow draws them as before. Photos that are there already do not change.");
    }

    /// <summary> Views to start from, and the ones that the player saved. </summary>
    private void DrawViewPresets(PhotoPreferences preferences, ref PhotoView view, ref bool hasEnded)
    {
        var current = view;
        var shown = PhotoView.Presets.Concat(preferences.OwnViews.Select(own => (Name: own.Key, View: own.Value)))
            .Where(preset => preset.View.IsLike(current)).Select(preset => preset.Name).FirstOrDefault("Your own");
        using (var combo = ImRaii.Combo("##ViewPreset", shown))
        {
            if (combo)
            {
                foreach (var (name, preset) in PhotoView.Presets)
                    if (ImGui.Selectable(name, name == shown))
                        (view, hasEnded) = (preset with { SideCount = view.SideCount }, true);
                if (preferences.OwnViews.Count > 0)
                    ImGui.Separator();
                foreach (var (name, preset) in preferences.OwnViews.OrderBy(own => own.Key, StringComparer.CurrentCultureIgnoreCase))
                    if (ImGui.Selectable($"{name}##own", name == shown))
                        (view, hasEnded) = (preset.GetValid() with { SideCount = view.SideCount }, true);
            }
        }

        Im.Tooltip.OnHover("Choose a view to start from.");
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Save, "Keep this view under a name of your own"))
        {
            _viewName = preferences.OwnViews.ContainsKey(shown) ? shown : string.Empty;
            ImGui.OpenPopup(NewViewPopupId);
        }

        DrawNewViewPopup(preferences, view);
        if (!preferences.OwnViews.ContainsKey(shown))
            return;

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Trash, "Hold Ctrl to delete this view of yours.", disabled: !ImGui.GetIO().KeyCtrl))
        {
            preferences.OwnViews.Remove(shown);
            _dellow.Configuration.Save();
        }
    }

    private void DrawNewViewPopup(PhotoPreferences preferences, PhotoView view)
    {
        using var popup = ImRaii.Popup(NewViewPopupId);
        if (!popup)
            return;

        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        var isDone = ImGui.InputTextWithHint("##ViewName", "Name of the view", ref _viewName, 40, ImGuiInputTextFlags.EnterReturnsTrue);
        var name = _viewName.Trim();
        // The list would have two of the same name.
        var isTaken = PhotoView.Presets.Any(preset => preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        ImGui.SameLine();
        isDone |= AlbumUi.Button(preferences.OwnViews.ContainsKey(name) ? "Replace" : "Save", null, isTaken ? "This name is taken." : string.Empty,
            kind: AlbumButton.Primary, disabled: name.Length == 0 || isTaken);
        if (!isDone || name.Length == 0 || isTaken)
            return;

        preferences.OwnViews[name] = view;
        _dellow.Configuration.Save();
        ImGui.CloseCurrentPopup();
    }

    private void DrawFriendPhoto(SyncedLookEntry look, Vector2 size)
    {
        var hasPicture = _previewCache.Get(look.Folder) != null;
        if ((_friendPhotoView ??= new LookPhotoView(_previewCache)).Draw(look.Folder, size,
                _dellow.SyncedLookPhotographer.IsWaiting(look.Folder) ? "The photo is being taken..." : "No picture yet",
                hasPicture ? "Click to see it large." : string.Empty) && hasPicture)
            ShowLargePhoto(look.Folder, GetOwnName(look) ?? look.FullName.Split('@')[0]);
        // Looks from before there were such photos get them when someone looks at them.
        if (_dellow.Configuration.TakesPicturesOfFriends() && hasPicture && GetFriendFiles(look) is { MissingWornCount: 0 }
            && _friendSidesTried.Add(look.Folder))
            _dellow.SyncedLookPhotographer.AddSides(look.Folder);
    }

    private void ShowLargePhoto(string folder, string name)
        => (_largePhoto, _opensLargePhoto) = ((folder, name), true);

    /// <summary> The photos of one look, as large as the screen allows. </summary>
    private void DrawLargePhoto()
    {
        if (_largePhoto is not var (folder, name))
            return;

        if (_opensLargePhoto)
        {
            ImGui.OpenPopup(LargePhotoPopupId);
            _largePhotoView = null;
        }

        _opensLargePhoto = false;
        var viewport = ImGui.GetWindowViewport();
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f));
        using var popup = ImRaii.Popup(LargePhotoPopupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings);
        if (!popup)
        {
            _largePhoto = null;
            return;
        }

        var view = _largePhotoView ??= new LookPhotoView(_previewCache);
        var length = MathF.Min(viewport.WorkSize.X * 0.8f, viewport.WorkSize.Y * 0.8f);
        view.Draw(folder, new Vector2(length), "No picture yet");
        var hasSides = view.Folders.Count > 1;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var quarter = new Vector2((length - spacing * 3f) / 4f, 0f);
        if (AlbumUi.Button("Turn", view.IsTurning ? FontAwesomeIcon.Pause : FontAwesomeIcon.Play,
                hasSides ? "Goes around the look by itself." : "There is only one photo of this look.", quarter,
                view.IsTurning && hasSides ? AlbumButton.Primary : AlbumButton.Normal, !hasSides))
            view.IsTurning ^= true;
        ImGui.SameLine();
        if (AlbumUi.Button("Copy", FontAwesomeIcon.Copy, "Then you can paste this photo, for example in a chat.", quarter) && view.Current is { } current)
            CopyPhoto(current);
        ImGui.SameLine();
        var target = PhotoFiles.GetFolder(_dellow.Configuration.Photo);
        if (AlbumUi.Button(hasSides ? "Save all" : "Save", FontAwesomeIcon.Save,
                $"Keeps {(hasSides ? $"all {view.Folders.Count} photos" : "this photo")} as pictures on your computer, in {target}", quarter))
            SavePhotos([.. view.Folders], name, target);
        ImGui.SameLine();
        if (AlbumUi.Button("Close", null, size: quarter))
            ImGui.CloseCurrentPopup();
    }

    private static async Task<IDalamudTextureWrap> ReadPhotoAsync(string folder)
        => await Svc.Texture.CreateFromImageAsync(await File.ReadAllBytesAsync(SnapshotPaths.From(folder).PreviewFile).ConfigureAwait(false), "Dellow.Photo")
            .ConfigureAwait(false);

    private void CopyPhoto(string folder)
        => _dellow.ExecuteTrackedTask("Copying photo", async _ =>
        {
            try
            {
                using var picture = await ReadPhotoAsync(folder).ConfigureAwait(false);
                await Svc.TextureReadback.CopyToClipboardAsync(picture, "Look", true).ConfigureAwait(false);
                Notify.Success("The photo was copied. You can paste it now.");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not copy the photo in '{folder}': {ex}");
                Notify.Error($"Could not copy the photo.\n{ex.Message}");
            }
        });

    private void SavePhotos(string[] folders, string name, string target)
    {
        var isSmall = _dellow.Configuration.Photo.SavesSmallFiles;
        _dellow.ExecuteTrackedTask("Saving photos", async task =>
        {
            try
            {
                foreach (var (index, folder) in folders.Index())
                {
                    await PhotoFiles.SaveAsync(target, folders.Length > 1 ? $"{name} side {index + 1}" : name, ReadPhotoAsync(folder), isSmall)
                        .ConfigureAwait(false);
                    task.Report((index + 1f) / folders.Length);
                }

                Notify.Success($"{(folders.Length == 1 ? "The photo was" : $"{folders.Length} photos were")} saved.\n{target}");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not save the photos of '{folders[0]}': {ex}");
                Notify.Error($"Could not save all of the photos.\n{ex.Message}");
            }
        });
    }

    /// <summary> Lets go of all photos of a look. Not while a frame is drawn that can show them. </summary>
    private void ForgetPhotos(string folder)
    {
        _previewCache.Invalidate(folder);
        foreach (var side in LookSidePhotos.GetPossibleFolders(folder))
            _previewCache.Invalidate(side);
    }
}
