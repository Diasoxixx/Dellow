using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows only the looks with a tag, and gives tags to several looks. </summary>
public partial class MainWindow
{
    private const string TagFilterPopupId = "TagFilter";
    private const string ChosenTagsPopupId = "ChosenTags";
    private const int MaximumTagRows = 12;

    private const int LongAgoDays = 30;

    private enum WearFilter
    {
        Any,
        Never,
        LongAgo
    }

    private WearFilter _albumWear;
    private string? _albumTag;
    private string _newTag = string.Empty;
    // Counting them reads all notes, which is too much for each frame of a large album.
    private object? _taggedSnapshots;
    private IReadOnlyList<(string Tag, int Count)> _tags = [];

    private IReadOnlyList<(string Tag, int Count)> GetTags()
    {
        if (!ReferenceEquals(_taggedSnapshots, _snapshotList))
        {
            _taggedSnapshots = _snapshotList;
            _tags = LookTags.Count(_snapshotList.Select(item => item.Value.Note));
        }

        return _tags;
    }

    private bool HasAlbumTag(Snapshot look)
        => _albumTag == null || LookTags.Has(look.Note, _albumTag);

    private bool HasAlbumWear(Snapshot look)
        => _albumWear switch
        {
            WearFilter.Never => LookWearTimes.Get(look) == DateTime.MinValue,
            WearFilter.LongAgo => LookWearTimes.Get(look) < DateTime.UtcNow.AddDays(-LongAgoDays),
            _ => true
        };

    private static string GetWearText(WearFilter filter)
        => filter switch
        {
            WearFilter.Never => "Never worn",
            WearFilter.LongAgo => $"Not worn for {LongAgoDays} days",
            _ => "Worn at any time"
        };

