using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

/// <summary> Each friend has one photo on the Friends page, which goes through all of their looks. </summary>
public partial class MainWindow
{
    private const float FriendStripPhotoSize = 58f;

    // What was picked with the arrows, as long as the friend has no newer look.
    private readonly Dictionary<string, (string Folder, string Newest)> _friendCovers = new(StringComparer.OrdinalIgnoreCase);

    private (SyncedLookEntry[] Looks, bool IsSeparate, SyncedLookEntry[][] Slots) _friendSlots = ([], false, []);

    /// <summary> The looks that share a photo, with the last one first. </summary>
    private SyncedLookEntry[][] GetFriendSlots(SyncedLookEntry[] looks)
    {
        var isSeparate = _dellow.Configuration.SeparatesFriendLooks;
        if (_friendSlots.Looks == looks && _friendSlots.IsSeparate == isSeparate)
            return _friendSlots.Slots;

        var slots = isSeparate
            ? Array.ConvertAll(looks, look => new[] { look })
            : looks.GroupBy(look => look.FullName, StringComparer.OrdinalIgnoreCase).Select(group => group.ToArray()).ToArray();
        _friendSlots = (looks, isSeparate, slots);
        return slots;
    }

    /// <summary> The one of these looks whose photo is shown: the open one, the one that was picked last, or the last one that was worn. </summary>
    private int GetFriendCover(SyncedLookEntry[] looks)
    {
        var open = Array.FindIndex(looks, look => look.Folder == _friendLookFolder);
        if (open >= 0 || looks.Length == 1)
            return Math.Max(open, 0);

        return _friendCovers.TryGetValue(looks[0].FullName, out var cover) && cover.Newest == looks[0].Folder
            ? Math.Max(Array.FindIndex(looks, look => look.Folder == cover.Folder), 0)
            : 0;
    }

    private void DrawFriendSlot(SyncedLookEntry[][] slots, int index, Vector2 size)
    {
        var looks = slots[index];
        var cover = GetFriendCover(looks);
        var look = looks[cover];
        var person = look.FullName.Split('@')[0];
        var ownName = GetOwnName(look);
        var isSeparate = _dellow.Configuration.SeparatesFriendLooks;
        var note = GetFilesNote(GetFriendFiles(look), look)
                   ?? (ownName == null ? GetFriendLookName(look) : isSeparate ? person : ownName);
        // The photo has to stay the same one for the mouse while its look changes.
        var isClicked = AlbumUi.Photo(isSeparate ? look.Folder : look.FullName, isSeparate ? ownName ?? person : person,
            _previewCache.GetTurning(look.Folder), size,
            _chosenFriendLooks.Count > 0 ? Array.Exists(looks, other => _chosenFriendLooks.Contains(other.Folder)) : look.Folder == _friendLookFolder,
            IsFavorite(look), note);
        var isHovered = ImGui.IsItemHovered();
        var step = looks.Length > 1 ? AlbumUi.DrawPhotoSwitch(cover, looks.Length, note.Length > 0) : 0;
        if (step != 0)
        {
            if (isClicked)
                SwitchFriendLook(looks, (cover + step + looks.Length) % looks.Length);
            return;
        }

        if (isClicked)
        {
            _friendCovers[look.FullName] = (look.Folder, looks[0].Folder);
            ClickFriendPhoto(Array.ConvertAll(slots, slot => slot[GetFriendCover(slot)]), index);
        }

        _previewCache.TurnWhileHovered(look.Folder);
        // Like in the album. The first click has selected it already.
        if (isHovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && !ImGui.GetIO().KeyCtrl && !ImGui.GetIO().KeyShift
            && _friendLookFolder == look.Folder)
        {
            if ((GetFriendLookProblem(look) ?? GetTryOnProblem()) is { } problem)
                Notify.Info(problem);
            else
                TryOnFriendLook(look);
        }
    }

    /// <param name="looks"> The looks of one friend. </param>
    private void SwitchFriendLook(SyncedLookEntry[] looks, int index)
    {
        var look = looks[index];
        _friendCovers[look.FullName] = (look.Folder, looks[0].Folder);
        // While several are chosen, only the photo changes.
        if (_chosenFriendLooks.Count > 0)
        {
            if (Array.Exists(looks, other => other.Folder == _friendLookFolder))
                _friendLookFolder = null;
            return;
        }

        _chosenFriendLooks.Open(look.Folder);
        _friendLookFolder = look.Folder;
        _showsFriendSettings = false;
    }

