using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Structs;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private enum AlbumPage
    {
        Album,
        Mix,
        Race,
        Viewer,
        Scenes,
        Friends,
        Weather,
        Export
    }

    private const float PeoplePanelWidth = 210f;

    private static readonly (AlbumPage Page, FontAwesomeIcon Icon, string Name, string Tooltip)[] Pages =
    [
        (AlbumPage.Album, FontAwesomeIcon.BookOpen, "Album", "All your saved looks"),
        (AlbumPage.Mix, FontAwesomeIcon.Tshirt, "Mix", "Make a new look from pieces of all your looks"),
        (AlbumPage.Race, FontAwesomeIcon.PeopleArrows, "Race", "Make a look fit another race"),
        (AlbumPage.Viewer, FontAwesomeIcon.Cube, "3D", "Look at a look from all sides without wearing it"),
        (AlbumPage.Scenes, FontAwesomeIcon.Users, "Scenes", "Load the looks of a whole group in GPose with one click"),
        (AlbumPage.Friends, FontAwesomeIcon.UserFriends, "Friends", "What your synced friends wore, and which files belong to it"),
        (AlbumPage.Weather, FontAwesomeIcon.CloudSun, "Weather", "Change the weather and the time of day that you see in the game"),
        (AlbumPage.Export, FontAwesomeIcon.BoxOpen, "Export", "Make a file of a look")
    ];

    private AlbumPage _page = AlbumPage.Album;
    private bool _wasInGpose;

    /// <summary> Shows a look that may not be in the album yet in 3D. </summary>
    internal void ShowViewerPage()
    {
        _page = AlbumPage.Viewer;
        IsOpen = true;
    }

    internal void ShowAlbumPage()
        => _page = AlbumPage.Album;

    private void DrawNavigation()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var height = 34f * scale;
        var padding = 4f * scale;
        var hasNames = ImGui.GetContentRegionAvail().X
                       > Pages.Sum(page => AlbumUi.GetButtonWidth(page.Name, page.Icon) + padding) + padding;

        // The bar behind the buttons is as wide as they are, which is only known after they are drawn.
        var start = ImGui.GetCursorPos();
        var topLeft = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var widths = Pages.Select(page => hasNames ? AlbumUi.GetButtonWidth(page.Name, page.Icon) : height * 1.2f).ToArray();
        var barSize = new Vector2(widths.Sum() + padding * (Pages.Length + 1), height + padding * 2f);
        drawList.AddRectFilled(topLeft, topLeft + barSize, ImGui.GetColorU32(DellowTheme.Panel), barSize.Y / 2f);

        ImGui.SetCursorPos(start + new Vector2(padding));
        foreach (var (index, page) in Pages.Index())
        {
            if (index > 0)
                ImGui.SameLine(0f, padding);
            if (AlbumUi.Button(hasNames ? page.Name : $"##{page.Name}", page.Icon, hasNames ? page.Tooltip : $"{page.Name}: {page.Tooltip}",
                    new Vector2(widths[index], height), page.Page == _page ? AlbumButton.Primary : AlbumButton.Plain))
                _page = page.Page;
        }

        ImGui.SetCursorPos(start + new Vector2(0f, barSize.Y + ImGui.GetStyle().ItemSpacing.Y * 1.5f));
    }

    /// <summary> Always there, so that saving someone takes two clicks from every page. </summary>
    private void DrawPeoplePanel()
    {
        DellowTheme.DrawTitle("People nearby");
        DrawPlayerSelector();
    }

    /// <summary> Most of the time, this is about the own character. In GPose, that is another actor. </summary>
    private void SelectOwnActorIfNeeded()
    {
        var inGpose = PluginUtil.IsInGpose();
        if (inGpose != _wasInGpose)
        {
            _wasInGpose = inGpose;
            ClearSelectedActorState();
        }

        if (TryGetSelectedActor(out _))
            return;

        var ownAddress = inGpose
            ? Svc.Objects[ObjectIndex.GPosePlayer.Index]?.Address
            : ECommons.GameHelpers.Player.Object?.Address;
        if (ownAddress is not { } address || address == nint.Zero)
            return;

        foreach (var row in _cachedActorRows)
        {
            if (row.Actor.Address != address)
                continue;

            SelectActor(row.Actor.ObjectIndex, address);
            UpdateSelectedActorStateIfNeeded(true);
            return;
        }
    }

    private string GetWearingText()
    {
        if (!TryGetSelectedActor(out var actor)
            || _activeSnapshotManager.GetSnapshotForCharacter(actor) is not { } active
            || (active.GlamourerSnapshotPath ?? active.CustomizeSnapshotPath) is not { } path)
            return string.Empty;

        return $"{GetActorDisplayName(actor)} is wearing {Path.GetFileName(path)}";
    }

    /// <summary> Lets the person switch to another look without going back to the album. </summary>
    private void DrawLookCombo(string title, string id)
    {
        DellowTheme.DrawTitle(title);
        _snapshotCombo.Draw(id, _selectedSnapshot?.Name ?? "Choose a look...", ImGui.GetContentRegionAvail().X);
    }

    private void DrawMixPages(Vector2 size)
    {
        var viewer = _dellow.ModelViewerWindow;
        if (viewer.IsOpen)
        {
            AlbumUi.DrawSinglePage(size, () => DrawOwnWindowNote("The 3D viewer", viewer));
            return;
        }

        viewer.PrepareMixPages(_selectedSnapshot);
        AlbumUi.DrawBook(size, () =>
        {
            viewer.DrawMixPage(DrawMixButton);
        }, viewer.DrawMixResultPage);
    }

    private void DrawViewerPages(Vector2 size)
    {
        var viewer = _dellow.ModelViewerWindow;
        if (viewer.IsOpen)
        {
            AlbumUi.DrawSinglePage(size, () => DrawOwnWindowNote("The 3D viewer", viewer));
            return;
        }

        viewer.PrepareViewerPages();
        AlbumUi.DrawBook(size, () => viewer.DrawSettingsPage(() => DrawViewerHeader(viewer)),
            viewer.DrawPicturePage);
    }

    /// <summary> The look of the 3D page, with what is done most often to one look after the other. </summary>
    private void DrawViewerHeader(ModelViewerWindow viewer)
    {
        DellowTheme.DrawTitle("Look in 3D");
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight() * 5f - spacing * 4f);
        // Everything here belongs to the look of the album, and somebody else can be shown instead.
        var look = viewer.IsShowingSomebodyElse ? null : _selectedSnapshot;
        // The heart and the note are for the album.
        var albumLook = _friendExport == null ? look : null;
        var noLook = look == null ? "Choose a look first" : "Add this look to your album first";
        var isFavorite = albumLook != null && IsFavorite(albumLook.Name);
        using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.Accent, isFavorite))
            if (AlbumUi.IconButton(FontAwesomeIcon.Heart, albumLook == null ? noLook : isFavorite ? "Remove from your favorites" : "Add to your favorites",
                    disabled: albumLook == null))
                SetFavorite(albumLook!.Name, !isFavorite);

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.StickyNote, albumLook == null ? noLook : albumLook.Note.Length == 0 ? "Add a note or #tags" : $"{albumLook.Note}\nClick to change this note.",
                disabled: albumLook == null))
            _openNotePopup = true;

        ImGui.SameLine();
        var version = viewer.ChosenVersion;
        var problem = look == null ? noLook : GetWearProblem();
        if (AlbumUi.IconButton(FontAwesomeIcon.Download, problem ?? $"Put {(version == null ? "this look" : "this version")} on {GetSelectedActorName()}."
                    + (viewer.HasUnsavedChanges ? "\nYour changes here are not on it until you save them." : string.Empty), disabled: problem != null))
            LoadLookOntoSelectedActor(version, SnapshotLoadComponents.All, SnapshotLookPart.All);

        ImGui.SameLine();
        DrawViewerNeighbor(viewer, FontAwesomeIcon.ArrowLeft, "Previous look of the album", false);
        ImGui.SameLine();
        DrawViewerNeighbor(viewer, FontAwesomeIcon.ArrowRight, "Next look of the album", true);

        if (albumLook != null)
            DrawNotePopup(albumLook);
        _snapshotCombo.Draw("##ViewerLook", _selectedSnapshot?.Name ?? "Choose a look...", ImGui.GetContentRegionAvail().X);
    }

    private void DrawViewerNeighbor(ModelViewerWindow viewer, FontAwesomeIcon icon, string tooltip, bool isForward)
    {
        // One click too much would throw them away.
        var problem = viewer.IsBusy ? "Dellow is still working on this look" : viewer.HasUnsavedChanges ? "Save or undo your changes first" : _snapshotList.Length == 0 ? "Your album is empty" : null;
        if (!AlbumUi.IconButton(icon, problem ?? $"{tooltip}\nOnly those that the search, heart and tag of the album show.", disabled: problem != null))
            return;

        var filter = _albumFilter.Trim();
        var looks = Array.FindAll(_snapshotList, item => IsShownInAlbum(item, filter));
        if (LookNames.GetNeighbor(Array.ConvertAll(looks, item => item.Value.Name), _selectedSnapshot?.Name, isForward) is not { } name)
        {
            Notify.Info("The album shows no other look right now.");
            return;
        }

        SelectAlbumLook(Array.Find(looks, item => item.Value.Name == name)!);
        // The photo of it is not on the page that the album was on.
        _albumShownPath = null;
    }

    private void DrawScenesPage()
    {
        var scenes = _dellow.SceneWindow;
        if (scenes.IsOpen)
        {
            DrawOwnWindowNote("The list of scenes", scenes);
            return;
        }

        DellowTheme.DrawTitle("Group scenes");
        ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight());
        if (AlbumUi.IconButton(FontAwesomeIcon.ExternalLinkAlt, "Open in its own window, to keep it next to the game"))
            scenes.IsOpen = true;
        ImGui.Spacing();
        scenes.Draw();
    }

    private void DrawWeatherPage()
    {
        var weather = _dellow.WeatherWindow;
        if (weather.IsOpen)
        {
            DrawOwnWindowNote("The weather", weather);
            return;
        }

        weather.Draw(() =>
        {
            ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.GetFrameHeight());
            if (AlbumUi.IconButton(FontAwesomeIcon.ExternalLinkAlt, "Open in its own window, to keep it next to the game"))
                weather.IsOpen = true;
        });
    }

    private static void DrawOwnWindowNote(string name, DellowWindow window)
    {
        AlbumUi.DrawMessage($"{name} is open in its own window.");
        if (AlbumUi.Button("Show it here", FontAwesomeIcon.BookOpen))
            window.IsOpen = false;
    }

    private void DrawModPackPage()
    {
        DrawLookCombo("Export as a mod", "##ModPackLook");
        DrawFriendExportNote();
        ImGui.Spacing();
        DrawPmpExportTab();
    }

    private void DrawCharacterExportPage()
    {
        DellowTheme.DrawTitle("Export as a character");
        DrawCharacterExportTab();
    }
}
