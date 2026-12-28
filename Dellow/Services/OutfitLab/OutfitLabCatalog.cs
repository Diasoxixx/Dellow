using Dellow.Services.LookTools;
using Dellow.Features.Mods;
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
    IReadOnlyDictionary<RaceConversionParts, string> Pieces, IReadOnlyDictionary<RaceConversionParts, string> Mods);

/// <summary> Lists the pieces of all snapshots, by their newest looks. </summary>
public sealed class OutfitLabCatalog(ISnapshotChangedItemService changedItemService)
{
    private const int LooksAtOnce = 4;

    // Reading a look again is only needed after something was saved to it.
    private readonly Dictionary<string, (DateTime Time, OutfitLabSource? Source)> _known =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Snapshots without a complete look are left out. Only for one thread at a time. </summary>
    public async Task<IReadOnlyList<OutfitLabSource>> ReadAsync(IReadOnlyList<string> snapshotPaths)
    {
        var times = snapshotPaths.Select(path =>
        {
            var paths = SnapshotPaths.From(path);
            var (lookTime, infoTime) = (File.GetLastWriteTimeUtc(paths.GlamourerHistoryFile), File.GetLastWriteTimeUtc(paths.SnapshotFile));
            return lookTime > infoTime ? lookTime : infoTime;
        }).ToArray();

        // The first time, this is the whole album. Only a few at once, to leave something for the game.
        var changed = Enumerable.Range(0, times.Length)
            .Where(i => !_known.TryGetValue(snapshotPaths[i], out var known) || known.Time != times[i]).ToArray();
        var read = new OutfitLabSource?[times.Length];
        await Parallel.ForEachAsync(changed, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, LooksAtOnce) },
            async (i, _) => read[i] = await TryReadAsync(snapshotPaths[i], SnapshotPaths.From(snapshotPaths[i])).ConfigureAwait(false)).ConfigureAwait(false);
        foreach (var i in changed)
            _known[snapshotPaths[i]] = (times[i], read[i]);
        return snapshotPaths.Select(path => _known[path].Source).OfType<OutfitLabSource>().ToList();
    }

    private async Task<OutfitLabSource?> TryReadAsync(string path, SnapshotPaths paths)
    {
        try
        {
            var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).ConfigureAwait(false);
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
            var hairstyle = SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.Hairstyle);
            pieces[RaceConversionParts.Hair] = $"Hairstyle {hairstyle}";
            if (SnapshotRaceConverter.HasTail(clan))
                pieces[RaceConversionParts.Tail] =
                    $"Tail {SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.TailShape)}";

            var mods = await ReadModsAsync(paths.SnapshotFile, $"/obj/hair/h{hairstyle:D4}/").ConfigureAwait(false);
            // Mods have better names for hair and tails than the numbers of the game.
            foreach (var part in new[] { RaceConversionParts.Hair, RaceConversionParts.Tail })
                if (pieces.TryGetValue(part, out var number) && mods.TryGetValue(part, out var mod))
                    pieces[part] = $"{mod} ({number})";
            pieces[RaceConversionParts.Eyes] = mods.GetValueOrDefault(RaceConversionParts.Eyes) ?? "Their eyes";
            pieces[RaceConversionParts.Makeup] = mods.GetValueOrDefault(RaceConversionParts.Makeup)
                                                 ?? (SnapshotRaceConverter.ReadCustomize(customize, CustomizeIndex.FacePaint) is var paint and not 0
                                                     ? $"Face paint {paint & 0x7F}"
                                                     : "Their makeup");
            pieces[RaceConversionParts.Tattoos] = mods.GetValueOrDefault(RaceConversionParts.Tattoos) ?? "Their skin";
            return new OutfitLabSource(path, Path.GetFileName(path), SnapshotRaceConverter.GetGenderRace(clan, female),
                pieces, mods);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Outfit lab] Could not read '{path}': {ex}");
            return null;
        }
    }

    /// <summary> The names of the mods that the models of the current look are from, as far as they were saved with it. </summary>
    private static async Task<Dictionary<RaceConversionParts, string>> ReadModsAsync(string file, string hairFolder)
    {
        var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(file).ConfigureAwait(false);
        if (info == null)
            return [];

        // The list of mods also has files of older looks.
        var models = info.FileReplacements.Where(item => item.Key.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
                                                         || SkinPaint.GetPart(item.Key) != RaceConversionParts.None)
            .Select(item => (Part: GetPart(item.Key, hairFolder), Key: SourceModUtil.GetKey(item.Value, item.Key)))
            .Where(item => item.Part != RaceConversionParts.None).ToArray();
        return models.SelectMany(model => info.SourceMods.Where(mod => mod.Files.Contains(model.Key))
                .Select(mod => (model.Part, mod.Name)))
            .Distinct().GroupBy(item => item.Part, item => item.Name)
            .ToDictionary(group => group.Key, group => string.Join(", ", group));
    }

    private static RaceConversionParts GetPart(string model, string hairFolder)
    {
        if (SkinPaint.GetPart(model) is var paint and not RaceConversionParts.None)
            return paint;
        if (model.Contains("/obj/hair/", StringComparison.OrdinalIgnoreCase))
            return model.Contains(hairFolder, StringComparison.OrdinalIgnoreCase)
                ? RaceConversionParts.Hair
                : RaceConversionParts.None;
        if (model.Contains("/obj/tail/", StringComparison.OrdinalIgnoreCase))
            return RaceConversionParts.Tail;
        if (model.StartsWith("chara/accessory/", StringComparison.OrdinalIgnoreCase))
            return RaceConversionParts.Accessories;
        if (model.StartsWith("chara/weapon/", StringComparison.OrdinalIgnoreCase))
            return RaceConversionParts.Weapons;
        if (!model.StartsWith("chara/equipment/", StringComparison.OrdinalIgnoreCase))
            return RaceConversionParts.None;

        return Path.GetFileNameWithoutExtension(model).Split('_')[^1].ToLowerInvariant() switch
        {
            "met" => RaceConversionParts.Head,
            "top" => RaceConversionParts.Body,
            "glv" => RaceConversionParts.Hands,
            "dwn" => RaceConversionParts.Legs,
            "sho" => RaceConversionParts.Feet,
            _ => RaceConversionParts.None
        };
    }
}
