using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;
using Dellow.Common;
using Dellow.Features.Mods;

namespace Dellow.Services.SnapshotManager;

public sealed record SnapshotMixResult(string SnapshotPath, int MissingFileCount);

/// <summary>
/// Combines the outfit of one snapshot with the character of another into a new snapshot. The newest state of both is
/// used, and neither of them is changed.
/// </summary>
public static partial class SnapshotMixer
{
    // The parts of a Glamourer design that belong to the outfit. Materials are the advanced dyes of the equipment.
    private static readonly string[] OutfitDesignKeys = ["Equipment", "Bonus", "Materials"];
    private static readonly string[] AccessoryDesignKeys = ["Ears", "Neck", "Wrists", "RFinger", "LFinger"];

    private enum PathOwner
    {
        /// <summary> Gear and weapons. Only taken from the outfit. </summary>
        Outfit,

        /// <summary> Face, hair, vanilla skin, animations and the like. Only taken from the character. </summary>
        Character,

        /// <summary> Files that gear may need, such as custom body materials. The character takes priority. </summary>
        Shared
    }

    internal sealed record Look(
        SnapshotPaths Paths,
        JObject Design,
        Dictionary<string, string> Files,
        Dictionary<string, string> Swaps,
        MetaDictionary Manipulations,
        CustomizeHistoryEntry? CustomizePlus);

    public static async Task<SnapshotMixResult> CreateAsync(GameRaceData game, string workingDirectory,
        string outfitPath, string characterPath, string name, Action<float>? progress = null)
    {
        var outfit = await ReadLookAsync(outfitPath).ConfigureAwait(false);
        var character = await ReadLookAsync(characterPath).ConfigureAwait(false);
        if (!GlamourerDesignUtil.TryEncodeDesignJson(MixDesigns(outfit.Design, character.Design), out var design))
            throw new InvalidDataException("The combined Glamourer look could not be saved.");

        var files = MixPaths(outfit.Files, character.Files, character.Swaps);
        var swaps = MixPaths(outfit.Swaps, character.Swaps, character.Files);
        var manipulations = MixManipulations(outfit.Manipulations, character.Manipulations);

        var newFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var textures = new LookTextures(outfit, files, swaps, newFiles, game.ReadFile, game.FileExists);
        foreach (var isAccessory in new[] { false, true })
            textures.KeepOutfit(isAccessory);
        textures.KeepBody(character);

        var description =
            $"Outfit from {Path.GetFileName(outfitPath)}, character from {Path.GetFileName(characterPath)}";
        return WriteSnapshot(workingDirectory, name, description, design, files, swaps, manipulations,
            character.CustomizePlus, [outfit.Paths, character.Paths], newFiles, progress);
    }

    /// <summary> Creates a snapshot from parts of others. </summary>
    /// <param name="files"> The content hash for each game path. Loses the ones that are in none of the sources. </param>
    /// <param name="newFiles"> Files that are in none of the sources, by their content hash. </param>
    internal static SnapshotMixResult WriteSnapshot(string workingDirectory, string name, string description,
        string design, Dictionary<string, string> files, Dictionary<string, string> swaps, MetaDictionary manipulations,
        CustomizeHistoryEntry? customizePlus, IReadOnlyList<SnapshotPaths> sources,
        IReadOnlyDictionary<string, byte[]> newFiles, Action<float>? progress)
    {
        var stagingPath = SnapshotStagingUtil.Create(workingDirectory);
        try
        {
            var paths = SnapshotPaths.From(Path.Combine(stagingPath, name));
            Directory.CreateDirectory(paths.FilesDirectory);
            var missingFileCount = CopyFiles(files, sources, newFiles, paths, progress);

            // Without a source actor, saving either character later cannot update the mix by accident.
            var info = SnapshotImportUtil.BuildSnapshotInfo(string.Empty, null,
                manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(manipulations), files, swaps);
            info.SourceMods = SourceModUtil.Collect(files.Values, sources
                .Select(source => JsonUtil.DeserializeAsync<SnapshotInfo>(source.SnapshotFile).GetAwaiter().GetResult())
                .OfType<SnapshotInfo>());

            var glamourerHistory = new GlamourerHistory();
            glamourerHistory.Entries.Add(GlamourerHistoryEntry.Create(design, description, info.CurrentFileMapId,
                customizePlus?.CustomizeData ?? string.Empty));
            var customizeHistory = new CustomizeHistory();
            if (customizePlus != null)
                customizeHistory.Entries.Add(customizePlus);

            if (!JsonUtil.SerializeAll(
                    (glamourerHistory, paths.GlamourerHistoryFile),
                    (customizeHistory, paths.CustomizeHistoryFile),
                    (info, paths.SnapshotFile)))
                throw new IOException("The new snapshot could not be written.");

            var targetPath = Path.Combine(workingDirectory, name);
            Directory.Move(paths.RootPath, targetPath);
            return new SnapshotMixResult(targetPath, missingFileCount);
        }
        finally
        {
            Directory.Delete(stagingPath, true);
        }
    }

