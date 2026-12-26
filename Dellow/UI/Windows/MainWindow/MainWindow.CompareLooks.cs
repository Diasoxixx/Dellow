using Dellow.Common;
using Dellow.Services.LookCards;
using Dellow.Services.RaceConversion;

namespace Dellow.UI.Windows;

/// <summary> Shows two chosen looks side by side, with what is different between them. </summary>
public partial class MainWindow
{
    private string _comparedLooks = string.Empty;
    // Null while the looks are still read.
    private LookComparison? _lookComparison;
    private string? _comparisonError;
    private bool _showsWhatIsSame;

    private void DrawLookComparison(Snapshot left, Snapshot right)
    {
        // Saving a look again makes it another comparison.
        var key = $"{left.FullName}|{left.ModifiedUtc.Ticks}|{right.FullName}|{right.ModifiedUtc.Ticks}";
        if (_comparedLooks != key)
            StartComparing(key, left.FullName, right.FullName);

        ImGui.Spacing();
        if (_comparisonError != null)
        {
            Im.TextWrapped(_comparisonError);
            return;
        }

        if (_lookComparison is not { } comparison)
        {
            UiHelpers.DrawLoadingText("Comparing...");
            return;
        }

        Im.Checkbox("Show what is the same, too", ref _showsWhatIsSame);
        var rows = comparison.Rows.Where(row => _showsWhatIsSame || !row.IsSame).ToArray();
        if (rows.Length > 0)
            DrawComparedRows(rows);
        if (comparison.Traits.Count > 0)
            Im.TextWrapped($"The characters also differ in: {string.Join(", ", comparison.Traits)}.");
        else if (comparison.Rows.All(row => row.IsSame))
            Im.TextWrapped("Both looks are the same.");
    }

    private static void DrawComparedRows(LookComparisonRow[] rows)
    {
        using var table = ImRaii.Table("ComparedLooks", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH);
        if (!table)
            return;

        ImGui.TableSetupColumn("Topic", ImGuiTableColumnFlags.WidthStretch, 0.7f);
        ImGui.TableSetupColumn("Left", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Right", ImGuiTableColumnFlags.WidthStretch, 1f);
        foreach (var row in rows)
        {
            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText))
                Im.TextWrapped(row.Topic);
            using var color = ImRaii.PushColor(ImGuiCol.Text, DellowTheme.MutedText, row.IsSame);
            ImGui.TableNextColumn();
            Im.TextWrapped(row.Left);
            ImGui.TableNextColumn();
            Im.TextWrapped(row.Right);
        }
    }

    private void StartComparing(string key, string leftPath, string rightPath)
    {
        _comparedLooks = key;
        _lookComparison = null;
        _comparisonError = null;
        _dellow.ExecuteBackgroundTask(async () =>
        {
            LookComparison? result = null;
            string? error = null;
            try
            {
                var (left, leftRace) = await ReadNewestVersionAsync(leftPath).ConfigureAwait(false);
                var (right, rightRace) = await ReadNewestVersionAsync(rightPath).ConfigureAwait(false);
                result = LookComparer.Compare(left, leftRace, right, rightRace);
            }
            catch (Exception ex)
            {
                error = $"These looks could not be compared: {ex.Message}";
                PluginLog.Warning($"'{leftPath}' and '{rightPath}' could not be compared: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                // Others can be chosen by now.
                if (_comparedLooks == key)
                    (_lookComparison, _comparisonError) = (result, error);
            });
        });
    }

    private async Task<(LookVersion Version, string Race)> ReadNewestVersionAsync(string path)
    {
        var paths = SnapshotPaths.From(path);
        var name = Path.GetFileName(path);
        var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false)
                   ?? throw new InvalidDataException($"'{name}' cannot be read.");
        var designs = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).ConfigureAwait(false);
        var newest = designs?.Entries.LastOrDefault() ?? throw new InvalidDataException($"'{name}' has no saved version.");
        var profiles = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile).ConfigureAwait(false);
        var race = SnapshotRaceConverter.TryGetRace(newest.GlamourerString, out var clan, out var female) ? GetRaceName(clan, female) : string.Empty;
        return (await ReadVersionAsync(info, newest, profiles?.Entries ?? []).ConfigureAwait(false), race);
    }
}
