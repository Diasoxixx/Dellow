using Dellow.Services.LookCards;

namespace Dellow.UI.Windows;

/// <summary> What is different between a version of a look and the one before it. </summary>
public partial class MainWindow
{
    // Empty while they are still compared.
    private readonly Dictionary<string, string> _versionChanges = [];

    /// <summary> For the mouse over a version. Compared the first time that somebody looks. </summary>
    private string GetVersionChanges(GlamourerHistoryEntry entry)
    {
        const string comparing = "Comparing with the version before...";
        var index = _glamourerHistory.Entries.IndexOf(entry);
        if (_selectedSnapshotInfo is not { } info || _selectedSnapshot is not { } look || index < 0)
            return comparing;
        if (index == 0)
            return "The first version of this look.";

        var previous = _glamourerHistory.Entries[index - 1];
        var key = $"{look.FullName}|{previous.Timestamp}|{entry.Timestamp}";
        if (_versionChanges.TryGetValue(key, out var text))
            return text.Length == 0 ? comparing : text;

        _versionChanges[key] = string.Empty;
        // The lists can be read again or changed meanwhile.
        var profiles = _customizeHistory.Entries.ToArray();
        _dellow.ExecuteBackgroundTask(async () =>
        {
            string result;
            try
            {
                var changes = LookVersionComparer.Compare(await ReadVersionAsync(info, previous, profiles).ConfigureAwait(false),
                    await ReadVersionAsync(info, entry, profiles).ConfigureAwait(false));
                result = changes.Count == 0 ? "The same as the version before." : $"Since the version before:\n{string.Join('\n', changes)}";
            }
            catch (Exception ex)
            {
                result = $"This version could not be compared with the one before.\n{ex.Message}";
                PluginLog.Warning($"The versions of '{look.FullName}' could not be compared: {ex}");
            }

            _dellow.QueueAction(() => _versionChanges[key] = result);
        });
        return comparing;
    }

    private async Task<LookVersion> ReadVersionAsync(SnapshotInfo info, GlamourerHistoryEntry entry, IReadOnlyList<CustomizeHistoryEntry> profiles)
    {
        GlamourerDesignUtil.TryDecodeDesignJson(entry.GlamourerString, out var design);
        var mapId = entry.FileMapId ?? info.CurrentFileMapId;
        IReadOnlyList<LookCardPiece> pieces = design == null
            ? []
            : LookCardReader.GetPieces(design, await _snapshotChangedItemService.GetWornItemsAsync(entry.GlamourerString).ConfigureAwait(false), FindDye);
        return new LookVersion(design, pieces, FileMapUtil.ResolveFileMap(info, mapId), FileMapUtil.ResolveFileSwaps(info, mapId),
            CustomizePlusUtil.GetProfileJson(HistoryEntryUtil.FindCustomizeEntry(profiles, entry)));
    }
}