    /// <summary> Combines the files and swaps of two looks, each given as one map from game path to its replacement. </summary>
    public static Dictionary<string, string> MixModdedPaths(Dictionary<string, string> outfit,
        Dictionary<string, string> character)
        => MixPaths(outfit, character, []);

    public static bool HasOutfitMods(Dictionary<string, string> paths)
        => paths.Keys.Any(path => GetOwner(path) == PathOwner.Outfit);

    /// <summary>
    /// Whether the characters of two Glamourer states use different gear models. Clans only matter for Hyur, because
    /// Midlanders and Highlanders have their own. False if one of the states cannot be read.
    /// </summary>
    public static bool UseDifferentGearModels(string glamourerString, string otherGlamourerString)
    {
        return GetBody(glamourerString) is { } body && GetBody(otherGlamourerString) is { } other && body != other;

        static (int Race, int Gender, int Clan)? GetBody(string value)
        {
            if (!GlamourerDesignUtil.TryDecodeDesignJson(value, out var design)
                || design?["Customize"] is not JObject customize
                || GetValue(customize, "Race") is not { } race || GetValue(customize, "Gender") is not { } gender
                || GetValue(customize, "Clan") is not { } clan)
                return null;

            const int hyur = 1;
            return (race, gender, race == hyur ? clan : 0);
        }

        static int? GetValue(JObject customize, string key)
            => (customize[key] as JObject)?["Value"]?.Value<int>();
    }

    public static bool TryMixManipulations(string outfit, string character, out string mixed)
    {
        mixed = string.Empty;
        if (!PenumbraMetaCodec.TryParse(outfit, out var outfitManipulations) || outfitManipulations == null
            || !PenumbraMetaCodec.TryParse(character, out var characterManipulations) || characterManipulations == null)
            return false;

        var result = MixManipulations(outfitManipulations, characterManipulations);
        if (result.Count > 0)
            mixed = PenumbraMetaCodec.CompressV1(result);
        return true;
    }

    /// <summary>
    /// Puts one part of a look into the current Glamourer state of a character. The result is applied as a whole,
    /// because Glamourer resets the advanced colors and dyes that a design leaves out.
    /// </summary>
    public static bool TryMixIntoCurrentDesign(string glamourerString, string currentGlamourerString,
        SnapshotLookPart part, out string mixedDesign)
    {
        mixedDesign = string.Empty;
        if (!TryDecode(glamourerString, out var design) || !TryDecode(currentGlamourerString, out var current))
            return false;

        return GlamourerDesignUtil.TryEncodeDesignJson(part == SnapshotLookPart.Outfit
            ? MixDesigns(design, current)
            : MixDesigns(current, design), out mixedDesign);

        static bool TryDecode(string value, out JObject design)
        {
            var isComplete = GlamourerDesignUtil.TryDecodeDesignJson(value, out var decoded)
                             && decoded?["Equipment"] is JObject && decoded["Customize"] is JObject;
            design = decoded ?? [];
            return isComplete;
        }
    }

