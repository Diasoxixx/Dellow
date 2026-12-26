using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.SnapshotManager;
using Dellow.UI.Windows;
using Dellow.Common;

namespace Dellow.UI;

/// <summary> Lets the user choose another look, and has the dyes of its newest version. </summary>
internal sealed class LookColorPicker(Dellow dellow, ISnapshotChangedItemService changedItemService, Func<MainWindow> getMainWindow)
{
    private const int MaximumRows = 10;

    private ColorSet? _new;
    private string? _error;
    private bool _isReading;
    private string _filter = string.Empty;
    private bool _closes;
    // Only the look that was clicked last is wanted.
    private int _version;

    /// <summary> The colors of a look that were read since the last time, or null. </summary>
    public ColorSet? TakeNew()
    {
        var colors = _new;
        _new = null;
        return colors;
    }

    /// <summary> A look that was clicked before is not wanted anymore, for example because another one is shown now. </summary>
    public void Forget()
    {
        ++_version;
        (_new, _error, _isReading) = (null, null, false);
    }

    /// <param name="without"> The folder of a look that is left out, or null. </param>
    /// <param name="problem"> Why the colors cannot be used now. </param>
    public void Draw(string tooltip, string? without = null, string? problem = null)
    {
        ImGui.SetNextItemWidth(ColorSetList.Width * ImGuiHelpers.GlobalScale);
        using (ImRaii.Disabled(problem != null))
        using (var combo = ImRaii.Combo("##LookColors", _isReading ? "Reading the look..." : "Colors of another look...", ImGuiComboFlags.HeightLargest))
        {
            if (combo)
                DrawLooks(without);
            else
                Im.Tooltip.OnHover(HoveredFlags.AllowWhenDisabled, problem ?? tooltip);
        }

        if (_error != null)
            ImGui.TextUnformatted(_error);
    }

    private void DrawLooks(string? without)
    {
        if (ImGui.IsWindowAppearing())
        {
            _filter = string.Empty;
            ImGui.SetKeyboardFocusHere();
        }

        var width = ColorSetList.Width * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(width);
        ImGui.InputTextWithHint("##Filter", "Search a look, a note or a #tag...", ref _filter, 100);
        var mainWindow = getMainWindow();
        var looks = mainWindow.Snapshots.Select(item => item.Value)
            .Where(look => look.FullName != without && LookSearch.HasAllWords($"{look.Name} {look.Note}", _filter)).ToArray();
        using (var list = ImRaii.Child("##Looks", new Vector2(width, ImGui.GetTextLineHeightWithSpacing() * MaximumRows), false))
        {
            if (!list)
                return;

            if (looks.Length == 0)
                ImGui.TextDisabled("No look fits.");
            foreach (var (index, look) in looks.Index())
            {
                using var id = ImRaii.PushId(index);
                if (ImGui.Selectable(look.Name, false, ImGuiSelectableFlags.DontClosePopups))
                {
                    Read(look);
                    _closes = true;
                }

                if (ImGui.IsItemHovered() && mainWindow.PreviewCache.Get(look.FullName) is { } picture)
                    UiHelpers.DrawImageTooltip(picture);
            }
        }

        // The list is a window of its own, and the click only closes what it is called in.
        if (!_closes)
            return;

        _closes = false;
        ImGui.CloseCurrentPopup();
    }

    private void Read(Snapshot look)
    {
        var version = ++_version;
        (_error, _isReading) = (null, true);
        var (path, name) = (look.FullName, look.Name);
        dellow.ExecuteBackgroundTask(async () =>
        {
            ColorSet? colors = null;
            string? error = null;
            try
            {
                var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(path).GlamourerHistoryFile).ConfigureAwait(false);
                var glamourer = history?.Entries.LastOrDefault()?.GlamourerString;
                if (glamourer != null && GlamourerDesignUtil.TryDecodeDesignJson(glamourer, out var design) && design != null)
                {
                    var worn = await changedItemService.GetWornItemsAsync(glamourer).ConfigureAwait(false);
                    colors = ColorSet.Create(name, design, LookDyer.GetWornSlots(worn));
                    if (colors == null)
                        error = $"Nothing on '{name}' has a dye of the game.";
                }
                else
                {
                    error = $"'{name}' has no clothes that can be read.";
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Dyes] The colors of '{path}' could not be read: {ex}");
                error = $"The look could not be read: {ex.Message}";
            }

            dellow.QueueAction(() =>
            {
                if (version == _version)
                    (_new, _error, _isReading) = (colors, error, false);
            });
        });
    }
}
