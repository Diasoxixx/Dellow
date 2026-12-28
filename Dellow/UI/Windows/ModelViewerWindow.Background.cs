using System.Threading;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

public sealed partial class ModelViewerWindow
{
    private const string BackgroundPopupId = "Background##ModelViewer";
    // In a place, the camera stays this far above the ground.
    private const float MinimumCameraHeight = 0.05f;
    private const int MaximumShownProblems = 5;

    internal static readonly ViewerBackground DefaultBackground = BackgroundCatalog.Gradients[0].Colors;

    // The lists stay the same while the game runs.
    private BackgroundCatalog? _backgrounds;
    private bool _isReadingBackgrounds;
    private string _backgroundFilter = string.Empty;

    // The old background stays until the new one is there. Null before the first one was read.
    private ViewerBackground? _background;
    private CancellationTokenSource? _backgroundLoading;
    private int _backgroundVersion;
    private bool _wasBackgroundStarted;
    private string? _backgroundError;
    private IReadOnlyList<string> _backgroundProblems = [];

    // What the graphics card has. A new renderer starts without a background.
    private ModelRenderer? _backgroundRenderer;
    private ViewerBackground? _shownBackground;
    // What was sent there ahead for the newest background. The renderer takes it.
    private UploadedTextures? _backgroundTextures;

    private ViewerBackgroundSettings BackgroundSettings
        => _dellow.Configuration.ViewerBackground ??= new ViewerBackgroundSettings();

    private void DrawBackgroundButton()
    {
        if (UiHelpers.IconButton(FontAwesomeIcon.Image, "Choose what is behind the model"))
            OpenBackgroundPopup();

        DrawBackgroundPopup();
    }

    private void OpenBackgroundPopup()
    {
        _backgroundFilter = string.Empty;
        ReadBackgrounds();
        ImGui.OpenPopup(BackgroundPopupId);
    }

    private void DrawBackgroundPopup()
    {
        using var popup = ImRaii.Popup(BackgroundPopupId);
        if (!popup)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var size = new Vector2(360f, 340f) * scale;
        using (var tabs = ImRaii.TabBar("##Backgrounds"))
        {
            if (tabs)
            {
                DrawTab("Colors", size, false, DrawColors);
                DrawTab("Pictures", size, true, DrawPictures);
                DrawTab("Places", size, true, DrawPlaces);
            }
        }

        ImGui.Separator();
        var settings = BackgroundSettings;
        ImGui.SetNextItemWidth(220f * scale);
        using (ImRaii.Disabled(settings.Kind != ViewerBackgroundKind.Place))
        {
            var turn = settings.Turn;
            if (ImGui.SliderAngle("Turn the place", ref turn, -180f, 180f))
            {
                settings.Turn = turn;
                _needsDrawing = true;
            }

            SaveAfterEdit();
        }

        if (settings.Kind != ViewerBackgroundKind.Place)
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, "Only a place can be turned. Pick one under Places first.");

        ImGui.SetNextItemWidth(220f * scale);
        using (ImRaii.Disabled(settings.Kind == ViewerBackgroundKind.Colors))
        {
            var blur = settings.Blur * 100f;
            if (ImGui.SliderFloat("Blur", ref blur, 0f, 100f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp))
            {
                settings.Blur = blur / 100f;
                _needsDrawing = true;
            }

            SaveAfterEdit();
        }

