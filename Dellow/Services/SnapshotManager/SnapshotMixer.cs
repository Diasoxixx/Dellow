using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;
using Dellow.Services.MaterialFixes;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.Meta;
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
        CustomizeHistoryEntry? CustomizePlus)
    {
        /// <summary> Files that are not in the snapshot, by their content hash. </summary>
        public IReadOnlyDictionary<string, byte[]> NewFiles { get; init; } = new Dictionary<string, byte[]>();

        /// <summary> Other snapshots that some of the files are in. </summary>
        public IReadOnlyList<SnapshotPaths> OtherPaths { get; init; } = [];

        /// <summary> Files that are in no snapshot, such as those of a mod. Has the full path for what stands for each of them instead of a hash. </summary>
        public IReadOnlyDictionary<string, string> OtherFiles { get; init; } = new Dictionary<string, string>();

        public bool HasFile(string hash)
            => NewFiles.ContainsKey(hash) || FindFile(hash) != null;

        public byte[]? ReadFile(string hash)
            => NewFiles.GetValueOrDefault(hash) ?? (FindFile(hash) is { } path ? File.ReadAllBytes(path) : null);

        /// <summary> Where a file of one of the snapshots is, or null. </summary>
        public string? FindFile(string hash)
            => OtherFiles.GetValueOrDefault(hash)
               ?? OtherPaths.Prepend(Paths).Select(paths => paths.FindAnyExistingHashedFilePath(hash)).FirstOrDefault(path => path != null)
               ?? FoundFiles.Find(hash);
    }

    /// <param name="parts"> The pieces to take from the outfit. The character keeps their own for the others. </param>
    public static async Task<SnapshotMixResult> CreateAsync(GameRaceData game, string workingDirectory,
        string outfitPath, string characterPath, string name, RaceConversionParts parts, SkeletonLibrary? skeletons = null,
        Action<float>? progress = null)
    {
        var outfit = await ReadCompleteLookAsync(outfitPath).ConfigureAwait(false);
        var character = await ReadCompleteLookAsync(characterPath).ConfigureAwait(false);
        var newFiles = new NewFiles();
        var (mix, _) = PutOn(game, outfit, character, parts, newFiles);
        var whole = mix with { NewFiles = newFiles, OtherPaths = [outfit.Paths] };
        ExtraBones.Keep(game, skeletons, outfit, character, whole, newFiles);
        // Mods can say that a race has a model of its own, also for the body under the gear, but the looks may not have it.
        GearSettings.RemoveMissingModels(mix.Manipulations, new LookFiles(game, whole).HasContent);
        if (!GlamourerDesignUtil.TryEncodeDesignJson(mix.Design, out var design))
            throw new InvalidDataException("The combined Glamourer look could not be saved.");

        var description =
            $"Outfit from {Path.GetFileName(outfitPath)}, character from {Path.GetFileName(characterPath)}";
        return WriteSnapshot(workingDirectory, name, description, design, mix.Files, mix.Swaps, mix.Manipulations,
            mix.CustomizePlus, [outfit.Paths, character.Paths], newFiles, progress);
    }

    /// <summary> Creates a snapshot from a single version of another one. </summary>
    public static async Task<SnapshotMixResult> SplitOffAsync(string workingDirectory, string snapshotPath, GlamourerHistoryEntry entry,
        string name, Action<float>? progress = null)
    {
        var look = await ReadCompleteLookAsync(snapshotPath, entry).ConfigureAwait(false);
        var description = string.IsNullOrWhiteSpace(entry.Description) ? $"From {Path.GetFileName(snapshotPath)}" : entry.Description;
        return WriteSnapshot(workingDirectory, name, description, entry.GlamourerString, look.Files, look.Swaps, look.Manipulations,
            look.CustomizePlus, [look.Paths], new NewFiles(), progress);
    }

    /// <summary> Creates a snapshot from parts of others. </summary>
    /// <param name="files"> The content hash for each game path. Loses the ones that are in none of the sources. </param>
    /// <param name="newFiles"> Files that are in none of the sources, by their content hash. </param>
    internal static SnapshotMixResult WriteSnapshot(string workingDirectory, string name, string description,
        string design, Dictionary<string, string> files, Dictionary<string, string> swaps, MetaDictionary manipulations,
        CustomizeHistoryEntry? customizePlus, IReadOnlyList<SnapshotPaths> sources,
        NewFiles newFiles, Action<float>? progress)
    {
        var stagingPath = SnapshotStagingUtil.Create(workingDirectory);
        try
        {
            var paths = SnapshotPaths.From(Path.Combine(stagingPath, name));
            Directory.CreateDirectory(paths.FilesDirectory);
            var missingFileCount = CopyFiles(files, sources, newFiles, paths, progress);
            if (missingFileCount > 0)
            {
                // Without its file, a model of a mod would leave a hole where the game has one of its own.
                manipulations = manipulations.Clone();
                GearSettings.RemoveMissingModels(manipulations,
                    path => files.ContainsKey(path) || swaps.ContainsKey(path) || Svc.Data.FileExists(path));
            }

            // Without a source actor, saving either character later cannot update the mix by accident.
            var info = SnapshotImportUtil.BuildSnapshotInfo(string.Empty, null,
                manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(manipulations), files, swaps);
            info.SourceMods = SourceModUtil.Collect(files.Values, sources
                .Select(source => JsonUtil.DeserializeAsync<SnapshotInfo>(source.SnapshotFile).GetAwaiter().GetResult())
                .OfType<SnapshotInfo>(), newFiles.Originals);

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
                throw new IOException("The new look could not be written.");

            var targetPath = Path.Combine(workingDirectory, name);
            Directory.Move(paths.RootPath, targetPath);
            return new SnapshotMixResult(targetPath, missingFileCount);
        }
        finally
        {
            SnapshotStagingUtil.Delete(stagingPath);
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

    /// <summary>
    /// The same design without advanced dyes. Glamourer keeps the ones that a design does not mention when it is applied
    /// like a change of the user, so the ones that are there now have to be taken back by the design.
    /// </summary>
    public static string TakeOffDyes(string design, string currentDesign, out bool hasDyes)
    {
        hasDyes = false;
        if (!GlamourerDesignUtil.TryDecodeDesignJson(design, out var result) || result == null)
            return design;

        hasDyes = result["Materials"] is JObject { HasValues: true };
        var removals = new JObject();
        if (GlamourerDesignUtil.TryDecodeDesignJson(currentDesign, out var current) && current?["Materials"] is JObject oldDyes)
        {
            foreach (var (key, value) in oldDyes)
            {
                if (value is not JObject oldDye)
                    continue;

                var removal = (JObject)oldDye.DeepClone();
                removal["Enabled"] = true;
                removal["Revert"] = true;
                removals[key] = removal;
            }
        }

        result["Materials"] = removals;
        return GlamourerDesignUtil.TryEncodeDesignJson(result, out var encoded) ? encoded : design;
    }

    /// <summary> How many advanced dyes a design has, and how many of them a character does not have. </summary>
    public static (int Count, int Missing) CompareDyes(string design, string currentDesign)
    {
        // The game saves these numbers with less precision.
        const float tolerance = 0.02f;
        var current = Read(currentDesign);
        var wanted = Read(design).Properties().Where(dye => dye.Value is JObject value
                                                            && value.Value<bool?>("Enabled") == true
                                                            && value.Value<bool?>("Revert") != true).ToList();
        return (wanted.Count, wanted.Count(dye => current[dye.Name] is not JObject value || !IsSame((JObject)dye.Value, value)));

        static JObject Read(string value)
            => value.Length > 0 && GlamourerDesignUtil.TryDecodeDesignJson(value, out var result)
               && result?["Materials"] is JObject dyes ? dyes : [];

        static bool IsSame(JObject dye, JObject other)
            => new[] { "DiffuseR", "DiffuseG", "DiffuseB", "EmissiveR", "EmissiveG", "EmissiveB" }
                .All(name => Math.Abs((dye.Value<float?>(name) ?? 0f) - (other.Value<float?>(name) ?? 0f)) <= tolerance);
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

        var files = FileMapUtil.ResolveFileMap(info, fileMapId);
        var swaps = FileMapUtil.ResolveFileSwaps(info, fileMapId);
        MaterialFixStore.Apply(paths, files, swaps);
        return new Look(paths, design, files, swaps, manipulations,
            FindCustomizePlus(entry, customizeHistory));
    }

    /// <summary> Also finds something for the files that are missing, for a new look or mod. The result must not be saved in the look itself. </summary>
    /// <param name="entry"> One of the looks that the snapshot has saved, or null for the newest one. </param>
    internal static async Task<Look> ReadCompleteLookAsync(string snapshotPath, GlamourerHistoryEntry? entry = null)
    {
        var look = await ReadLookAsync(snapshotPath, entry).ConfigureAwait(false);
        LookCompleter.Shared?.AddMissingFiles(snapshotPath, look.Files, look.Swaps.Keys);
        return look;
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

    private static bool IsAccessoryPath(string path)
        => path.StartsWith("chara/accessory/", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSharedBodyMaterial(string path)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && HumanBodyPathRegex().IsMatch(path)
                                                                      && GetOwner(path) == PathOwner.Shared;

    internal static bool IsOutfitMaterial(string path, bool isAccessory)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && OutfitPathRegex().IsMatch(path)
                                                                      && IsAccessoryPath(path) == isAccessory;

    /// <summary> Models name most materials relative to their own folder, but some mods use the full path. </summary>
    internal static bool IsFullPath(string materialName)
        => materialName.StartsWith("chara/", StringComparison.OrdinalIgnoreCase);

    private static JObject MixDesigns(JObject outfit, JObject character)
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

    private static Dictionary<string, string> MixPaths(Dictionary<string, string> outfit,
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

    private static MetaDictionary MixManipulations(MetaDictionary outfit, MetaDictionary character)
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
        }

        AddShapes(result, outfit, character, RaceConversionParts.Outfit);
        return result;
    }

    /// <summary>
    /// Adds the shapes and attributes of two looks. Settings can be for all slots at once. Those become one for each slot of
    /// their look, or they would also change what is from the other one.
    /// </summary>
    /// <param name="parts"> The pieces that are from the outfit. </param>
    private static void AddShapes(MetaDictionary result, MetaDictionary outfit, MetaDictionary character, RaceConversionParts parts)
    {
        // If both looks have the same settings for all slots, they can stay as they are.
        var sharedShapes = FindShared(outfit.Shp.Where(item => item.Key.Slot == HumanSlot.Unknown).ToDictionary(),
            character.Shp.Where(item => item.Key.Slot == HumanSlot.Unknown).ToDictionary(), id => id.Shape);
        var sharedAttributes = FindShared(outfit.Atr.Where(item => item.Key.Slot == HumanSlot.Unknown).ToDictionary(),
            character.Atr.Where(item => item.Key.Slot == HumanSlot.Unknown).ToDictionary(), id => id.Attribute);
        foreach (var (look, isOutfit) in new[] { (outfit, true), (character, false) })
        {
            foreach (var (id, entry) in look.Shp)
                if (id.Slot == HumanSlot.Unknown ? sharedShapes.Contains(id.Shape) : IsFromOutfit(id.Slot, parts) == isOutfit)
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Atr)
                if (id.Slot == HumanSlot.Unknown ? sharedAttributes.Contains(id.Attribute) : IsFromOutfit(id.Slot, parts) == isOutfit)
                    result.TryAdd(id, entry);
        }

        // Settings for a single slot win against those for all of them, so these come last.
        foreach (var (look, isOutfit) in new[] { (outfit, true), (character, false) })
            foreach (var slot in ShapeSlots.Where(slot => IsFromOutfit(slot, parts) == isOutfit))
            {
                foreach (var (id, entry) in look.Shp)
                    if (id.Slot == HumanSlot.Unknown && !sharedShapes.Contains(id.Shape) && id with { Slot = slot } is var single && single.Validate())
                        result.TryAdd(single, entry);
                foreach (var (id, entry) in look.Atr)
                    if (id.Slot == HumanSlot.Unknown && !sharedAttributes.Contains(id.Attribute))
                        result.TryAdd(id with { Slot = slot }, entry);
            }

        return;

        static HashSet<ShapeAttributeString> FindShared<TKey, TEntry>(Dictionary<TKey, TEntry> first, Dictionary<TKey, TEntry> second,
            Func<TKey, ShapeAttributeString> getName) where TKey : notnull
        {
            var result = first.Keys.Concat(second.Keys).Select(getName).ToHashSet();
            result.ExceptWith(first.Except(second).Concat(second.Except(first)).Select(item => getName(item.Key)));
            return result;
        }
    }

    // All models of a character that mods can have shapes and attributes for.
    internal static readonly HumanSlot[] ShapeSlots =
    [
        HumanSlot.Head, HumanSlot.Body, HumanSlot.Hands, HumanSlot.Legs, HumanSlot.Feet, HumanSlot.Ears, HumanSlot.Neck,
        HumanSlot.Wrists, HumanSlot.RFinger, HumanSlot.LFinger, HumanSlot.Glasses, HumanSlot.Hair, HumanSlot.Face, HumanSlot.Ear
    ];

    /// <summary> Whether the model in a slot is from the outfit, if only these pieces are. </summary>
    internal static bool IsFromOutfit(HumanSlot slot, RaceConversionParts parts)
        => slot switch
        {
            HumanSlot.Hair or HumanSlot.Face or HumanSlot.Ear => false,
            HumanSlot.Glasses => parts.HasFlag(RaceConversionParts.Head),
            _ => (GetPart(slot) & parts) != 0
        };

    private static int CopyFiles(Dictionary<string, string> files, IReadOnlyList<SnapshotPaths> sources,
        NewFiles newFiles, SnapshotPaths target, Action<float>? progress)
    {
        var missing = 0;
        // Looking for each file on its own would search the whole folder every time.
        var existing = sources.SelectMany(paths => SnapshotBlobUtil.FindAllManagedBlobPaths(paths.FilesDirectory))
            .DistinctBy(file => file.BlobId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(file => file.BlobId, file => file.Path, StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, hash) in files.ToArray().WithProgress(progress))
        {
            if (newFiles.TryGetValue(hash, out var content))
            {
                if (written.Add(hash))
                    File.WriteAllBytes(target.GetPreferredHashedFilePath(hash, gamePath), content);
                continue;
            }

            // Files are named after their content, so it does not matter which snapshot a shared one comes from.
            if (!existing.TryGetValue(hash, out var source))
            {
                // What stands in for a missing file can change or go away, so the look needs its own copy.
                if (FoundFiles.Find(hash) is { } found)
                {
                    if (written.Add(hash))
                        File.Copy(found, target.GetPreferredHashedFilePath(hash, gamePath));
                    continue;
                }

                files.Remove(gamePath);
                missing++;
                continue;
            }

            // Looks never change their files, so both can show the same one. Not every disk can do that.
            if (written.Add(hash) && target.GetPreferredHashedFilePath(hash, gamePath) is var path && !SharedLookFiles.TryShare(source, path))
                File.Copy(source, path);
        }

        ReshapedGear.Remember(newFiles.Bodies.Where(item => written.Contains(item.Key)));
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