    private SyncedLookEntry[] GetLooksOfFriend(string fullName)
        => _dellow.SyncedLooks.Entries.Where(look => string.Equals(look.FullName, fullName, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary> A row of small photos on the right page, to switch between all looks of the friend. </summary>
    private void DrawOtherLooksOfFriend(SyncedLookEntry look)
    {
        var looks = GetLooksOfFriend(look.FullName);
        if (looks.Length < 2)
            return;

        using var id = ImRaii.PushId("OtherLooks");
        var scale = ImGuiHelpers.GlobalScale;
        var spacing = 6f * scale;
        var size = FriendStripPhotoSize * scale;
        var arrow = ImGui.GetFrameHeight();
        var current = Array.FindIndex(looks, other => other.Folder == look.Folder);

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled($"Look {current + 1} of {looks.Length}");
        ImGui.SameLine();
        if (AlbumUi.Button("Choose all", FontAwesomeIcon.CheckDouble, "Chooses all looks of this friend, to add them to your album, give them hearts or forget them together."))
            _friendLookFolder = _chosenFriendLooks.Choose(looks.Select(other => other.Folder)) ?? _friendLookFolder;

        var start = ImGui.GetCursorPos();
        var width = ImGui.GetContentRegionAvail().X;
        var fitting = Math.Max(1, (int)((width - (arrow + spacing) * 2f + spacing) / (size + spacing)));
        // The row only moves on when the open look leaves it, so that the photos stay below the mouse.
        var first = current / fitting * fitting;
        ImGui.SetCursorPos(start + new Vector2(0f, (size - arrow) / 2f));
        if (AlbumUi.IconButton(FontAwesomeIcon.ChevronLeft, "Previous look"))
            SwitchFriendLook(looks, (current - 1 + looks.Length) % looks.Length);
        for (var i = first; i < Math.Min(looks.Length, first + fitting); ++i)
        {
            ImGui.SetCursorPos(start + new Vector2(arrow + spacing + (i - first) * (size + spacing), 0f));
            DrawFriendStripPhoto(looks, i, new Vector2(size), i == current);
        }

        ImGui.SetCursorPos(start + new Vector2(width - arrow, (size - arrow) / 2f));
        if (AlbumUi.IconButton(FontAwesomeIcon.ChevronRight, "Next look"))
            SwitchFriendLook(looks, (current + 1) % looks.Length);
        ImGui.SetCursorPos(start + new Vector2(0f, size + spacing));
        ImGui.Dummy(Vector2.Zero);
    }

    private void DrawFriendStripPhoto(SyncedLookEntry[] looks, int index, Vector2 size, bool isOpen)
    {
        var look = looks[index];
        var topLeft = ImGui.GetCursorScreenPos();
        if (ImGui.InvisibleButton(look.Folder, size))
        {
            var io = ImGui.GetIO();
            if (io.KeyCtrl || io.KeyShift)
                ClickFriendPhoto(looks, index);
            else
                SwitchFriendLook(looks, index);
        }

        var isHovered = ImGui.IsItemHovered();
        AlbumUi.DrawPicture(_previewCache.Get(look.Folder), topLeft, size);
        if (isOpen || isHovered)
            ImGui.GetWindowDrawList().AddRect(topLeft, topLeft + size, ImGui.GetColorU32(isOpen ? DellowTheme.Accent : DellowTheme.MutedText),
                6f * ImGuiHelpers.GlobalScale, ImDrawFlags.None, 2f * ImGuiHelpers.GlobalScale);
        if (!isHovered)
            return;

        var lines = new[] { GetOwnName(look), GetFriendLookName(look), GetFilesNote(GetFriendFiles(look), look), IsFavorite(look) ? "Has a heart" : null };
        Im.Tooltip.OnHover(string.Join('\n', lines.OfType<string>().Where(line => line.Length > 0).Distinct()));
    }

    /// <summary> Shows only this friend on the left page, and the last look on the right one. </summary>
    private void ShowLooksOfFriend(string fullName)
    {
        _page = AlbumPage.Friends;
        _friendFilter = fullName;
        _friendPhotoPage = 0;
        _showsOnlyFriendFavorites = false;
        _showsFriendSettings = false;
        _chosenFriendLooks.Clear();
        _friendLookFolder = GetLooksOfFriend(fullName).FirstOrDefault()?.Folder ?? _friendLookFolder;
    }
}
