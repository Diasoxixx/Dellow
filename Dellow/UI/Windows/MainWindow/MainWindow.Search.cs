using Dellow.Common;
using Dellow.Services.LookCards;
using Dellow.Services.RaceConversion;
using Luna;

namespace Dellow.UI.Windows;

/// <summary> The search in the album and on the Friends page. </summary>
public partial class MainWindow
{
    private const string SearchTooltip = "Also finds clothes, dyes and races, such as \"red dress\" or \"miqo'te\".\nClothes are found by the name of the item of the game, not of the mod.";
    private const string AlbumSearchTooltip = "Also finds clothes, dyes, races, your notes, and the mods with their creators, such as \"red dress\" or \"miqo'te\".\n"
                                              + "Clothes are found by the name of the item of the game. Mods are only known for looks of your own character.";
    private const string ReadingMessage = "Nothing yet. Dellow is still reading what your looks wear...";

    private LookSearch? _albumSearch;
    private LookSearch? _friendSearch;

    private LookSearch AlbumSearch
        => _albumSearch ??= new LookSearch(_dellow, DescribeLookAsync);

    private LookSearch FriendSearch
        => _friendSearch ??= new LookSearch(_dellow, DescribeLookAsync);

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