        if (settings.Kind == ViewerBackgroundKind.Colors)
            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, "Plain colors cannot be blurred. Pick a picture or a place first.");
    }

    private void DrawTab(string name, Vector2 size, bool hasFilter, Action draw)
    {
        using var tab = ImRaii.TabItem(name);
        if (!tab)
            return;

        if (hasFilter)
        {
            ImGui.SetNextItemWidth(size.X);
            ImGui.InputTextWithHint("##Filter", "Search...", ref _backgroundFilter, 64);
        }

        // The search stays in view while the list scrolls.
        using var list = ImRaii.Child($"##{name}", size, false);
        if (list)
            draw();
    }

    private void DrawColors()
    {
        var settings = BackgroundSettings;
        foreach (var (name, colors) in BackgroundCatalog.Gradients)
        {
            var isSelected = settings.Kind == ViewerBackgroundKind.Colors && settings.Top == colors.Top
                                                                         && settings.Bottom == colors.Bottom;
            if (DrawRow(name, isSelected, DrawSwatch))
                PickColors(colors.Top, colors.Bottom);

            void DrawSwatch(Vector2 topLeft, Vector2 bottomRight)
            {
                var top = ImGui.GetColorU32(new Vector4(colors.Top, 1f));
                var bottom = ImGui.GetColorU32(new Vector4(colors.Bottom, 1f));
                ImGui.GetWindowDrawList().AddRectFilledMultiColor(topLeft, bottomRight, top, top, bottom, bottom);
            }
        }

        ImGui.Separator();
        ImGui.TextDisabled("Own colors");
        var (ownTop, ownBottom) = (settings.Top, settings.Bottom);
        if (ImGui.ColorEdit3("Top", ref ownTop))
            PickColors(ownTop, settings.Bottom, false);
        SaveAfterEdit();
        if (ImGui.ColorEdit3("Bottom", ref ownBottom))
            PickColors(settings.Top, ownBottom, false);
        SaveAfterEdit();
    }

    private void DrawPictures()
    {
        var settings = BackgroundSettings;
        if (ImGui.Selectable("Open your own picture...", settings.Kind == ViewerBackgroundKind.PictureFile))
        {
            OpenPictureFile();
            ImGui.CloseCurrentPopup();
        }

        if (settings.Kind == ViewerBackgroundKind.PictureFile)
            ImGui.TextDisabled(settings.Name);

        DrawGroups(_backgrounds?.Pictures ?? [], picture => picture.Name, picture => picture.Group, picture =>
        {
            var isSelected = settings.Kind == ViewerBackgroundKind.GamePicture && settings.Path == picture.Path;
            // Only the ones in view are loaded.
            return DrawRow(picture.Name, isSelected, (topLeft, bottomRight) =>
            {
                if (Svc.Texture.GetFromGame(picture.ThumbnailPath).GetWrapOrDefault() is not { Height: > 0 } thumbnail)
                    return;

                var size = bottomRight - topLeft;
                var fit = new Vector2(thumbnail.Width, thumbnail.Height)
                          * Math.Min(size.X / thumbnail.Width, size.Y / thumbnail.Height);
                var start = topLeft + (size - fit) / 2f;
                ImGui.GetWindowDrawList().AddImage(thumbnail.Handle, start, start + fit);
            });
        }, picture => Pick(ViewerBackgroundKind.GamePicture, picture.Path, picture.Name));
    }

    private void DrawPlaces()
    {
        var settings = BackgroundSettings;
        DrawGroups(_backgrounds?.Places ?? [], place => place.Name, place => place.Group,
            place => ImGui.Selectable(place.Name, settings.Kind == ViewerBackgroundKind.Place && settings.Path == place.LevelPath),
            place => Pick(ViewerBackgroundKind.Place, place.LevelPath, place.Name));
    }

    /// <param name="draw"> Draws an entry and returns whether it was clicked. </param>
    private void DrawGroups<T>(IReadOnlyList<T> entries, Func<T, string> getName, Func<T, string> getGroup, Func<T, bool> draw,
        Action<T> pick)
    {
        if (_isReadingBackgrounds)
        {
            UiHelpers.DrawLoadingText("Looking for backgrounds...");
            return;
        }

        string? group = null;
        foreach (var (index, entry) in entries.Index())
        {
            // Both can be searched, so that a region shows all of its places.
            if (!LookSearch.HasAllWords($"{getName(entry)}\n{getGroup(entry)}", _backgroundFilter))
                continue;

            if (getGroup(entry) != group)
            {
                group = getGroup(entry);
                ImGui.Spacing();
                ImGui.TextDisabled(group);
                ImGui.Separator();
            }

            using var id = ImRaii.PushId(index);
            if (draw(entry))
                pick(entry);
        }

        if (group == null)
            ImGui.TextDisabled("Nothing found.");
    }

    /// <summary> An entry with a picture in front of its name. The popup stays open to try others. </summary>
    private static bool DrawRow(string name, bool isSelected, Action<Vector2, Vector2> drawPicture)
    {
        var height = ImGui.GetFrameHeight() * 1.8f;
        var pictureSize = new Vector2(height * 1.6f, height);
        var topLeft = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.Selectable($"##{name}", isSelected, ImGuiSelectableFlags.DontClosePopups,
            new Vector2(0f, height));
        if (!ImGui.IsItemVisible())
            return isClicked;

        drawPicture(topLeft, topLeft + pictureSize);
        var textTop = topLeft.Y + (height - ImGui.GetTextLineHeight()) / 2f;
        ImGui.GetWindowDrawList().AddText(new Vector2(topLeft.X + pictureSize.X + ImGui.GetStyle().ItemSpacing.X, textTop),
            ImGui.GetColorU32(ImGuiCol.Text), name);
        return isClicked;
    }

    private void OpenPictureFile()
    {
        var folder = BackgroundSettings.Kind == ViewerBackgroundKind.PictureFile
            ? Path.GetDirectoryName(BackgroundSettings.Path)
            : null;
        _dellow.FileDialogManager.OpenFileDialog("Open Picture", "Pictures{.png,.jpg,.jpeg,.bmp,.webp}", (isPicked, paths) =>
        {
            if (isPicked && paths.Count > 0)
                Pick(ViewerBackgroundKind.PictureFile, paths[0], Path.GetFileName(paths[0]));
        }, 1, Directory.Exists(folder) ? folder : null);
    }

    private void PickColors(Vector3 top, Vector3 bottom, bool saves = true)
    {
        var settings = BackgroundSettings;
        (settings.Kind, settings.Top, settings.Bottom) = (ViewerBackgroundKind.Colors, top, bottom);
        if (saves)
            _dellow.Configuration.Save();
        StartBackground();
    }

    private void Pick(ViewerBackgroundKind kind, string path, string name)
    {
        var settings = BackgroundSettings;
        (settings.Kind, settings.Path, settings.Name) = (kind, path, name);
        _dellow.Configuration.Save();
        StartBackground();
    }

    private void SaveAfterEdit()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
            _dellow.Configuration.Save();
    }

    private void ReadBackgrounds()
    {
        if (_backgrounds != null || _isReadingBackgrounds)
            return;

        _isReadingBackgrounds = true;
        _dellow.ExecuteBackgroundTask(() =>
        {
            BackgroundCatalog? catalog = null;
            try
            {
                catalog = BackgroundCatalog.Read();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The backgrounds could not be listed: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                _backgrounds = catalog;
                _isReadingBackgrounds = false;
            });
            return Task.CompletedTask;
        });
    }

    /// <summary> Reads what the settings say. </summary>
    private void StartBackground()
    {
        CancelBackground();
        _wasBackgroundStarted = true;
        _backgroundError = null;
        var version = _backgroundVersion;
        var settings = BackgroundSettings;
        var (kind, path, name) = (settings.Kind, settings.Path, settings.Name);
        if (kind == ViewerBackgroundKind.Colors)
        {
            _background = new ViewerBackground.Colors(settings.Top, settings.Bottom);
            return;
        }

        var loading = _backgroundLoading = new CancellationTokenSource();
        var token = loading.Token;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            ViewerBackground? background = null;
            UploadedTextures? textures = null;
            string? error = null;
            try
            {
                background = await ReadBackgroundAsync(kind, path, name, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // A place has so many textures that the game would stand still if the renderer had to send them.
                textures = new UploadedTextures(Svc.PluginInterface.UiBuilder.DeviceHandle, background, texture => _renderer?.Knows(texture) == true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The background '{path}' could not be read: {ex}");
                error = $"{name} could not be read: {ex.Message}";
            }

            _dellow.QueueAction(() =>
            {
                if (version != _backgroundVersion)
                {
                    textures?.Dispose();
                    return;
                }

                loading.Dispose();
                _backgroundLoading = null;
                _backgroundError = error;
                if (background == null)
                    return;

                _backgroundTextures?.Dispose();
                (_background, _backgroundTextures) = (background, textures);
            });
        });
    }

    /// <summary> Reads everything but colors, which are in the settings themselves. </summary>
    internal static async Task<ViewerBackground> ReadBackgroundAsync(ViewerBackgroundKind kind, string path, string name, CancellationToken token)
        => kind switch
        {
            ViewerBackgroundKind.GamePicture => BackgroundCatalog.ReadGamePicture(path),
            ViewerBackgroundKind.PictureFile => await BackgroundCatalog.ReadPictureFileAsync(path, token).ConfigureAwait(false),
            ViewerBackgroundKind.Place => BackgroundCatalog.ReadPlace(new SceneryPlace(name, string.Empty, path), token),
            // From a newer version.
            _ => DefaultBackground
        };

    private void CancelBackground()
    {
        ++_backgroundVersion;
        _backgroundLoading?.Cancel();
        _backgroundLoading = null;
    }

    /// <summary> Lets go of the background. It is read again the next time that it is needed. </summary>
    private void ForgetBackground()
    {
        CancelBackground();
        _wasBackgroundStarted = false;
        _background = null;
        _backgroundTextures?.Dispose();
        _backgroundTextures = null;
        _backgroundError = null;
        _backgroundProblems = [];
        _backgroundRenderer = null;
        _shownBackground = null;
    }

    /// <summary> Gives the background to the renderer, if either of them is new. </summary>
    private void UpdateBackground()
    {
        if (!_wasBackgroundStarted)
            StartBackground();
        if (_renderer is not { } renderer)
            return;

        var background = _background ?? DefaultBackground;
        if (_backgroundRenderer != renderer || _shownBackground != background)
        {
            (_backgroundRenderer, _shownBackground) = (renderer, background);
            _needsDrawing = true;
            try
            {
                _backgroundProblems = [.. renderer.SetBackground(background)];
                if (background is ViewerBackground.Place place)
                    _backgroundProblems = place.Scenery.Problems.Concat(_backgroundProblems).Distinct().ToArray();
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Viewer] The background could not be shown: {ex}");
                _background = _shownBackground = DefaultBackground;
                renderer.SetBackground(DefaultBackground);
                _backgroundError = $"The background could not be shown: {ex.Message}";
                _backgroundProblems = [];
            }
        }

        renderer.BackgroundTurn = BackgroundSettings.Turn;
        renderer.BackgroundBlur = BackgroundSettings.Blur;
    }

    private IEnumerable<string> GetBackgroundProblems()
    {
        if (_backgroundError != null)
            yield return $"Background: {_backgroundError}";
        // Places have hundreds of files, and a few that are missing hardly matter.
        foreach (var problem in _backgroundProblems.Take(MaximumShownProblems))
            yield return $"Background: {problem}";
        if (_backgroundProblems.Count > MaximumShownProblems)
            yield return $"Background: {_backgroundProblems.Count - MaximumShownProblems} more problems";
    }

    /// <summary> Keeps the camera above the ground of a place. Without one, the model can be seen from below. </summary>
    private void LimitToGround(Vector2 area)
    {
        if (_shownBackground is not ViewerBackground.Place)
            return;

        _target.Y = Math.Max(_target.Y, MinimumCameraHeight);
        var distance = GetDistance(area);
        var minimumPitch = -MathF.Asin(Math.Clamp((_target.Y - MinimumCameraHeight) / Math.Max(distance, 0.001f), 0f, 1f));
        if (_pitch >= minimumPitch)
            return;

        _pitch = minimumPitch;
        _needsDrawing = true;
    }
}