    private void DrawTagFilter()
    {
        var tags = GetTags();
        // Nothing would be shown anymore after the last look lost it.
        if (_albumTag != null && !tags.Any(item => string.Equals(item.Tag, _albumTag, StringComparison.OrdinalIgnoreCase)))
            _albumTag = null;

        var chosen = string.Join(", ", new[] { _albumTag == null ? null : $"#{_albumTag}", _albumWear == WearFilter.Any ? null : GetWearText(_albumWear),
            _showsOnlyDoubles ? DoublesText : null }.OfType<string>());
        if (AlbumUi.IconButton(FontAwesomeIcon.Tag, chosen.Length == 0 ? "Show only looks with a tag, those that you have not worn, or those that you have twice" : $"Showing only: {chosen}\nClick to change that.",
                chosen.Length == 0 ? AlbumButton.Normal : AlbumButton.Primary))
            ImGui.OpenPopup(TagFilterPopupId);
        using var popup = ImRaii.Popup(TagFilterPopupId);
        if (!popup)
            return;

        var width = 260f * ImGuiHelpers.GlobalScale;
        foreach (var filter in Enum.GetValues<WearFilter>())
        {
            if (ImGui.Selectable(GetWearText(filter), _albumWear == filter, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
                (_albumWear, _albumPhotoPage) = (filter, 0);
            if (filter != WearFilter.Any)
                Im.Tooltip.OnHover("Counts from when Dellow began to remember this, in version 0.53.45.0.");
        }

        ImGui.Separator();
        DrawDoublesFilter(width);
        ImGui.Separator();
        if (tags.Count == 0)
        {
            using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
            ImGui.TextUnformatted("No look has a tag yet.");
            ImGui.TextDisabled("Write words such as #raid or #summer into the note of a look, or choose several looks with Ctrl and press the button with the tag there.");
            return;
        }

        if (ImGui.Selectable("With any tag or none", _albumTag == null))
            SetAlbumTag(null);
        DrawTagRows(tags, new Vector2(width, ImGui.GetTextLineHeightWithSpacing()), item =>
        {
            if (ImGui.Selectable($"#{item.Tag}", string.Equals(item.Tag, _albumTag, StringComparison.OrdinalIgnoreCase)))
                SetAlbumTag(item.Tag);
            var count = item.Count.ToString(CultureInfo.CurrentCulture);
            ImGui.SameLine(ImGui.GetContentRegionMax().X - ImGui.CalcTextSize(count).X);
            ImGui.TextDisabled(count);
        });
    }

    private void SetAlbumTag(string? tag)
    {
        _albumTag = tag;
        _albumPhotoPage = 0;
        ImGui.CloseCurrentPopup();
    }

    private static void DrawTagRows(IReadOnlyList<(string Tag, int Count)> tags, Vector2 rowSize, Action<(string Tag, int Count)> drawRow)
    {
        using var rows = ImRaii.Child("##Tags", rowSize with { Y = rowSize.Y * Math.Min(tags.Count, MaximumTagRows) }, false);
        if (!rows)
            return;

        foreach (var (index, item) in tags.Index())
        {
            using var id = ImRaii.PushId(index);
            drawRow(item);
        }
    }

    /// <summary> The button in the title of several looks. </summary>
    private void DrawChosenTags(Snapshot[] looks)
    {
        if (AlbumUi.IconButton(FontAwesomeIcon.Tag, "Tags: give words to all of them, such as #raid, to find them again"))
        {
            _newTag = string.Empty;
            ImGui.OpenPopup(ChosenTagsPopupId);
        }

        using var popup = ImRaii.Popup(ChosenTagsPopupId);
        if (!popup)
            return;

        var width = 280f * ImGuiHelpers.GlobalScale;
        DellowTheme.DrawTitle($"Tags of {looks.Length} looks");
        var tags = GetTags();
        if (tags.Count > 0)
        {
            // Reads each note only once, and not again for every tag.
            var used = LookTags.Count(looks.Select(look => look.Note)).ToDictionary(item => item.Tag, item => item.Count, StringComparer.OrdinalIgnoreCase);
            DrawTagRows(tags, new Vector2(width, ImGui.GetFrameHeightWithSpacing()), item =>
            {
                var count = used.GetValueOrDefault(item.Tag);
                var hasTag = count == looks.Length;
                if (ImGui.Checkbox($"#{item.Tag}", ref hasTag))
                    ChangeTag(looks, item.Tag, hasTag);
                if (count == 0 || count == looks.Length)
                    return;

                ImGui.SameLine();
                ImGui.TextDisabled($"{count} of {looks.Length}");
            });
            ImGui.Separator();
        }

        var buttonWidth = AlbumUi.GetButtonWidth("Add", null);
        ImGui.SetNextItemWidth(width - buttonWidth - ImGui.GetStyle().ItemSpacing.X);
        var isAdded = ImGui.InputTextWithHint("##NewTag", "New tag, such as raid", ref _newTag, LookTags.MaximumLength, ImGuiInputTextFlags.EnterReturnsTrue);
        var tag = LookTags.Clean(_newTag);
        ImGui.SameLine();
        isAdded |= AlbumUi.Button("Add", null, tag.Length == 0 ? "Type a word first." : $"Gives all {looks.Length} looks the tag #{tag}.", disabled: tag.Length == 0);
        ImGui.TextDisabled("Tags are kept in the notes of the looks.");
        if (!isAdded || tag.Length == 0)
            return;

        ChangeTag(looks, tag, true);
        _newTag = string.Empty;
    }

    // Two of them at once could lose a change of the same note.
    private Task _tagChange = Task.CompletedTask;

    /// <summary> Works in the background, because there can be hundreds of looks. </summary>
    private void ChangeTag(Snapshot[] looks, string tag, bool isAdded)
        => _tagChange = _tagChange.ContinueWith(_ =>
        {
            var full = new List<string>();
            try
            {
                foreach (var look in looks)
                {
                    // The list can be older than the note.
                    var note = LookNotes.ReadOrThrow(look.FullName);
                    if (LookTags.Has(note, tag) == isAdded)
                        continue;

                    if ((isAdded ? LookTags.Add(note, tag) : LookTags.Remove(note, tag)) is { } changed)
                        LookNotes.Write(look.FullName, changed);
                    else
                        full.Add(look.Name);
                }

                if (full.Count > 0)
                    Notify.Warning($"There is no room for another tag in the note of: {string.Join(", ", full)}.");
            }
            catch (Exception ex)
            {
                PluginLog.Error($"Could not change the tag '{tag}': {ex}");
                Notify.Error($"The tag could not be changed for all looks.\n{ex.Message}");
            }

            _dellow.InvokeSnapshotsUpdated();
        }, TaskScheduler.Default);

    /// <summary> The tags of the album, to put them into a note with one click. </summary>
    private void DrawNoteTags(float width)
    {
        var end = ImGui.GetCursorPosX() + width;
        var isFirst = true;
        foreach (var (tag, _) in GetTags().OrderByDescending(item => item.Count).Take(MaximumTagRows))
        {
            var text = $"#{tag}";
            var isUsed = LookTags.Has(_tempNote, tag);
            var next = isUsed ? LookTags.Remove(_tempNote, tag) : LookTags.Add(_tempNote, tag);
            if (!isFirst)
            {
                ImGui.SameLine();
                if (ImGui.GetCursorPosX() + AlbumUi.GetButtonWidth(text, null) > end)
                    ImGui.NewLine();
            }

            isFirst = false;
            if (AlbumUi.Button(text, null, next == null ? "There is no room for it in the note." : isUsed ? "Take this tag out" : "Add this tag",
                    kind: isUsed ? AlbumButton.Primary : AlbumButton.Normal, disabled: next == null))
                _tempNote = next!;
        }
    }
}
