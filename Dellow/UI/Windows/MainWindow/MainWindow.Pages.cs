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
        AlbumUi.DrawBook(size, () => viewer.DrawSettingsPage(() => DrawLookCombo("Look in 3D", "##ViewerLook")),
            viewer.DrawPicturePage);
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

    private static void DrawOwnWindowNote(string name, DellowWindow window)
    {
        AlbumUi.DrawMessage($"{name} is open in its own window.");
        if (AlbumUi.Button("Show it here", FontAwesomeIcon.BookOpen))
            window.IsOpen = false;
    }

    private void DrawModPackPage()
    {
        DrawLookCombo("Export as a mod", "##ModPackLook");
        ImGui.Spacing();
        DrawPmpExportTab();
    }

    private void DrawCharacterExportPage()
    {
        DellowTheme.DrawTitle("Export as a character");
        DrawCharacterExportTab();
    }
}
