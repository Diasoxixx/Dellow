using Dalamud.Interface.ImGuiFileDialog;
using Dellow.Services.ModelViewer;

namespace Dellow.UI.Windows;

/// <summary> Everything that can be changed about a photo. Belongs next to or below the picture. </summary>
/// <param name="savePreferences"> Called after something was changed that stays for the next photos. </param>
internal sealed class PhotoPanel(FileDialogManager fileDialogs, PhotoPreferences preferences, Action savePreferences)
{
    private const string NewPresetPopupId = "New style##Photo";

    private static readonly (PhotoFilter Filter, string Name)[] Filters =
    [
        (PhotoFilter.None, "None"), (PhotoFilter.GoldenHour, "Golden hour"), (PhotoFilter.CoolNight, "Cool night"),
        (PhotoFilter.SoftPink, "Soft pink"), (PhotoFilter.Cinema, "Cinema"), (PhotoFilter.OldFilm, "Old film"),
        (PhotoFilter.BlackAndWhite, "Black and white")
    ];

    private static readonly (PhotoFrame Frame, string Name)[] Frames =
    [
        (PhotoFrame.Free, "Like the window"), (PhotoFrame.Square, "Square (1:1)"), (PhotoFrame.Portrait, "Portrait (4:5)"),
        (PhotoFrame.Phone, "Phone (9:16)"), (PhotoFrame.Wide, "Wide (16:9)"), (PhotoFrame.Cinema, "Cinema (21:9)")
    ];

    private static readonly (PhotoSize Size, string Name)[] Sizes =
    [
        (PhotoSize.Screen, "As you see it (2048 or more)"), (PhotoSize.Medium, "Full HD (1920)"), (PhotoSize.Large, "Large (2560)"),
        (PhotoSize.Huge, "4K (3840)")
    ];

    private string _presetName = string.Empty;

    /// <summary> Whether the next click on the picture chooses what is sharp. </summary>
    public bool IsPickingFocus { get; private set; }

    /// <summary> Has to be called with the clicked place in the finished photo, from 0 to 1, while the focus is picked. </summary>
    public void PickFocus(ref PhotoSettings settings, Vector2 place)
    {
        IsPickingFocus = false;
        settings = settings with { FocusPoint = Vector2.Clamp(place, Vector2.Zero, Vector2.One) };
        Remember(settings);
    }

    /// <param name="canBlur"> Whether it is known how far away everything in the picture is. </param>
    /// <param name="canPickFocus"> Whether something else than the character can be sharp. </param>
    /// <returns> Whether the picture has to be made again. </returns>
    public bool Draw(ref PhotoSettings settings, bool canBlur = true, bool canPickFocus = true)
    {
        var before = settings;
        var hasEnded = false;
        using var id = ImRaii.PushId("PhotoPanel");
        using var width = ImRaii.ItemWidth(Math.Max(ImGui.GetContentRegionAvail().X * 0.58f, 80f * ImGuiHelpers.GlobalScale));

        DrawStyles(ref settings, ref hasEnded);

        DrawHeader("Light");
        settings = settings with
        {
            Exposure = DrawSlider("Brightness", "Lets more or less light in.", settings.Exposure, -1f, 1f, ref hasEnded,
                PhotoSettings.MaximumExposure),
            Contrast = DrawSlider("Contrast", "Makes dark parts darker and bright parts brighter.", settings.Contrast, -1f, 1f, ref hasEnded),
            Glow = DrawSlider("Glow", "Bright parts shine softly.", settings.Glow, 0f, 1f, ref hasEnded),
            Vignette = DrawSlider("Dark corners", "Leads the eye to the middle.", settings.Vignette, 0f, 1f, ref hasEnded)
        };

        DrawHeader("Colors");
        settings = settings with
        {
            Saturation = DrawSlider("Color strength", "All the way down is gray.", settings.Saturation, -1f, 1f, ref hasEnded),
            Warmth = DrawSlider("Warmth", "Up is like sunlight, down is like moonlight.", settings.Warmth, -1f, 1f, ref hasEnded)
        };
        settings = settings with { Filter = DrawChoice("Filter", "Changes all colors in one go.", Filters, settings.Filter, ref hasEnded) };
        if (settings.Filter != PhotoFilter.None)
            settings = settings with
            {
                FilterStrength = DrawSlider("Filter strength", string.Empty, settings.FilterStrength, 0f, 1f, ref hasEnded)
            };

        DrawHeader("Blur");
        DrawBlur(ref settings, canBlur, canPickFocus, ref hasEnded);

        DrawHeader("Picture");
        settings = settings with
        {
            Frame = DrawChoice("Shape", "The shape of the photo.", Frames, settings.Frame, ref hasEnded),
            Size = DrawChoice("Size", "How many pixels the longer side of the saved photo has.\nLarge photos take a moment.", Sizes,
                settings.Size, ref hasEnded)
        };
        var savesSmallFiles = preferences.SavesSmallFiles;
        if (Im.Checkbox("Small files", ref savesSmallFiles))
        {
            preferences.SavesSmallFiles = savesSmallFiles;
            savePreferences();
        }

        Im.Tooltip.OnHover("Saves pictures as .jpg, which need about a tenth of the space. The difference is hard to see.\n"
                           + "Photos in your album and of friends are always small.");
        DrawFolder();

        if (hasEnded)
            Remember(settings);
        // The size only matters for the file.
        return settings with { Size = before.Size } != before;
    }

