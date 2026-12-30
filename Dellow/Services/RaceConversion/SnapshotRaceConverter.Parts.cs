using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

public sealed partial class SnapshotRaceConverter
{
    private const string PartsName = "Converted parts";

    /// <summary> Converts only some parts of a look, to make a mod of them. </summary>
    /// <param name="folder"> A temporary folder that gets the files. </param>
    /// <param name="chosen"> The parts, as they are in the look. </param>
    /// <param name="options"> Its parts are ignored. Only the race is taken from its wearer, and whether ears fit to them. </param>
    /// <param name="version"> One of the looks that the source has saved, or null for the newest one. </param>
    /// <exception cref="InvalidOperationException"> None of the parts could be converted. </exception>
    public static async Task<RacePartsResult> CreatePartsAsync(GameRaceData game, string folder, string sourcePath,
        IReadOnlyCollection<RacePart> chosen, RaceConversionOptions options, SkeletonLibrary? skeletons = null, Action<float>? progress = null,
        GlamourerHistoryEntry? version = null)
    {
        const float convertPart = 0.8f;
        var original = AddModelSettings(game, await SnapshotMixer.ReadCompleteLookAsync(sourcePath, version).ConfigureAwait(false));
        var character = options.WearerPath == null ? null : await SnapshotMixer.ReadCompleteLookAsync(options.WearerPath).ConfigureAwait(false);
        var (clan, female) = character == null ? (options.Clan, options.Female) : GetClan(character.Design);
        if (GetGenderRace(original.Design) == GetGenderRace(clan, female))
            throw new InvalidOperationException("The look already has this race and gender.");

        var broken = RacePartsMod.FindBroken(game, original, chosen);
        chosen = chosen.Except(broken.Select(item => item.Part)).ToArray();
        if (chosen.Count == 0 && broken.Count > 0)
            throw new InvalidOperationException(string.Join('\n', broken.Select(item => item.Problem)));

        var (source, neededHashes) = RacePartsMod.RemoveOthers(game, original, chosen);
        var newFiles = new NewFiles();
        var converter = Convert(game, source, null,
            options with { Clan = clan, Female = female, WearerPath = null, Parts = RacePartsMod.GetConversionParts(chosen) }, newFiles, skeletons,
            value => progress?.Invoke(value * convertPart), character,
            // A mod has no Customize+ profile, and nothing of what changes the size of the character.
            character == null ? CustomizePlusUtil.GetProfileJson(original.CustomizePlus) : GetLostProfile(original, character),
            character == null
                ? new TailSize.Owner(new MetaDictionary(), clan, female, GetTailOwner(original.Design, original.Manipulations).Length)
                : GetTailOwner(character.Design, character.Manipulations));
        converter._problems.InsertRange(0, broken.Select(item => item.Problem));
        if (!GlamourerDesignUtil.TryEncodeDesignJson(converter._design, out var design))
            throw new InvalidDataException("The converted Glamourer look could not be saved.");

        var files = converter._files.Where(file => RacePartsMod.MayBeNeeded(file.Key, file.Value, neededHashes, newFiles))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(folder);
        var written = SnapshotMixer.WriteSnapshot(folder, PartsName, string.Empty, design, files, converter._swaps, converter._manipulations, null,
            [original.Paths], newFiles, value => progress?.Invoke(convertPart + value * (1f - convertPart)));

        var result = await SnapshotMixer.ReadLookAsync(written.SnapshotPath).ConfigureAwait(false);
        var selection = RacePartsMod.Select(game, original, result, chosen);
        if (selection.Made.Count == 0)
            throw new InvalidOperationException(converter._problems.Count == 0
                ? "There is nothing to convert in what you chose."
                : string.Join('\n', converter._problems));

        return CreateResult(written.SnapshotPath, design, (JObject)result.Design["Customize"]!, selection, broken,
            new RaceConversionResult(written.MissingFileCount, converter._reshapedCount, converter._reusedCount, converter._refinedCount,
                converter._problems));
    }

    /// <summary> Takes some parts of a look as they are, so that a mod of converted ones also works for the original race. </summary>
    /// <param name="folder"> A temporary folder that gets the files. </param>
    /// <exception cref="InvalidOperationException"> There is nothing to take. </exception>
    public static async Task<RacePartsResult> KeepPartsAsync(GameRaceData game, string folder, string sourcePath,
        IReadOnlyCollection<RacePart> chosen, Action<float>? progress = null, GlamourerHistoryEntry? version = null)
    {
        var look = AddModelSettings(game, await SnapshotMixer.ReadCompleteLookAsync(sourcePath, version).ConfigureAwait(false));
        var broken = RacePartsMod.FindBroken(game, look, chosen);
        var selection = RacePartsMod.Select(game, look, look, chosen.Except(broken.Select(item => item.Part)).ToArray());
        if (selection.Made.Count == 0)
            throw new InvalidOperationException(broken.Count == 0
                ? "The look does not show what you chose."
                : string.Join('\n', broken.Select(item => item.Problem)));
        if (!GlamourerDesignUtil.TryEncodeDesignJson(look.Design, out var design))
            throw new InvalidDataException("The Glamourer look could not be saved.");

        Directory.CreateDirectory(folder);
        var written = SnapshotMixer.WriteSnapshot(folder, PartsName, string.Empty, design, selection.Files, selection.Swaps,
            selection.Manipulations, null, [look.Paths], new NewFiles(), progress);
        return CreateResult(written.SnapshotPath, design, (JObject)look.Design["Customize"]!, selection, broken,
            new RaceConversionResult(written.MissingFileCount, 0, 0, 0, broken.Select(item => item.Problem).ToArray()));
    }

    private static RacePartsResult CreateResult(string snapshotPath, string design, JObject customize, RacePartsMod.Selection selection,
        IReadOnlyList<(RacePart Part, string Problem)> broken, RaceConversionResult conversion)
        => new(snapshotPath, selection.Files, selection.Swaps,
            selection.Manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(selection.Manipulations), design, conversion,
            selection.Made.Any(part => part.Kind == RacePartKind.Hair) ? ReadCustomize(customize, CustomizeIndex.Hairstyle) : null,
            selection.Made.Any(part => part.Kind == RacePartKind.Tail) ? ReadCustomize(customize, CustomizeIndex.TailShape) : null,
            selection.Made, [.. broken.Select(item => item.Part.Name), .. selection.LeftOut], selection.BoneNote);
}
