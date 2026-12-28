using Dalamud.Interface.Textures.TextureWraps;
using Dellow.Common;
using Luna;

namespace Dellow.UI;

/// <summary> The window for one question for files or a folder. </summary>
internal sealed class FileDialogWindow : IDisposable
{
    private const string ReplacePopupId = "Replace the file?";
    private const string NewFolderPopupId = "New folder";
    private const float PlacesWidth = 170f;
    private const int MostRememberedFolders = 50;

    private readonly Dellow _dellow;
    private readonly FileDialogOptions _options;
    private readonly Action<bool, List<string>> _onClosed;
    private readonly FileThumbnails _thumbnails = new();
    private readonly Task<Place[]> _places = Task.Run(FindPlaces);
    private readonly List<string> _visited = [];
    private readonly HashSet<string> _chosen = new(StringComparer.OrdinalIgnoreCase);

    private Task<FolderContent>? _loading;
    private FolderContent? _content;
    private FolderEntry[] _shown = [];
    private FileDialogFilter? _filter;
    private string _path = string.Empty;
    private string _search = string.Empty;
    private string _name;
    private string _newFolderName = string.Empty;
    private string? _problem;
    private string? _replacedFile;
    /// <summary> The entry that is chosen as soon as the folder is there. </summary>
    private string? _nextChosen;
    private int _anchor = -1;
    private bool _isNew = true;
    private bool _startsAtTop;
    private bool _isOpen = true;

    private readonly record struct Place(string Name, string Path, FontAwesomeIcon Icon);

