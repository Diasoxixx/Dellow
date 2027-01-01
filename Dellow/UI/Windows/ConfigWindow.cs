using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using ECommons.GameHelpers;
using Dellow.Services;
using Dellow.Services.Glow;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public sealed partial class ConfigWindow : DellowWindow, IDisposable
{
    private readonly IActiveSnapshotManager _activeSnapshotManager;
    private readonly Configuration _configuration;
    private readonly Dellow _dellow;
    private readonly IIpcManager _ipcManager;

    public ConfigWindow(Dellow dellow, Configuration configuration, IActiveSnapshotManager activeSnapshotManager,
        IIpcManager ipcManager)
        : base(
            "Dellow Settings",
            ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            // Dalamud makes it larger with the scale.
            MinimumSize = new Vector2(480, 280),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        _dellow = dellow;
        _configuration = configuration;
        _activeSnapshotManager = activeSnapshotManager;
        _ipcManager = ipcManager;
        _dellow.SnapshotsUpdated += OnSnapshotsUpdated;
    }

    public void Dispose()
    {
        _storageCancellation.Cancel();
        _dellow.SnapshotsUpdated -= OnSnapshotsUpdated;
    }

    public override void Draw()
    {
        using var tabBar = Im.TabBar.Begin("DellowSettingsTabs"u8);
        if (!tabBar)
            return;

        using (var tab = Im.TabBar.BeginItem("General"u8))
        {
            if (tab)
                DrawPage(DrawGeneralTab);
        }

        using (var tab = Im.TabBar.BeginItem("Capture"u8))
        {
            if (tab)
                DrawPage(DrawCaptureTab);
        }

        using (var tab = Im.TabBar.BeginItem("Storage"u8))
        {
            if (tab)
                DrawPage(DrawStorageTab);
        }

        using (var tab = Im.TabBar.BeginItem("Integrations"u8))
        {
            if (tab)
                DrawPage(DrawIntegrationsTab);
        }
    }

    /// <summary> The tabs stay in place while the rest scrolls in a small window. </summary>
    private static void DrawPage(Action draw)
    {
        using var child = ImRaii.Child("Page", ImGui.GetContentRegionAvail(), false);
        if (child)
            draw();
    }

    private void DrawGeneralTab()
    {
        Im.Text("Notifications"u8);
        ImGui.Spacing();
        DrawNotificationSetting();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("Behavior"u8);
        ImGui.Spacing();

        var stays = _configuration.StaysWhenGameUiIsHidden;
        if (Im.Checkbox("Keep Dellow open when the game UI is hidden", ref stays))
        {
            _configuration.StaysWhenGameUiIsHidden = stays;
            Svc.PluginInterface.UiBuilder.DisableUserUiHide = stays;
            _configuration.Save();
        }

        Im.Tooltip.OnHover("The windows of Dellow stay when you hide the interface of the game, for example with Scroll Lock.\n"
                           + "Turn this off to hide them, too. In GPose, they always stay.");

        var disableRevert = _configuration.DisableAutomaticRevert;
        if (Im.Checkbox("Disable automatic revert on GPose exit", ref disableRevert))
        {
            if (_configuration.DisableAutomaticRevert && !disableRevert)
            {
                if (Player.Available)
                {
                    PluginLog.Debug("DisableAutomaticRevert unticked, reverting local player.");
                    var localPlayer = Player.Object;
                    if (localPlayer != null)
                        _activeSnapshotManager.RevertSnapshotForCharacter(localPlayer);
                }
            }

            _configuration.DisableAutomaticRevert = disableRevert;
            _configuration.Save();
        }

        Im.Tooltip.OnHover(
            "When enabled, looks stay applied after leaving GPose instead of reverting automatically.");

        using (Im.Indent())
        {
            using (var d = ImRaii.Disabled(!_configuration.DisableAutomaticRevert))
            {
                var allowOutside = _configuration.AllowOutsideGpose;
                if (Im.Checkbox("Allow loading onto your character outside GPose", ref allowOutside))
                {
                    _configuration.AllowOutsideGpose = allowOutside;
                    _configuration.Save();
                }

                // Says why it is greyed out, so it shows then, too.
                Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                    "Requires automatic revert to be disabled. Apply looks to yourself while not in GPose.");
            }
        }

        ImGui.Spacing();
        DrawInlineWarning("These options are unsupported and may cause issues.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("Experimental"u8);
        ImGui.Spacing();
        DrawCrowdSetting();
        DrawGlowSetting();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("Exports"u8);
        ImGui.Spacing();
        _dellow.ModExport.DrawOption("Put exported mods straight into Penumbra");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        Im.Text("Maintenance"u8);
        ImGui.Spacing();

        var deleteUniqueHistoryFiles = _configuration.DeleteUniqueFilesWithGlamourerHistoryEntry;
        if (Im.Checkbox("Delete unused files with Glamourer history entries", ref deleteUniqueHistoryFiles))
        {
            _configuration.DeleteUniqueFilesWithGlamourerHistoryEntry = deleteUniqueHistoryFiles;
            _configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Opt-in and disabled by default. When enabled, deleting a Glamourer history entry also deletes managed "
            + "files of looks that are not used by the current state or any remaining Glamourer history entry. "
            + "Customize+ entries do not own files.");

        ImGui.Spacing();

        if (Im.Button("Scan for Looks in the Old Format", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
            _dellow.ManuallyRunMigration();

        Im.Tooltip.OnHover(
            "Scan the working directory for old-format looks and migrate them.\n"
            + "A backup is created before any changes are made.");
    }

    private void DrawCrowdSetting()
    {
        var hider = _dellow.CrowdHider;
        var hides = _configuration.HidesCrowd;
        if (Im.Checkbox("Hide everyone who does not target me and is not synced with me", ref hides))
            hider.SetOn(hides);

        Im.Tooltip.OnHover("Other players disappear together with their minions, mounts and pets. Only you see this.\n"
                           + "Someone who targets you appears, and disappears a few seconds after they stop.\n"
                           + "People you are synced with always stay. In duties, everyone is shown.\n"
                           + "You can also write /dellow crowd in the chat.");
        if (!hides)
            return;

        if (hider.Problem is { } problem)
            DrawInlineWarning(problem);
        else
            ImGui.TextDisabled($"Hidden right now: {hider.HiddenPeople}");
    }

    private static readonly (GlowStyle Style, string Name)[] GlowStyles =
    [
        (GlowStyle.Hearts, "Hearts (cute)"),
        (GlowStyle.Paws, "Cat paws (cute)"),
        (GlowStyle.Butterflies, "Butterflies (cute)"),
        (GlowStyle.MagicCircle, "Magic circle (cool)"),
        (GlowStyle.Spirals, "Spirals of light (cool)")
    ];

    private void DrawGlowSetting()
    {
        var settings = _configuration.TargeterGlow;
        var isOn = settings.IsOn;
        if (Im.Checkbox("Show a 3D effect around people who target me", ref isOn))
        {
            settings.IsOn = isOn;
            _configuration.Save();
        }

        Im.Tooltip.OnHover("Only you see it. It works with and without hiding the others.\n"
                           + "It is not shown in duties, cutscenes and GPose. Behind a wall, it is weaker.\n"
                           + "You can also write /dellow glow in the chat.");
        if (!isOn)
            return;

        using var indent = Im.Indent();
        ImGui.SetNextItemWidth(200f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("##GlowStyle", Array.Find(GlowStyles, item => item.Style == settings.Style).Name))
        {
            if (combo)
                foreach (var (style, name) in GlowStyles)
                    if (ImGui.Selectable(name, style == settings.Style))
                    {
                        settings.Style = style;
                        _configuration.Save();
                        _dellow.TargeterGlow.Preview();
                    }
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Try it on me", FontAwesomeIcon.Magic, "Shows it around your own character for a few seconds."))
            _dellow.TargeterGlow.Preview();

        var color = settings.Color ?? GlowPainter.GetColors(settings.Style).Main;
        if (ImGui.ColorEdit3("Color##Glow", ref color, ImGuiColorEditFlags.NoInputs))
        {
            settings.Color = color;
            _configuration.Save();
        }

        if (settings.Color == null)
            return;

        ImGui.SameLine();
        if (AlbumUi.Button("Color of the style", FontAwesomeIcon.Undo, "Go back to the colors that belong to the effect."))
        {
            settings.Color = null;
            _configuration.Save();
        }
    }

    private static readonly (NotificationLevel Level, string Name, string Explanation)[] NotificationChoices =
    [
        (NotificationLevel.All, "Show all of them", "Dellow says what it did and what went wrong."),
        (NotificationLevel.ProblemsOnly, "Only problems", "Only warnings and errors."),
        (NotificationLevel.None, "Turn them off", "No notifications of Dellow at all, also none for errors. They are still written to the log of Dalamud.")
    ];

    /// <summary> The little messages in the corner of the screen. </summary>
    private void DrawNotificationSetting()
    {
        foreach (var (level, name, explanation) in NotificationChoices)
        {
            if (ImGui.RadioButton(name, _configuration.Notifications == level))
            {
                _configuration.Notifications = level;
                _configuration.Save();
            }

            Im.Tooltip.OnHover(explanation);
        }
    }

    private void DrawCaptureTab()
    {
        var saveOwnLooks = _configuration.SaveOwnLooks;
        if (Im.Checkbox("Save what I wear by itself", ref saveOwnLooks))
        {
            _configuration.SaveOwnLooks = saveOwnLooks;
            _configuration.Save();
        }

        Im.Tooltip.OnHover(
            "When your own character has worn something new for a minute, Dellow adds it to your look as a new version.\n"
            + "What you wore before is not saved twice. Changes to mods alone are not noticed, so save those yourself.\n"
            + "Looks that you put on with Dellow are left out, and it waits until a fight is over.");

        ImGui.Spacing();
        DrawPictureSettings();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        using (var grey = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            Im.TextWrapped(
                "By default Dellow reads appearance data from Mare forks when available. Enable the fallback only if that fails.");
        }

        ImGui.Spacing();

        var useLiveSnapshotData = _configuration.UseLiveSnapshotData;
        if (Im.Checkbox("Use Penumbra / Customize+ / Glamourer (fallback)", ref useLiveSnapshotData))
        {
            _configuration.UseLiveSnapshotData = useLiveSnapshotData;
            _configuration.Save();
        }

        Im.Tooltip.OnHover(
            "Fallback for unsupported forks. Mare reflection is usually more complete when a supported fork is available.");

        using (Im.Indent())
        {
            using (var d = ImRaii.Disabled(!useLiveSnapshotData))
            {
                var useIpcResourcePaths = _configuration.UsePenumbraIpcResourcePaths;
                if (Im.Checkbox("Use Penumbra IPC for resource paths", ref useIpcResourcePaths))
                {
                    _configuration.UsePenumbraIpcResourcePaths = useIpcResourcePaths;
                    _configuration.Save();
                }

                Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                    "IPC only includes currently loaded/on-screen files (not the full collection). Use if reflection fails.");

                var includeTempActors = _configuration.IncludeVisibleTempCollectionActors;
                if (Im.Checkbox("List actors with temporary Penumbra collections", ref includeTempActors))
                {
                    _configuration.IncludeVisibleTempCollectionActors = includeTempActors;
                    _configuration.Save();
                }

                Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                    "Adds players that currently have a temporary Penumbra collection to the actor list.");
            }
        }
    }

    private void DrawPictureSettings()
    {
        var takePicture = _configuration.TakePictureWhenSaving;
        var hasNone = !takePicture;
        if (Im.Checkbox("Save my looks without pictures", ref hasNone))
        {
            takePicture = !hasNone;
            // Friends had the same setting before, and stay as they are.
            _configuration.TakePictureOfFriends = _configuration.TakesPicturesOfFriends();
            _configuration.TakePictureWhenSaving = takePicture;
            _configuration.Save();
            if (!takePicture)
                _dellow.SyncedLookPhotographer.StopAutomatic(true);
        }

        Im.Tooltip.OnHover(
            "New looks in the album get no picture, and none later either. You can still add one yourself.\n"
            + "Pictures that are there already stay.\n"
            + "Otherwise, Dellow takes the photo of a new look in 3D, in the background. Nothing is taken from your screen, and\n"
            + "the character can leave or change in the meantime. The settings of the Friends page say where the camera is.");

        using (var d = ImRaii.Disabled(!takePicture))
        {
            var replacePicture = _configuration.ReplacePictureWhenSaving;
            if (Im.Checkbox("Replace existing pictures", ref replacePicture))
            {
                _configuration.ReplacePictureWhenSaving = replacePicture;
                _configuration.Save();
            }

            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                "Takes a new picture on every update, also when you chose the current picture yourself.");

            var photo = _configuration.Photo;
            var addsSides = photo.AddsSidesToAlbum;
            if (Im.Checkbox("Show looks in the album from all sides", ref addsSides))
            {
                photo.AddsSidesToAlbum = addsSides;
                _configuration.Save();
            }

            Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled,
                "When you open a look in the album, Dellow takes photos from all sides of it in 3D, in the background.\n"
                + "Your own picture stays the first one. Scroll or drag on it to see the others.\n"
                + "Looks without a picture get one, and so do versions when you point at them. Remove a picture to have none.\n"
                + "The settings of the Friends page say where the camera is and how many there are.");
        }

        MainWindow.DrawFriendPhotoSwitch(_dellow);
        MainWindow.DrawGameGraphicsSwitch(_configuration);
        DrawAlbumPhotosButton();
    }

    /// <summary> Everyone would have to open each look otherwise. </summary>
    private void DrawAlbumPhotosButton()
    {
        var photographer = _dellow.SyncedLookPhotographer;
        if (photographer.WaitingAlbumCount is var waiting and > 0)
        {
            if (AlbumUi.Button($"Stop ({waiting} left)###AlbumPhotos", FontAwesomeIcon.Times, "The new photos so far stay."))
                photographer.StopAlbum();
            return;
        }

        if (!AlbumUi.Button("Take the photos of my whole album now###AlbumPhotos", FontAwesomeIcon.Camera,
                "Takes them for all looks that do not have them yet, in the background. Your own pictures stay."))
            return;

        foreach (var look in _dellow.MainWindow.GetLookPaths())
            photographer.AddOfAlbum(look, isOneOfMany: true);
    }

    private void DrawIntegrationsTab()
    {
        using var table = ImRaii.Table("DellowPluginStatuses", 2,
            ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.PadOuterX);
        if (!table)
            return;

        ImGui.TableNextColumn();
        DrawStatusGroup("Required plugins", _ipcManager.GetPluginStatus(), isMare: false);

        ImGui.TableNextColumn();
        DrawStatusGroup("Mare forks", _ipcManager.GetMarePluginStatus(), isMare: true);
    }

    private void DrawStatusGroup(string title, IReadOnlyDictionary<string, bool> statuses, bool isMare)
    {
        using (var grey = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.Text(title);

        ImGui.Spacing();

        foreach (var (pluginName, isAvailable) in statuses)
        {
            var displayName = FormatPluginName(pluginName);
            Vector4? textColor = null;
            if (isMare && MareForkColors.TryGetByPluginName(pluginName, out var forkColor))
            {
                textColor = new Vector4(
                    forkColor.X,
                    forkColor.Y,
                    forkColor.Z,
                    isAvailable ? forkColor.W : 0.4f);
            }

            DrawPluginStatusRow(displayName, isAvailable, textColor);
        }
    }

    private static string FormatPluginName(string pluginName)
        => pluginName switch
        {
            "CustomizePlus" => "Customize+",
            "LightlessSync" => "Lightless Sync",
            "Snowcloak" => "Snowcloak",
            "MareSempiterne" => "Player Sync",
            "LaciSynchroni" => "Laci Synchroni",
            _ => pluginName
        };

    private static void DrawPluginStatusRow(string displayName, bool isAvailable, Vector4? textColor = null)
    {
        var icon = isAvailable ? FontAwesomeIcon.Check : FontAwesomeIcon.Times;
        var iconColor = isAvailable ? ImGuiColors.HealerGreen : ImGuiColors.DalamudRed;

        UiHelpers.DrawStatusIcon(icon, iconColor);
        ImGui.SameLine();

        var fallbackColor = ImGui.ColorConvertU32ToFloat4(
            ImGui.GetColorU32(isAvailable ? ImGuiCol.Text : ImGuiCol.TextDisabled));
        using var textColorScope = ImRaii.PushColor(ImGuiCol.Text, textColor ?? fallbackColor);
        ImGui.AlignTextToFramePadding();
        Im.Text(displayName);
    }

    private static void DrawInlineWarning(string text)
    {
        UiHelpers.DrawStatusIcon(FontAwesomeIcon.ExclamationTriangle, ImGuiColors.DalamudYellow);
        ImGui.SameLine();
        using (var textColor = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
        {
            ImGui.AlignTextToFramePadding();
            Im.TextWrapped(text);
        }
    }
}