    /// <param name="entry"> One of the looks that the snapshot has saved, or null for the newest one. </param>
    internal static async Task<Look> ReadLookAsync(string snapshotPath, GlamourerHistoryEntry? entry = null)
    {
        var name = Path.GetFileName(snapshotPath);
        var paths = SnapshotPaths.From(snapshotPath);
        var info = await JsonUtil.DeserializeStateAsync<SnapshotInfo>(paths.SnapshotFile).ConfigureAwait(false)
                   ?? throw new InvalidDataException($"'{name}' could not be read.");
        entry ??= (await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile).ConfigureAwait(false))
            ?.Entries.LastOrDefault();
        var customizeHistory = await JsonUtil.DeserializeStateAsync<CustomizeHistory>(paths.CustomizeHistoryFile)
            .ConfigureAwait(false);

        if (entry == null || !GlamourerDesignUtil.TryDecodeDesignJson(entry.GlamourerString, out var design)
                          || design?["Equipment"] is not JObject || design["Customize"] is not JObject)
            throw new InvalidDataException($"'{name}' has no complete Glamourer look.");

        var fileMapId = entry.FileMapId ?? info.CurrentFileMapId;
        if (!PenumbraMetaCodec.TryParse(FileMapUtil.ResolveManipulation(info, fileMapId), out var manipulations)
            || manipulations == null)
            throw new InvalidDataException($"The mod settings of '{name}' could not be read.");