    public FileDialogWindow(Dellow dellow, FileDialogOptions options, Action<bool, List<string>> onClosed)
    {
        (_dellow, _options, _onClosed, _name) = (dellow, options, onClosed, options.Name);
        _filter = options.Filters.FirstOrDefault(filter => options.Extension.Length > 0 && filter.Extensions.Contains(options.Extension))
                  ?? options.Filters.FirstOrDefault();
        List<string?> folders =
        [
            options.Folder,
            Preferences.LastFolders.GetValueOrDefault(options.Key),
            Environment.GetFolderPath(options.ShowsPictures ? Environment.SpecialFolder.MyPictures : Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.GetPathRoot(Environment.SystemDirectory)
        ];
        Load([.. folders.Where(folder => !string.IsNullOrEmpty(folder)).Select(folder => folder!)]);
    }

    public bool IsClosed { get; private set; }

    private FileDialogPreferences Preferences
        => _dellow.Configuration.FileDialogs;

    public void Cancel()
        => Close([]);

    public void Dispose()
        => _thumbnails.Dispose();

    private void Close(List<string> paths)
    {
        if (IsClosed)
            return;

        IsClosed = true;
        if (paths.Count > 0 && _content is { } content)
        {
            // The ones of files that nobody opens anymore should not add up forever.
            if (Preferences.LastFolders.Count >= MostRememberedFolders)
                Preferences.LastFolders.Clear();
            Preferences.LastFolders[_options.Key] = _options.Kind == FileDialogKind.Folder ? paths[0] : content.Folder;
            _dellow.Configuration.Save();
        }

        _dellow.QueueAction(() => _onClosed(paths.Count > 0, paths));
    }

    private static Place[] FindPlaces()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        List<Place> places =
        [
            new("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), FontAwesomeIcon.Desktop),
            new("Downloads", Path.Combine(user, "Downloads"), FontAwesomeIcon.Download),
            new("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), FontAwesomeIcon.Image),
            new("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), FontAwesomeIcon.FileAlt)
        ];
        places.RemoveAll(place => !Directory.Exists(place.Path));
        // Whether a drive is ready is not asked here, because that can take long for one in a network.
        places.AddRange(Environment.GetLogicalDrives().Select(drive => new Place(drive.TrimEnd('\\'), drive, FontAwesomeIcon.Hdd)));
        return [.. places];
    }

    private void Open(string folder, string? chosen = null)
    {
        if (_content is { Error: null } content && content.Folder != folder)
            _visited.Add(content.Folder);
        _nextChosen = chosen;
        Load([folder]);
    }

    private void Load(IReadOnlyList<string> folders)
        => _loading = Task.Run(() => FolderContent.Read(folders, _options.Kind != FileDialogKind.Folder));

    private void Refresh()
    {
        if (_content is { } content && _loading == null)
            Load([content.Folder]);
    }

    /// <summary> Shows the folder that was read, if there is a new one. </summary>
    private void Update()
    {
        if (_loading is not { IsCompleted: true } loading)
            return;

        _loading = null;
        var previous = _content?.Folder;
        _content = loading.IsCompletedSuccessfully ? loading.Result
            : new FolderContent(previous ?? string.Empty, [], loading.Exception?.InnerException?.Message ?? "The folder could not be read.");
        _path = _content.Folder;
        if (_content.Folder != previous)
        {
            _search = string.Empty;
            _chosen.Clear();
            _anchor = -1;
            _startsAtTop = true;
        }
        else
        {
            _chosen.IntersectWith(_content.Entries.Select(entry => entry.Path));
        }

        if (_nextChosen is { } next && _content.Entries.FirstOrDefault(entry => string.Equals(entry.Path, next, StringComparison.OrdinalIgnoreCase)) is { } found)
            _chosen.Add(found.Path);
        _nextChosen = null;
        Filter();
    }

    private void Filter()
    {
        var entries = _content?.Entries ?? [];
        var words = _search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = entries.Where(entry => (entry.IsFolder || _filter == null || _filter.Extensions.Contains(entry.Extension))
                                           && words.All(word => entry.Name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        if (Preferences.ShowsNewestFirst)
            shown = shown.OrderByDescending(entry => entry.IsFolder).ThenByDescending(entry => entry.ChangedUtc);
        _shown = [.. shown];
        // What cannot be seen should not be opened.
        _chosen.IntersectWith(_shown.Select(entry => entry.Path));
        _anchor = -1;
    }

    public void Draw()
    {
        Update();
        var scale = ImGuiHelpers.GlobalScale;
        var screen = ImGui.GetMainViewport();
        ImGui.SetNextWindowSize(new Vector2(900f, 600f) * scale, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new Vector2(560f, 340f) * scale, new Vector2(float.MaxValue));
        ImGui.SetNextWindowPos(screen.Pos + screen.Size / 2f, ImGuiCond.FirstUseEver, new Vector2(0.5f));
        if (_isNew)
            ImGui.SetNextWindowFocus();
        _isNew = false;
        // All of them share their place and size.
        var isVisible = ImGui.Begin($"{_options.Title}###DellowFiles", ref _isOpen, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        try
        {
            if (isVisible)
                DrawContent();
        }
        finally
        {
            ImGui.End();
        }

        if (!_isOpen)
            Cancel();
    }

    private void DrawContent()
    {
        // The popups have to be asked for the keys first.
        var hasPopup = ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel);
        // Enter and Escape end typing first, and should not also close the window.
        var wasTyping = ImGui.IsAnyItemActive();
        DrawPath();
        var footer = ImGui.GetFrameHeightWithSpacing() * (_options.Kind == FileDialogKind.Save ? 2f : 1f) + ImGui.GetStyle().ItemSpacing.Y;
        var height = Math.Max(60f, ImGui.GetContentRegionAvail().Y - footer);
        using (var places = ImRaii.Child("##Places", new Vector2(PlacesWidth * ImGuiHelpers.GlobalScale, height)))
            if (places)
                DrawPlaces();
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.ChildBg, DellowTheme.Panel))
        using (var files = ImRaii.Child("##Files", new Vector2(0f, height), true))
            if (files)
                DrawFiles();
        ImGui.Spacing();
        DrawFooter();
        DrawReplacePopup();
        DrawNewFolderPopup();
        if (!hasPopup && !wasTyping && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && !ImGui.IsAnyItemActive())
            HandleKeys();
    }

    private void HandleKeys()
    {
        if (ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            Cancel();
        else if (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false))
            Confirm();
        else if (ImGui.IsKeyPressed(ImGuiKey.Backspace, false))
            GoUp();
        else if (ImGui.IsKeyPressed(ImGuiKey.F5, false))
            Refresh();
        else if (_options.IsMultiple && ImGui.GetIO().KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.A, false))
            _chosen.UnionWith(_shown.Where(entry => !entry.IsFolder).Select(entry => entry.Path));
    }

    private void GoUp()
    {
        if (_content is { } content && Path.GetDirectoryName(content.Folder.TrimEnd('\\')) is { Length: > 0 } parent)
            Open(parent, content.Folder);
    }

    private void DrawPath()
    {
        if (AlbumUi.IconButton(FontAwesomeIcon.ArrowLeft, "Back", disabled: _visited.Count == 0))
        {
            var folder = _visited[^1];
            _visited.RemoveAt(_visited.Count - 1);
            Load([folder]);
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.ArrowUp, "Up (Backspace)", disabled: _content is not { } content || Path.GetDirectoryName(content.Folder.TrimEnd('\\')) is not { Length: > 0 }))
            GoUp();
        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.Sync, "Look again (F5)"))
            Refresh();
        ImGui.SameLine();
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var buttons = ImGui.GetFrameHeight() * 2f + spacing * 2f;
        var searchWidth = MathF.Min(200f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.3f);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - searchWidth - spacing - buttons);
        if (ImGui.InputText("##Path", ref _path, 1024, ImGuiInputTextFlags.EnterReturnsTrue))
            OpenPath(_path);
        Im.Tooltip.OnHover("You can also paste a path here and press Enter.");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(searchWidth);
        if (ImGui.InputTextWithHint("##Search", "Search here...", ref _search, 100))
            Filter();
        ImGui.SameLine();
        if (AlbumUi.IconButton(Preferences.ShowsNewestFirst ? FontAwesomeIcon.Clock : FontAwesomeIcon.SortAlphaDown,
                Preferences.ShowsNewestFirst ? "The newest are first. Click to sort by name." : "Sorted by name. Click for the newest first."))
        {
            Preferences.ShowsNewestFirst = !Preferences.ShowsNewestFirst;
            _dellow.Configuration.Save();
            Filter();
        }

        ImGui.SameLine();
        if (AlbumUi.IconButton(FontAwesomeIcon.FolderPlus, "New folder", disabled: _content is not { Error: null }))
        {
            (_newFolderName, _problem) = (string.Empty, null);
            ImGui.OpenPopup(NewFolderPopupId);
        }
    }

    /// <summary> Opens the folder, or the folder of the file, that someone typed. </summary>
    private void OpenPath(string text)
    {
        var path = text.Trim().Trim('"');
        if (path.Length == 0)
            return;

        // "C:" alone would be the folder that the game works in.
        if (path.EndsWith(':'))
            path += '\\';
        if (_content is { Error: null } content)
            _visited.Add(content.Folder);
        _nextChosen = path;
        var hasFiles = _options.Kind != FileDialogKind.Folder;
        _loading = Task.Run(() => FolderContent.Read([File.Exists(path) ? Path.GetDirectoryName(path)! : path], hasFiles));
    }

    private void DrawPlaces()
    {
        if (_places.IsCompletedSuccessfully)
            foreach (var place in _places.Result)
                DrawPlace(place);

        var kept = Preferences.KeptFolders;
        if (kept.Count > 0)
        {
            ImGui.Separator();
            string? removed = null;
            foreach (var folder in kept)
            {
                var name = Path.GetFileName(folder.TrimEnd('\\'));
                DrawPlace(new Place(name.Length > 0 ? name : folder, folder, FontAwesomeIcon.Star));
                using var menu = ImRaii.ContextPopupItem($"##Menu{folder}");
                if (menu.Success && ImGui.Selectable("Take it away from here"))
                    removed = folder;
            }

            if (removed != null)
            {
                kept.Remove(removed);
                _dellow.Configuration.Save();
            }
        }

        if (_content is not { Error: null } content || kept.Contains(content.Folder, StringComparer.OrdinalIgnoreCase))
            return;

        ImGui.Separator();
        if (AlbumUi.Button("Keep here", FontAwesomeIcon.Star, "Adds this folder to the list, so that you find it again fast.\nRight-click it there to remove it.",
                new Vector2(ImGui.GetContentRegionAvail().X, 0f), AlbumButton.Plain))
        {
            kept.Add(content.Folder);
            _dellow.Configuration.Save();
        }
    }

    private void DrawPlace(Place place)
    {
        var size = new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight());
        var topLeft = ImGui.GetCursorScreenPos();
        var isHere = string.Equals(_content?.Folder.TrimEnd('\\'), place.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (ImGui.Selectable($"##{place.Path}", isHere, ImGuiSelectableFlags.None, size))
            Open(place.Path);
        var isCut = DrawIconAndText(place.Icon, place.Name, topLeft, size, DellowTheme.Text);
        if (isCut)
            Im.Tooltip.OnHover(place.Path);
    }

    /// <returns> Whether the text was too long. </returns>
    private static bool DrawIconAndText(FontAwesomeIcon icon, string text, Vector2 topLeft, Vector2 size, Vector4 color)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var iconSize = icon.Icon().CalculateSize();
        var place = 26f * scale;
        using (AwesomeIcon.Font.Push())
            drawList.AddText(topLeft + new Vector2((place - iconSize.X) / 2f, (size.Y - iconSize.Y) / 2f), ImGui.GetColorU32(DellowTheme.Accent), icon.ToIconString());
        var shown = AlbumUi.Shorten(text, size.X - place - 6f * scale);
        drawList.AddText(topLeft + new Vector2(place + 4f * scale, (size.Y - ImGui.GetTextLineHeight()) / 2f), ImGui.GetColorU32(color), shown);
        return shown != text;
    }

    private void DrawFiles()
    {
        if (_startsAtTop)
            ImGui.SetScrollY(0f);
        _startsAtTop = false;
        if (_content is not { } content)
        {
            UiHelpers.DrawLoadingText("Opening...");
            return;
        }

        if (content.Error is { } error)
        {
            AlbumUi.DrawMessage(error);
            return;
        }

        if (_shown.Length == 0)
        {
            AlbumUi.DrawMessage(_search.Length > 0 ? "Nothing here has these words in its name."
                : _options.Kind == FileDialogKind.Folder ? "There are no folders in here."
                : content.Entries.Length > 0 ? "There are no files of this kind in here." : "This folder is empty.");
            return;
        }

        // Only draws the rows that can be seen, so that folders with thousands of files are fast.
        var isGrid = _options.ShowsPictures;
        var scale = ImGuiHelpers.GlobalScale;
        var gap = isGrid ? 8f * scale : 0f;
        var width = ImGui.GetContentRegionAvail().X;
        var columns = 1;
        var size = new Vector2(width, ImGui.GetFrameHeight());
        if (isGrid)
        {
            var wanted = Math.Clamp(Preferences.PictureSize, FileDialogPreferences.SmallestPictures, FileDialogPreferences.LargestPictures) * scale;
            columns = Math.Max(1, (int)((width + gap) / (wanted + gap)));
            size.X = MathF.Floor((width - gap * (columns - 1)) / columns);
            size.Y = size.X + ImGui.GetTextLineHeight() + 8f * scale;
        }

        var start = ImGui.GetCursorPos();
        var rowHeight = size.Y + gap;
        var rows = (_shown.Length + columns - 1) / columns;
        var first = Math.Max(0, (int)((ImGui.GetScrollY() - start.Y) / rowHeight));
        var last = Math.Min(rows - 1, (int)((ImGui.GetScrollY() + ImGui.GetWindowHeight()) / rowHeight));
        for (var index = first * columns; index < Math.Min(_shown.Length, (last + 1) * columns); ++index)
        {
            ImGui.SetCursorPos(start + new Vector2(index % columns * (size.X + gap), index / columns * rowHeight));
            DrawEntry(index, size, isGrid);
        }

        // Tells the scroll bar how long the list is.
        ImGui.SetCursorPos(start + new Vector2(0f, rows * rowHeight - gap - 1f));
        ImGui.Dummy(new Vector2(1f));
    }

    private void DrawEntry(int index, Vector2 size, bool isGrid)
    {
        var entry = _shown[index];
        var topLeft = ImGui.GetCursorScreenPos();
        var isClicked = ImGui.InvisibleButton($"##{index}", size);
        var isHovered = ImGui.IsItemHovered();
        var isChosen = _chosen.Contains(entry.Path);
        if (isHovered || isChosen)
            ImGui.GetWindowDrawList().AddRectFilled(topLeft, topLeft + size,
                ImGui.GetColorU32(isChosen ? DellowTheme.Selected : DellowTheme.ControlHovered), 6f * ImGuiHelpers.GlobalScale);
        if (isGrid)
            DrawPictureEntry(entry, topLeft, size, isHovered, isChosen);
        else
            DrawListEntry(entry, topLeft, size, isHovered);

        if (isHovered && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && ImGui.GetIO() is { KeyCtrl: false, KeyShift: false })
        {
            if (entry.IsFolder)
            {
                Open(entry.Path);
                return;
            }

            // This could be the second click after a first one next to it.
            Choose(index, entry);
            Confirm();
        }
        else if (isClicked)
        {
            Choose(index, entry);
        }
    }

    private void DrawPictureEntry(FolderEntry entry, Vector2 topLeft, Vector2 size, bool isHovered, bool isChosen)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var padding = 5f * scale;
        var area = new Vector2(size.X - padding * 2f);
        var isLoading = false;
        var picture = entry.IsFolder ? null : _thumbnails.Get(entry, out isLoading);
        if (picture != null)
        {
            DrawWholePicture(drawList, picture, topLeft + new Vector2(padding), area);
        }
        else if (entry.IsFolder)
        {
            // The icon of the font would be blurry in this size.
            var width = area.X * 0.62f;
            var start = topLeft + new Vector2(padding) + (area - new Vector2(width, width * 0.76f)) / 2f;
            var color = ImGui.GetColorU32(DellowTheme.AccentActive);
            drawList.AddRectFilled(start, start + new Vector2(width * 0.45f, width * 0.3f), color, width * 0.07f);
            drawList.AddRectFilled(start + new Vector2(0f, width * 0.12f), start + new Vector2(width, width * 0.76f), color, width * 0.07f);
        }
        else
        {
            var icon = entry.IsOnline ? FontAwesomeIcon.Cloud : FontAwesomeIcon.Image;
            using (AwesomeIcon.Font.Push())
            {
                var fontSize = area.X * 0.3f;
                var iconSize = ImGui.CalcTextSize(icon.ToIconString()) * fontSize / ImGui.GetFontSize();
                drawList.AddText(ImGui.GetFont(), fontSize, topLeft + new Vector2(padding) + (area - iconSize) / 2f,
                    ImGui.GetColorU32(DellowTheme.Line with { W = isLoading ? 0.5f : 1f }), icon.ToIconString());
            }
        }

        var name = AlbumUi.Shorten(entry.Name, area.X);
        drawList.AddText(new Vector2(MathF.Round(topLeft.X + (size.X - ImGui.CalcTextSize(name).X) / 2f), MathF.Round(topLeft.Y + size.X)),
            ImGui.GetColorU32(DellowTheme.Text), name);
        if (isChosen)
            drawList.AddRect(topLeft, topLeft + size, ImGui.GetColorU32(DellowTheme.Accent), 6f * scale, ImDrawFlags.None, 2f * scale);
        if (isHovered)
            Im.Tooltip.OnHover(Describe(entry));
    }

    /// <summary> Nothing is cut off, and squares behind it show where it is see-through, as many tattoos are. </summary>
    private static void DrawWholePicture(ImDrawListPtr drawList, IDalamudTextureWrap picture, Vector2 topLeft, Vector2 area)
    {
        var fit = picture.Size * MathF.Min(area.X / picture.Width, area.Y / picture.Height);
        var start = topLeft + (area - fit) / 2f;
        drawList.AddRectFilled(start, start + fit, ImGui.GetColorU32(DellowTheme.Control));
        var square = MathF.Max(6f, area.X / 14f);
        for (var y = 0; y * square < fit.Y; ++y)
            for (var x = y % 2; x * square < fit.X; x += 2)
            {
                var corner = new Vector2(x, y) * square;
                drawList.AddRectFilled(start + corner, start + Vector2.Min(corner + new Vector2(square), fit), ImGui.GetColorU32(DellowTheme.Line));
            }

        drawList.AddImage(picture.Handle, start, start + fit);
    }

    private static void DrawListEntry(FolderEntry entry, Vector2 topLeft, Vector2 size, bool isHovered)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var details = entry.IsFolder ? $"{entry.ChangedUtc.ToLocalTime():g}" : $"{FormatSize(entry.Size)}    {entry.ChangedUtc.ToLocalTime():g}";
        var detailsWidth = ImGui.CalcTextSize(details).X;
        var hasDetails = size.X > detailsWidth * 2f;
        if (hasDetails)
            ImGui.GetWindowDrawList().AddText(topLeft + new Vector2(size.X - detailsWidth - 8f * scale, (size.Y - ImGui.GetTextLineHeight()) / 2f),
                ImGui.GetColorU32(DellowTheme.MutedText), details);
        var icon = entry.IsFolder ? FontAwesomeIcon.Folder : FontAwesomeIcon.File;
        var isCut = DrawIconAndText(icon, entry.Name, topLeft, size with { X = size.X - (hasDetails ? detailsWidth + 16f * scale : 0f) }, DellowTheme.Text);
        if (isHovered && isCut)
            Im.Tooltip.OnHover(Describe(entry));
    }

    private static string Describe(FolderEntry entry)
        => entry.IsFolder ? $"{entry.Name}\n{entry.ChangedUtc.ToLocalTime():g}"
            : $"{entry.Name}\n{FormatSize(entry.Size)}, {entry.ChangedUtc.ToLocalTime():g}{(entry.IsOnline ? "\nThis file is downloaded when you open it." : string.Empty)}";

    private static string FormatSize(long bytes)
        => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" : $"{Math.Max(1, bytes >> 10)} KB";

    private void Choose(int index, FolderEntry entry)
    {
        var io = ImGui.GetIO();
        if (_options.IsMultiple && io.KeyShift && _anchor >= 0 && _anchor < _shown.Length)
        {
            _chosen.Clear();
            for (var i = Math.Min(index, _anchor); i <= Math.Max(index, _anchor); ++i)
                if (!_shown[i].IsFolder)
                    _chosen.Add(_shown[i].Path);
            return;
        }

        _anchor = index;
        if (_options.IsMultiple && io.KeyCtrl && !entry.IsFolder)
        {
            _chosen.RemoveWhere(path => _shown.Any(other => other.IsFolder && other.Path == path));
            if (!_chosen.Remove(entry.Path))
                _chosen.Add(entry.Path);
            return;
        }

        _chosen.Clear();
        _chosen.Add(entry.Path);
        if (_options.Kind == FileDialogKind.Save && !entry.IsFolder)
            _name = entry.Name;
    }

    private void DrawFooter()
    {
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        if (_options.Kind == FileDialogKind.Save)
        {
            ImGui.AlignTextToFramePadding();
            Im.Text("Name"u8);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
            if (ImGui.InputText("##Name", ref _name, 200, ImGuiInputTextFlags.EnterReturnsTrue))
                Confirm();
        }

        var text = _options.Kind switch
        {
            FileDialogKind.Save => "Save",
            FileDialogKind.Folder => GetChosenFolder() != null ? "Choose this one" : "Choose this folder",
            _ => _chosen.Count > 1 ? $"Open {_chosen.Count}" : "Open"
        };
        var buttonWidth = MathF.Max(110f * ImGuiHelpers.GlobalScale, AlbumUi.GetButtonWidth(text, null));
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - buttonWidth * 2f - spacing;
        if (_options.Filters.Count > 0)
        {
            ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
            using var combo = ImRaii.Combo("##Filter", _filter == null ? "All files" : Describe(_filter));
            if (combo)
            {
                foreach (var filter in _options.Filters)
                    if (ImGui.Selectable(Describe(filter), filter == _filter))
                        SetFilter(filter);
                // A file with a wrong ending can still be right.
                if (_options.Kind == FileDialogKind.Open && ImGui.Selectable("All files", _filter == null))
                    SetFilter(null);
            }
        }

        if (_options.ShowsPictures)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110f * ImGuiHelpers.GlobalScale);
            var size = Preferences.PictureSize;
            if (ImGui.SliderFloat("##Size", ref size, FileDialogPreferences.SmallestPictures, FileDialogPreferences.LargestPictures, "Size"))
                Preferences.PictureSize = size;
            if (ImGui.IsItemDeactivatedAfterEdit())
                _dellow.Configuration.Save();
        }

        if (_options.Filters.Count > 0 || _options.ShowsPictures)
            ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), right));
        if (AlbumUi.Button("Cancel", null, "Escape", new Vector2(buttonWidth, 0f)))
            Cancel();
        ImGui.SameLine();
        var problem = GetProblem();
        if (AlbumUi.Button($"{text}##Confirm", null, problem ?? string.Empty, new Vector2(buttonWidth, 0f), AlbumButton.Primary, problem != null))
            Confirm();
    }

    private static string Describe(FileDialogFilter filter)
        => $"{filter.Name} ({string.Join(", ", filter.Extensions)})";

    private void SetFilter(FileDialogFilter? filter)
    {
        // The name of a new file gets the ending of the new kind.
        if (_options.Kind == FileDialogKind.Save && filter != null)
            _name = RemoveExtension(_name) + filter.Extensions[0];
        _filter = filter;
        Filter();
    }

    /// <summary> Names can have dots, so only the endings that are asked for are one. </summary>
    private string RemoveExtension(string name)
        => _options.Filters.SelectMany(filter => filter.Extensions).FirstOrDefault(extension => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) is { } found
            ? name[..^found.Length]
            : name;

    /// <summary> The name of the new file with its ending. </summary>
    private string GetFullName()
    {
        // Windows removes dots and spaces at the end without a word.
        var name = _name.Trim().TrimEnd('.');
        return name.Length == 0 || RemoveExtension(name) != name || _filter == null ? name : name + _filter.Extensions[0];
    }

    private string? GetChosenFolder()
        => _shown.FirstOrDefault(entry => entry.IsFolder && _chosen.Contains(entry.Path))?.Path;

    /// <returns> Why nothing can be chosen now, or null if it can. </returns>
    private string? GetProblem()
    {
        if (_content is not { Error: null } || _loading != null)
            return "Wait until the folder is open.";

        switch (_options.Kind)
        {
            case FileDialogKind.Open:
                return _chosen.Count > 0 ? null : "Click a file first.";
            case FileDialogKind.Save:
                var name = GetFullName();
                return RemoveExtension(name).Trim().Length == 0 ? "Type a name first."
                    : name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "A name cannot have any of these: \\ / : * ? \" < > |" : null;
            default:
                return null;
        }
    }

    private void Confirm()
    {
        if (IsClosed || GetProblem() != null || _content is not { } content)
            return;

        var folder = GetChosenFolder();
        switch (_options.Kind)
        {
            case FileDialogKind.Folder:
                Close([folder ?? content.Folder]);
                return;
            case FileDialogKind.Open when folder != null:
                Open(folder);
                return;
            case FileDialogKind.Open:
                Close([.. _shown.Where(entry => _chosen.Contains(entry.Path)).Select(entry => entry.Path)]);
                return;
            default:
                var path = Path.Combine(content.Folder, GetFullName());
                if (File.Exists(path))
                    _replacedFile = path;
                else
                    Close([path]);
                return;
        }
    }

    private void DrawReplacePopup()
    {
        if (_replacedFile is not { } path)
            return;

        if (!ImGui.IsPopupOpen(ReplacePopupId))
            ImGui.OpenPopup(ReplacePopupId);
        using var popup = ImRaii.PopupModal(ReplacePopupId, ImGuiWindowFlags.AlwaysAutoResize);
        if (!popup)
            return;

        Im.Text($"There is already a file with this name:\n{Path.GetFileName(path)}");
        ImGui.Spacing();
        var size = new Vector2(120f * ImGuiHelpers.GlobalScale, 0f);
        if (AlbumUi.Button("Replace it", null, size: size, kind: AlbumButton.Primary))
        {
            _replacedFile = null;
            ImGui.CloseCurrentPopup();
            Close([path]);
        }

        ImGui.SameLine();
        if (AlbumUi.Button("Go back", null, size: size) || ImGui.IsKeyPressed(ImGuiKey.Escape, false))
        {
            _replacedFile = null;
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawNewFolderPopup()
    {
        using var popup = ImRaii.Popup(NewFolderPopupId);
        if (!popup || _content is not { } content)
            return;

        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        var isEntered = ImGui.InputTextWithHint("##NewFolder", "Name of the new folder", ref _newFolderName, 100, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        var name = _newFolderName.Trim().TrimEnd('.');
        var isValid = name.Length > 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        if ((AlbumUi.Button("Create", null, kind: AlbumButton.Primary, disabled: !isValid) || isEntered) && isValid)
        {
            try
            {
                var path = Path.Combine(content.Folder, name);
                Directory.CreateDirectory(path);
                Open(path);
                ImGui.CloseCurrentPopup();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _problem = ex.Message;
            }
        }

        if (_problem != null)
            ImGui.TextDisabled(_problem);
    }
}
