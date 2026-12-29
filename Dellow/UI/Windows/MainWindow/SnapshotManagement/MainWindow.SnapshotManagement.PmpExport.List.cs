using Dalamud.Interface.Colors;
using Penumbra.UI.Classes;
using Dellow.Features.Pmp.ChangedItems;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const int MinimumSearchedPmpItems = 8;

    private string _pmpSearch = string.Empty;

    private void DrawPmpSelectionToolbar()
    {
        var selectedCount = _pmpItemSelection.Count(kvp => kvp.Value);
        var totalCount = _pmpItemSelection.Count;

        if (Im.Button("Select All"u8))
            SetAllPmpSelections(true);
        Im.Tooltip.OnHover(_pmpSearch.Length > 0 ? "Selects everything that the search finds." : "Selects everything.");

        ImGui.SameLine();
        if (Im.Button("Clear"u8))
            SetAllPmpSelections(false);
        Im.Tooltip.OnHover(_pmpSearch.Length > 0 ? "Deselects everything that the search finds." : "Deselects everything.");

        ImGui.SameLine();
        var countText = $"{selectedCount} / {totalCount} selected";
        var countWidth = Im.Font.CalculateSize(countText).X;
        var remaining = ImGui.GetContentRegionAvail().X - countWidth;
        if (remaining > 0)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + remaining);

        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.Text(countText);

        // A few are seen at once anyway.
        if (totalCount < MinimumSearchedPmpItems)
        {
            _pmpSearch = string.Empty;
            return;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##PmpSearch", "Search for gear, an emote...", ref _pmpSearch, 100);
    }

    /// <summary> The ones that the search finds, or all of them without a search. </summary>
    private IReadOnlyList<SnapshotChangedItem> FindPmpItems(SnapshotChangedItemCategoryGroup category)
        => string.IsNullOrWhiteSpace(_pmpSearch) ? category.Items
            : category.Items.Where(item => LookSearch.HasAllWords($"{item.Name} {item.AdditionalData} {GetPmpCategoryName(category.Category)}", _pmpSearch)).ToArray();

    /// <summary> Selects or deselects everything of one kind, such as all emotes. </summary>
    private void DrawPmpCategorySelection()
    {
        if (_pmpChangedItems == null)
            return;

        const int allSelected = 0b11;
        const int someSelected = 0b01;
        var isFirst = true;
        foreach (var (category, items) in _pmpChangedItems.Categories.Select(category => (category, FindPmpItems(category))))
        {
            if (items.Count == 0)
                continue;

            var name = GetPmpCategoryName(category.Category);
            var selectedCount = items.Count(item => _pmpItemSelection.GetValueOrDefault(item.Key));
            var label = $"{name} ({selectedCount}/{items.Count})";

            // Goes on in the next line when the window is too narrow.
            if (!isFirst)
            {
                ImGui.SameLine();
                var width = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + Im.Font.CalculateSize(label).X;
                if (ImGui.GetContentRegionAvail().X < width)
                    ImGui.NewLine();
            }

            isFirst = false;
            var state = selectedCount == 0 ? 0 : selectedCount == items.Count ? allSelected : someSelected;
            if (ImGui.CheckboxFlags($"{label}###PmpSelectCategory_{category.Category}", ref state, allSelected))
                foreach (var item in items)
                    _pmpItemSelection[item.Key] = state == allSelected;

            Im.Tooltip.OnHover($"Select or deselect everything under {name}.");
        }
    }

    internal static string GetPmpCategoryName(ChangedItemIconFlag category)
        => category == ChangedItemIconFlag.Unknown ? "Misc / Unknown" : category.ToNameU8().ToString();

    private void DrawPmpCategoryTabs()
    {
        if (_pmpChangedItems == null)
            return;

        // Room for ~22px category icons without the previous oversized 30px tabs.
        var scale = ImGuiHelpers.GlobalScale;
        var pad = ImGui.GetStyle().FramePadding;
        using var tabPadding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding,
            new Vector2(pad.X + 6f * scale, pad.Y + 5f * scale));
        using var tabBar = Im.TabBar.Begin("PmpItemCategories"u8);
        if (!tabBar)
            return;

        var hasFound = false;
        foreach (var category in _pmpChangedItems.Categories)
        {
            var items = FindPmpItems(category);
            if (items.Count == 0)
                continue;

            hasFound = true;

            // Spaces reserve horizontal room for the overlaid category icon.
            var label = _pmpCategoryIcons.HasIcon(category.Category)
                ? $"     ##PmpCategory_{category.Category}"
                : BuildPmpCategoryLabel(category.Category);
            using var tab = Im.TabBar.BeginItem(label);
            _pmpCategoryIcons.DrawTabIcon(category.Category, items.Count);
            if (tab)
            {
                DrawPmpCategoryHeading(category.Category, items.Count);
                DrawPmpItemList(category.Category, items);
            }
        }

        if (!hasFound)
            ImGui.TextDisabled("Nothing is called like that.");
    }

    private static void DrawPmpCategoryHeading(ChangedItemIconFlag category, int count)
    {
        ImGui.AlignTextToFramePadding();
        Im.Text(GetPmpCategoryName(category));
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.Text($"{count} {(count == 1 ? "item" : "items")}");
    }

    private void DrawPmpItemList(ChangedItemIconFlag category, IReadOnlyList<SnapshotChangedItem> items)
    {
        var scale = ImGuiHelpers.GlobalScale;
        // Compact list chrome: smaller checkboxes/rows without affecting category tabs above.
        using var framePad = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(3f, 2f) * scale);
        using var cellPad = ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(4f, 2f) * scale);
        using var itemSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing,
            new Vector2(ImGui.GetStyle().ItemSpacing.X, 2f * scale));

        var tableFlags = ImGuiTableFlags.RowBg
                         | ImGuiTableFlags.SizingStretchProp
                         | ImGuiTableFlags.ScrollY;
        var tableSize = new Vector2(0, Math.Max(0, ImGui.GetContentRegionAvail().Y));
        using var table = ImRaii.Table($"PmpItemsTable_{category}", 3, tableFlags, tableSize);
        if (!table)
            return;

        var checkboxCol = ImGui.GetFrameHeight();
        var filesCol = Math.Max(40f * scale, Im.Font.CalculateSize("9999").X + 6f * scale);
        ImGui.TableSetupColumn("##select", ImGuiTableColumnFlags.WidthFixed, checkboxCol);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Files", ImGuiTableColumnFlags.WidthFixed, filesCol);
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableHeadersRow();

        var rowHeight = ImGui.GetFrameHeightWithSpacing();
        using var clipper = new Im.ListClipper(items.Count, rowHeight);
        foreach (var i in clipper)
        {
            var item = items[i];
            var isSelected = _pmpItemSelection.TryGetValue(item.Key, out var selected) && selected;
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            using (ImRaii.PushId(item.Key))
            {
                if (ImGui.Checkbox("##PmpItemSelect", ref isSelected))
                    _pmpItemSelection[item.Key] = isSelected;
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Im.Text(item.Name);
            if (!string.IsNullOrWhiteSpace(item.AdditionalData))
            {
                ImGui.SameLine(0, ImGui.GetStyle().ItemInnerSpacing.X);
                using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
                Im.Text(item.AdditionalData);
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var countText = item.Count.ToString();
            var textWidth = Im.Font.CalculateSize(countText).X;
            var avail = ImGui.GetContentRegionAvail().X;
            if (avail > textWidth)
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + avail - textWidth);
            Im.Text(countText);
        }
    }

    // The number is in the heading, since a tab with another name would be another tab.
    private static string BuildPmpCategoryLabel(ChangedItemIconFlag category)
        => GetPmpCategoryName(category);
}
