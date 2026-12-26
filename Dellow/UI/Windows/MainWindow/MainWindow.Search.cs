using Dellow.Common;
using Dellow.Services.LookCards;
using Dellow.Services.RaceConversion;
using Luna;

namespace Dellow.UI.Windows;

/// <summary> The search in the album and on the Friends page. </summary>
public partial class MainWindow
{
    private const string WithoutTooltip = "Put a minus in front of a word to leave it out, such as \"dress -red\".";
    private const string SearchTooltip = "Also finds clothes, dyes and races, such as \"red dress\" or \"miqo'te\".\nClothes are found by the name of the item of the game, not of the mod.\n" + WithoutTooltip;
    private const string AlbumSearchTooltip = "Also finds clothes, dyes, races, your notes, and the mods with their creators, such as \"red dress\" or \"miqo'te\".\n"
                                              + "Clothes are found by the name of the item of the game. Mods are only known for looks of your own character.\n" + WithoutTooltip;
    private const string ReadingMessage = "Nothing yet. Dellow is still reading what your looks wear...";

    private LookSearch? _albumSearch;
    private LookSearch? _friendSearch;
    private LookSearch? _versionSearch;
    private string _versionFilter = string.Empty;

    private LookSearch AlbumSearch
        => _albumSearch ??= new LookSearch(_dellow, DescribeLookAsync);

    private LookSearch FriendSearch
        => _friendSearch ??= new LookSearch(_dellow, DescribeLookAsync);

    private LookSearch VersionSearch
        => _versionSearch ??= new LookSearch(_dellow, DescribeLookAsync);

    /// <summary> The box above the versions of a look. Only there if a look has many of them. </summary>
    private void DrawVersionSearch()
    {
        const int fewVersions = 5;
        if (_glamourerHistory.Entries.Count <= fewVersions)
        {
            _versionFilter = string.Empty;
            return;
        }

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
        ImGui.InputTextWithHint("##VersionSearch", $"Search {_glamourerHistory.Entries.Count} versions by name or clothes...", ref _versionFilter, 100);
        Im.Tooltip.OnHover(SearchTooltip);
        if (_versionFilter.Trim().Length > 0)
            VersionSearch.Read(_glamourerHistory.Entries.ToArray(), entry => (GetVersionKey(entry), default), entry => Task.FromResult<string?>(entry.GlamourerString));
    }

    private bool IsVersionFound(HistoryEntryBase entry)
        => entry is not GlamourerHistoryEntry version || _versionFilter.Trim() is not { Length: > 0 } filter
           || VersionSearch.IsMatch(filter, GetVersionKey(version), version.Description ?? string.Empty);

    private string GetVersionKey(GlamourerHistoryEntry version)
        => $"{_selectedSnapshot?.FullName}|{version.Timestamp}";

    private void ReadAlbumForSearch()
        => AlbumSearch.Read(_snapshotList, (IFileSystemData<Snapshot> item) => (item.Value.FullName, item.Value.ModifiedUtc), async item =>
            (await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(item.Value.FullName).GlamourerHistoryFile).ConfigureAwait(false))
            ?.Entries.LastOrDefault()?.GlamourerString, async item =>
            string.Join('\n', (await JsonUtil.DeserializeStateAsync<SnapshotInfo>(SnapshotPaths.From(item.Value.FullName).SnapshotFile).ConfigureAwait(false))
                ?.SourceMods?.SelectMany(mod => new[] { mod.Name, mod.Author }).Distinct() ?? []));

    /// <summary> The clothes with their dyes and the race of a look. </summary>
    private async Task<string> DescribeLookAsync(string glamourer)
    {
        if (!GlamourerDesignUtil.TryDecodeDesignJson(glamourer, out var design) || design == null)
            return string.Empty;

        var worn = await _snapshotChangedItemService.GetWornItemsAsync(glamourer).ConfigureAwait(false);
        var words = LookCardReader.GetPieces(design, worn, FindDye).SelectMany(piece => piece.Dyes.Select(dye => dye.Name).Prepend(piece.Name));
        if (SnapshotRaceConverter.TryGetRace(glamourer, out var clan, out var female))
            words = words.Append(GetRaceName(clan, female));
        return string.Join('\n', words);
    }
}
