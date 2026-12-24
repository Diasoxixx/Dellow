using Dellow.Common;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.Services.OutfitLab;

/// <summary> What a snapshot has to offer for an outfit. </summary>
/// <param name="Pieces"> The names of what it wears in each part. Parts without anything are left out. </param>
public sealed record OutfitLabSource(string Path, string Name, GenderRace Race,
    IReadOnlyDictionary<RaceConversionParts, string> Pieces);

/// <summary> Lists the pieces of all snapshots, by their newest looks. </summary>
public sealed class OutfitLabCatalog(ISnapshotChangedItemService changedItemService)
{
    // Reading a look again is only needed after something was saved to it.
    private readonly Dictionary<string, (DateTime Time, OutfitLabSource? Source)> _known =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Snapshots without a complete look are left out. Only for one thread at a time. </summary>
    public async Task<IReadOnlyList<OutfitLabSource>> ReadAsync(IReadOnlyList<string> snapshotPaths)
    {
        var result = new List<OutfitLabSource>();
        foreach (var path in snapshotPaths)
        {
            var file = SnapshotPaths.From(path).GlamourerHistoryFile;
            var time = File.GetLastWriteTimeUtc(file);
            if (!_known.TryGetValue(path, out var known) || known.Time != time)
                _known[path] = known = (time, await TryReadAsync(path, file).ConfigureAwait(false));
            if (known.Source != null)
                result.Add(known.Source);
        }

        return result;
    }

    private async Task<OutfitLabSource?> TryReadAsync(string path, string file)
    {
        try
        {
            var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(file).ConfigureAwait(false);
            if (history?.Entries.LastOrDefault()?.GlamourerString is not { } look
                || !SnapshotRaceConverter.TryGetRace(look, out var clan, out var female)
                || !GlamourerDesignUtil.TryDecodeDesignJson(look, out var design))
                return null;

            var pieces = new Dictionary<RaceConversionParts, string>();
            var worn = await changedItemService.GetWornItemsAsync(look).ConfigureAwait(false);
            foreach (var group in worn.Where(item => item.Value.Id.Id != 0)
                         .OrderBy(item => item.Key == WornItem.GlassesSlot ? 1 : 0).ThenBy(item => item.Key)
                         .GroupBy(item => item.Key == WornItem.GlassesSlot
                             ? RaceConversionParts.Head
                             : SnapshotMixer.GetPart(item.Key)))
                pieces[group.Key] = string.Join(", ", group.Select(item => item.Value.Name).Distinct());
            pieces.Remove(RaceConversionParts.None);

            var customize = (Newtonsoft.Json.Linq.JObject)design!["Customize"]!;
            pieces[RaceConversionParts.Hair] =
                $"Hairstyle {SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.Hairstyle)}";
            if (SnapshotRaceConverter.HasTail(clan))
                pieces[RaceConversionParts.Tail] =
                    $"Tail {SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.TailShape)}";
            return new OutfitLabSource(path, Path.GetFileName(path), SnapshotRaceConverter.GetGenderRace(clan, female),
                pieces);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Outfit lab] Could not read '{path}': {ex}");
            return null;
        }
    }
}
