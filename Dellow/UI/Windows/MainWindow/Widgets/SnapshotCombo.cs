using System.Diagnostics.CodeAnalysis;
using Luna;

namespace Dellow.UI.Windows;

internal sealed class SnapshotCombo : SimpleFilterCombo<IFileSystemData<Snapshot>>
{
    private readonly Func<IReadOnlyList<IFileSystemData<Snapshot>>> _generator;
    private readonly SnapshotPreviewCache _previews;
    private IFileSystemData<Snapshot>? _selection;

    public SnapshotCombo(Func<IReadOnlyList<IFileSystemData<Snapshot>>> generator, SnapshotPreviewCache previews)
        : base(SimpleFilterType.Partwise)
    {
        _generator = generator;
        _previews = previews;
        DirtyCacheOnClosingPopup = true;
    }

    public event Action<IFileSystemData<Snapshot>?, IFileSystemData<Snapshot>?>? SelectionChanged;

    public IFileSystemData<Snapshot>? Selection
        => _selection;

    public void SetSelection(IFileSystemData<Snapshot>? selection)
    {
        if (ReferenceEquals(_selection, selection))
            return;

        var old = _selection;
        _selection = selection;
        SelectionChanged?.Invoke(old, _selection);
    }

    public override StringU8 DisplayString(in IFileSystemData<Snapshot> value)
        => new(value.Value.Name);

    // The words and tags of the note, too, like in the album.
    public override string FilterString(in IFileSystemData<Snapshot> value)
        => $"{value.Value.Name} {value.Value.Note}";

    public override IEnumerable<IFileSystemData<Snapshot>> GetBaseItems()
        => _generator();

    protected override float ItemHeight
        => _previews.AnyPreviews ? ThumbnailSize + ImGui.GetStyle().ItemSpacing.Y : base.ItemHeight;

    private static float ThumbnailSize
        => 40f * ImGuiHelpers.GlobalScale;

    protected override bool DrawItem(in SimpleCacheItem<IFileSystemData<Snapshot>> item, int globalIndex, bool selected)
    {
        if (!_previews.AnyPreviews)
            return base.DrawItem(item, globalIndex, selected);

        var size = ThumbnailSize;
        var topLeft = ImGui.GetCursorScreenPos();
        var clicked = ImGui.Selectable("##snapshot", selected, ImGuiSelectableFlags.None, new Vector2(0, size));
        var hovered = ImGui.IsItemHovered();

        var texture = _previews.Get(item.Item.Value.FullName);
        if (texture != null)
            UiHelpers.DrawImageFitted(texture, topLeft, new Vector2(size));

        var textOffset = new Vector2(size + ImGui.GetStyle().ItemInnerSpacing.X * 2,
            (size - ImGui.GetTextLineHeight()) / 2f);
        ImGui.GetWindowDrawList().AddText(topLeft + textOffset, ImGui.GetColorU32(ImGuiCol.Text),
            item.Item.Value.Name);

        if (hovered && texture != null)
            UiHelpers.DrawImageTooltip(texture);

        return clicked;
    }

    protected override bool IsSelected(SimpleCacheItem<IFileSystemData<Snapshot>> item, int globalIndex)
        => ReferenceEquals(item.Item, _selection);

    protected override bool DrawMouseWheelHandling([NotNullWhen(true)] out SimpleCacheItem<IFileSystemData<Snapshot>>? ret)
    {
        ret = default;
        return false;
    }

    public bool Draw(string label, string preview, float width)
    {
        if (_selection != null)
        {
            if (!Draw(label, _selection, string.Empty, width, out var result))
                return false;

            SetSelection(result);
            return true;
        }

        if (!base.Draw(label, preview, string.Empty, width, out var resultItem))
            return false;

        SetSelection(resultItem.Item);
        return true;
    }
}