    private void DrawStyles(ref PhotoSettings settings, ref bool hasEnded)
    {
        // Compared without what belongs to a single photo.
        var current = settings;
        var shown = PhotoSettings.Presets.Select(preset => (preset.Name, preset.Settings))
            .Concat(preferences.OwnPresets.Select(preset => (Name: preset.Key, Settings: preset.Value)))
            .Where(preset => current.WithLookOf(preset.Settings) == current).Select(preset => preset.Name)
            .FirstOrDefault("Your own mix");

        using (var combo = ImRaii.Combo("##Style", shown))
        {
            if (combo)
            {
                foreach (var (name, preset) in PhotoSettings.Presets)
                {
                    if (!ImGui.Selectable(name, name == shown))
                        continue;

                    settings = settings.WithLookOf(preset);
                    hasEnded = true;
                }

                if (preferences.OwnPresets.Count > 0)
                    ImGui.Separator();
                foreach (var (name, preset) in preferences.OwnPresets.OrderBy(preset => preset.Key, StringComparer.CurrentCultureIgnoreCase))
                {
                    if (!ImGui.Selectable($"{name}##own", name == shown))
                        continue;

                    settings = settings.WithLookOf(preset.GetValid());
                    hasEnded = true;
                }
            }
        }

        if (ImGui.IsItemHovered())
            Im.Tooltip.OnHover("Choose a style to start from.");

        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Save, "Keep this mix as your own style"))
        {
            _presetName = preferences.OwnPresets.ContainsKey(shown) ? shown : string.Empty;
            ImGui.OpenPopup(NewPresetPopupId);
        }

        DrawNewPresetPopup(settings);

        ImGui.SameLine();
        if (preferences.OwnPresets.ContainsKey(shown))
        {
            if (UiHelpers.IconButton(FontAwesomeIcon.Trash, "Delete this style of yours.\nHold Ctrl to delete it.",
                    disabled: !ImGui.GetIO().KeyCtrl))
            {
                preferences.OwnPresets.Remove(shown);
                savePreferences();
            }
        }
        else if (UiHelpers.IconButton(FontAwesomeIcon.Undo, "Back to the natural look", disabled: settings.IsNeutral))
        {
            settings = settings.WithLookOf(PhotoSettings.Default);
            hasEnded = true;
        }
    }

    private void DrawNewPresetPopup(PhotoSettings settings)
    {
        using var popup = ImRaii.Popup(NewPresetPopupId);
        if (!popup)
            return;

        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        var isDone = ImGui.InputTextWithHint("##Name", "Name of the style", ref _presetName, 40, ImGuiInputTextFlags.EnterReturnsTrue);
        var name = _presetName.Trim();
        // The list would have two of the same name.
        var isTaken = PhotoSettings.Presets.Any(preset => preset.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        ImGui.SameLine();
        isDone |= AlbumUi.Button(preferences.OwnPresets.ContainsKey(name) ? "Replace" : "Save", null,
            isTaken ? "This name is taken." : string.Empty, kind: AlbumButton.Primary, disabled: name.Length == 0 || isTaken);
        if (!isDone || name.Length == 0 || isTaken)
            return;

        preferences.OwnPresets[name] = PhotoSettings.Default.WithLookOf(settings);
        savePreferences();
        ImGui.CloseCurrentPopup();
    }

    private void DrawBlur(ref PhotoSettings settings, bool canBlur, bool canPickFocus, ref bool hasEnded)
    {
        if (!canBlur)
        {
            IsPickingFocus = false;
            ImGui.TextDisabled("Not possible with this picture.");
            return;
        }

        settings = settings with
        {
            Blur = DrawSlider("Strength", "Blurs what is in front of and behind the focus, like a real camera.", settings.Blur, 0f, 1f,
                ref hasEnded)
        };
        if (settings.Blur <= 0f)
        {
            IsPickingFocus = false;
            return;
        }

        settings = settings with
        {
            SharpArea = DrawSlider("Sharp area", "How much around the focus stays sharp.", settings.SharpArea, 0f, 1f, ref hasEnded)
        };

        if (!canPickFocus)
        {
            IsPickingFocus = false;
            return;
        }

        if (AlbumUi.Button(IsPickingFocus ? "Click the picture..." : "Choose focus", FontAwesomeIcon.Crosshairs,
                "Then click the part of the picture that should be sharp.",
                kind: IsPickingFocus ? AlbumButton.Primary : AlbumButton.Normal))
            IsPickingFocus = !IsPickingFocus;
        ImGui.SameLine();
        if (AlbumUi.Button("Face", FontAwesomeIcon.Smile, "Keep the face sharp.", disabled: settings.FocusPoint == null))
        {
            IsPickingFocus = false;
            settings = settings with { FocusPoint = null };
            hasEnded = true;
        }
    }

    private void DrawFolder()
    {
        var folder = PhotoFiles.GetFolder(preferences);
        Im.Input.Text("##PhotoFolder", ref folder, flags: InputTextFlags.ReadOnly);
        Im.Tooltip.OnHover(folder);
        ImGui.SameLine();
        if (UiHelpers.IconButton(FontAwesomeIcon.Folder, "Choose where photos are saved"))
            fileDialogs.OpenFolderDialog("Where do you want to save photos?", (isChosen, path) =>
            {
                if (!isChosen || string.IsNullOrEmpty(path) || !Directory.Exists(path))
                    return;

                preferences.Folder = path;
                savePreferences();
            });

        ImGui.SameLine();
        ImGui.TextUnformatted("Folder");
    }

    private static void DrawHeader(string text)
    {
        ImGui.Spacing();
        ImGui.TextDisabled(text);
        ImGui.Separator();
    }

    /// <summary> Shows the value in percent of the maximum. </summary>
    private static float DrawSlider(string name, string tooltip, float value, float minimum, float maximum, ref bool hasEnded,
        float scale = 1f)
    {
        var percent = value / scale * 100f;
        var hasChanged = ImGui.SliderFloat(name, ref percent, minimum * 100f, maximum * 100f, "%.0f%%", ImGuiSliderFlags.AlwaysClamp);
        hasEnded |= ImGui.IsItemDeactivatedAfterEdit();
        if (tooltip.Length > 0 && !ImGui.IsItemActive())
            Im.Tooltip.OnHover(tooltip);
        // Whole numbers, so that zero is easy to hit.
        return hasChanged ? MathF.Round(percent) / 100f * scale : value;
    }

    private static T DrawChoice<T>(string name, string tooltip, (T Value, string Name)[] choices, T value, ref bool hasEnded)
        where T : struct, Enum
    {
        using var combo = ImRaii.Combo(name, choices.First(choice => choice.Value.Equals(value)).Name);
        if (!combo)
        {
            if (ImGui.IsItemHovered())
                Im.Tooltip.OnHover(tooltip);
            return value;
        }

        foreach (var (choice, text) in choices)
        {
            if (!ImGui.Selectable(text, choice.Equals(value)) || choice.Equals(value))
                continue;

            value = choice;
            hasEnded = true;
        }

        return value;
    }

    private void Remember(PhotoSettings settings)
    {
        // Another photo has something else at that place.
        preferences.Settings = settings with { FocusPoint = null };
        savePreferences();
    }
}