        return new Look(paths, design, FileMapUtil.ResolveFileMap(info, fileMapId),
            FileMapUtil.ResolveFileSwaps(info, fileMapId), manipulations,
            FindCustomizePlus(entry, customizeHistory));
    }

    private static CustomizeHistoryEntry? FindCustomizePlus(GlamourerHistoryEntry entry, CustomizeHistory? history)
    {
        // Entries from before Customize+ data was stored with the look do not know which profile belongs to them.
        if (entry.CustomizeData == null)
            return history?.Entries.LastOrDefault();
        if (entry.CustomizeData.Length == 0)
            return null;

        return history?.Entries.LastOrDefault(item => item.CustomizeData == entry.CustomizeData)
               ?? new CustomizeHistoryEntry
               {
                   Timestamp = entry.Timestamp,
                   Description = entry.Description,
                   CustomizeData = entry.CustomizeData
               };
    }

    /// <summary>
    /// A look whose outfit has the gear of one look and the accessories of another. Everything else, including weapons,
    /// goes with the gear.
    /// </summary>
    internal static Look MixAccessories(Look gear, Look accessories)
    {
        var design = (JObject)gear.Design.DeepClone();
        ReplaceAccessories("Equipment", key => AccessoryDesignKeys.Contains(key));
        ReplaceAccessories("Materials", IsAccessoryMaterial);

        var manipulations = new MetaDictionary();
        foreach (var (look, isAccessory) in new[] { (gear, false), (accessories, true) })
        {
            foreach (var (id, entry) in look.Manipulations.Imc)
                if (id.ObjectType is ObjectType.Accessory == isAccessory)
                    manipulations.TryAdd(id, entry);
            foreach (var (id, entry) in look.Manipulations.Eqdp)
                if (id.Slot.IsAccessory() == isAccessory)
                    manipulations.TryAdd(id, entry);
            foreach (var (id, entry) in look.Manipulations.Shp)
                if (IsAccessorySlot(id.Slot) == isAccessory)
                    manipulations.TryAdd(id, entry);
            foreach (var (id, entry) in look.Manipulations.Atr)
                if (IsAccessorySlot(id.Slot) == isAccessory)
                    manipulations.TryAdd(id, entry);
        }

        foreach (var (id, entry) in gear.Manipulations.Eqp)
            manipulations.TryAdd(id, entry);
        foreach (var (id, entry) in gear.Manipulations.Est)
            manipulations.TryAdd(id, entry);
        foreach (var (id, entry) in gear.Manipulations.Gmp)
            manipulations.TryAdd(id, entry);
        foreach (var (id, entry) in gear.Manipulations.Rsp)
            manipulations.TryAdd(id, entry);
        foreach (var (id, entry) in gear.Manipulations.Atch)
            manipulations.TryAdd(id, entry);
        foreach (var id in gear.Manipulations.GlobalEqp)
            manipulations.TryAdd(id);

        return gear with
        {
            Design = design,
            Files = MixAccessoryPaths(gear.Files, accessories.Files, gear.Swaps),
            Swaps = MixAccessoryPaths(gear.Swaps, accessories.Swaps, gear.Files),
            Manipulations = manipulations
        };

        void ReplaceAccessories(string section, Func<string, bool> isAccessory)
        {
            if (design[section] is not JObject target)
                design[section] = target = [];
            foreach (var property in target.Properties().Where(property => isAccessory(property.Name)).ToArray())
                property.Remove();
            foreach (var property in (accessories.Design[section] as JObject)?.Properties() ?? [])
                if (isAccessory(property.Name))
                    target[property.Name] = property.Value.DeepClone();
        }
    }

    private static Dictionary<string, string> MixAccessoryPaths(Dictionary<string, string> gear,
        Dictionary<string, string> accessories, Dictionary<string, string> otherGearPaths)
    {
        var result = gear.Where(item => !IsAccessoryPath(item.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, value) in accessories)
            // Accessories can also use textures from anywhere else, which must not change the gear.
            if (IsAccessoryPath(path)
                || (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && !otherGearPaths.ContainsKey(path)))
                result.TryAdd(path, value);
        return result;
    }

    private static bool IsAccessoryPath(string path)
        => path.StartsWith("chara/accessory/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSharedBodyMaterial(string path)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && HumanBodyPathRegex().IsMatch(path)
                                                                      && GetOwner(path) == PathOwner.Shared;

    internal static bool IsOutfitMaterial(string path, bool isAccessory)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && OutfitPathRegex().IsMatch(path)
                                                                      && IsAccessoryPath(path) == isAccessory;

    /// <summary> The keys of advanced dyes are hexadecimal numbers with the slot in the third byte. </summary>
    private static bool IsAccessoryMaterial(string key)
        => uint.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
           && ((value >> 16) & 0xFF) is >= 5 and <= 9;

    internal static bool IsAccessorySlot(HumanSlot slot)
        => slot is HumanSlot.Ears or HumanSlot.Neck or HumanSlot.Wrists or HumanSlot.RFinger or HumanSlot.LFinger;

    internal static JObject MixDesigns(JObject outfit, JObject character)
    {
        var result = (JObject)character.DeepClone();
        foreach (var key in OutfitDesignKeys)
        {
            result.Remove(key);
            if (outfit[key] is { } value)
                result[key] = value.DeepClone();
        }

        return result;
    }

    internal static Dictionary<string, string> MixPaths(Dictionary<string, string> outfit,
        Dictionary<string, string> character, Dictionary<string, string> otherCharacterPaths)
    {
        var result = character
            .Where(item => GetOwner(item.Key) != PathOwner.Outfit)
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, value) in outfit)
        {
            var owner = GetOwner(gamePath);
            // A path is either replaced by a file or swapped, so the character may define it in the other map.
            if (owner == PathOwner.Outfit
                || (owner == PathOwner.Shared && !otherCharacterPaths.ContainsKey(gamePath)))
                result.TryAdd(gamePath, value);
        }

        return result;
    }

    private static PathOwner GetOwner(string gamePath)
    {
        if (OutfitPathRegex().IsMatch(gamePath))
            return PathOwner.Outfit;
        if (HumanBodyPathRegex().IsMatch(gamePath))
            return VanillaBodyFileRegex().IsMatch(gamePath) ? PathOwner.Character : PathOwner.Shared;
        if (gamePath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)
            || gamePath.StartsWith("chara/action/", StringComparison.OrdinalIgnoreCase)
            || FaceTexturePathRegex().IsMatch(gamePath))
            return PathOwner.Character;

        return gamePath.StartsWith("chara/", StringComparison.OrdinalIgnoreCase)
               || gamePath.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase)
            ? PathOwner.Shared
            : PathOwner.Character;
    }

    internal static MetaDictionary MixManipulations(MetaDictionary outfit, MetaDictionary character)
    {
        var result = new MetaDictionary();
        foreach (var (id, entry) in outfit.Imc)
            result.TryAdd(id, entry);
        foreach (var (id, entry) in outfit.Eqp)
            result.TryAdd(id, entry);
        foreach (var (id, entry) in outfit.Eqdp)
            result.TryAdd(id, entry);
        foreach (var (id, entry) in outfit.Gmp)
            result.TryAdd(id, entry);
        foreach (var (id, entry) in outfit.Atch)
            result.TryAdd(id, entry);
        foreach (var id in outfit.GlobalEqp)
            result.TryAdd(id);

        // Racial scaling belongs to the character.
        foreach (var (id, entry) in character.Rsp)
            result.TryAdd(id, entry);

        foreach (var (look, isOutfit) in new[] { (outfit, true), (character, false) })
        {
            foreach (var (id, entry) in look.Est)
                if (id.Slot is EstType.Body or EstType.Head == isOutfit)
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Shp)
                if (BelongsTo(id.Slot, isOutfit))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Atr)
                if (BelongsTo(id.Slot, isOutfit))
                    result.TryAdd(id, entry);
        }

        return result;

        // Unknown means that it applies to all slots.
        static bool BelongsTo(HumanSlot slot, bool isOutfit)
            => slot == HumanSlot.Unknown || slot is HumanSlot.Hair or HumanSlot.Face or HumanSlot.Ear != isOutfit;
    }

    private static int CopyFiles(Dictionary<string, string> files, IReadOnlyList<SnapshotPaths> sources,
        IReadOnlyDictionary<string, byte[]> newFiles, SnapshotPaths target, Action<float>? progress)
    {
        var missing = 0;
        foreach (var (gamePath, hash) in files.ToArray().WithProgress(progress))
        {
            if (newFiles.TryGetValue(hash, out var content))
            {
                if (target.FindAnyExistingHashedFilePath(hash) == null)
                    File.WriteAllBytes(target.GetPreferredHashedFilePath(hash, gamePath), content);
                continue;
            }

            // Files are named after their content, so it does not matter which snapshot a shared one comes from.
            var source = sources.Select(paths => paths.FindAnyExistingHashedFilePath(hash))
                .FirstOrDefault(path => path != null);
            if (source == null)
            {
                files.Remove(gamePath);
                missing++;
                continue;
            }

            if (target.FindAnyExistingHashedFilePath(hash) == null)
                File.Copy(source, target.GetPreferredHashedFilePath(hash, gamePath));
        }

        return missing;
    }

    [GeneratedRegex(@"^chara/(equipment|accessory|weapon|monster|demihuman)/|^chara/human/c\d{4}/skeleton/(met|top)/",
        RegexOptions.IgnoreCase)]
    private static partial Regex OutfitPathRegex();

    // Eyes and face paint are the same files for every race.
    [GeneratedRegex("^chara/common/texture/(eye|decal_face)/", RegexOptions.IgnoreCase)]
    private static partial Regex FaceTexturePathRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/body/", RegexOptions.IgnoreCase)]
    private static partial Regex HumanBodyPathRegex();

    // Such as mt_c0201b0001_a.mtrl and c0201b0001_base.tex. Body mods use other suffixes for their own materials.
    [GeneratedRegex(@"/(--)?(mt_)?c\d{4}b\d{4}(_a\.mtrl|(_a)?_(base|norm|mask|id|d|n|s|m)\.tex|_[a-z]{3}\.mdl)$",
        RegexOptions.IgnoreCase)]
    internal static partial Regex VanillaBodyFileRegex();
}
