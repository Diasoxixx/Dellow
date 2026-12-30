using Dellow.Features.Pmp;
using Dellow.Services.RaceConversion;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.SnapshotManager;

public static partial class SnapshotMixer
{
    internal static RaceConversionParts GetPart(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head => RaceConversionParts.Head,
            EquipSlot.Body => RaceConversionParts.Body,
            EquipSlot.Hands => RaceConversionParts.Hands,
            EquipSlot.Legs => RaceConversionParts.Legs,
            EquipSlot.Feet => RaceConversionParts.Feet,
            EquipSlot.MainHand or EquipSlot.OffHand => RaceConversionParts.Weapons,
            _ => slot.IsAccessory() ? RaceConversionParts.Accessories : RaceConversionParts.None
        };

    internal static RaceConversionParts GetPart(HumanSlot slot)
        => GetPart(slot.ToEquipSlot());

    /// <summary> Puts pieces of the outfit of one look on the character of another. </summary>
    /// <param name="parts"> The pieces to take from the outfit. The character keeps their own for the others. </param>
    /// <param name="newFiles"> Gets the changed files by their content hash. </param>
    /// <returns>
    /// The combined look, and the outfit that it was made with. Some of its materials may have moved to other paths,
    /// because the character still needs their own there.
    /// </returns>
    internal static (Look Result, Look Outfit) PutOn(GameRaceData game, Look outfit, Look character,
        RaceConversionParts parts, NewFiles newFiles)
    {
        parts &= RaceConversionParts.Outfit;
        outfit = LookFiles.AddModelSettings(game, outfit, SnapshotRaceConverter.GetGenderRace(outfit.Design));
        character = LookFiles.AddModelSettings(game, character, SnapshotRaceConverter.GetGenderRace(character.Design));
        // A file that is only listed must not stand in the way of one that is there. The same goes for skin without its textures.
        var (outfitPaths, characterPaths) = (new LookFiles(game, outfit), new LookFiles(game, character));
        var missing = character.Files.Where(file => outfit.Files.TryGetValue(file.Key, out var hash) && !string.Equals(hash, file.Value, StringComparison.OrdinalIgnoreCase)
            && (IsSharedBodyMaterial(file.Key)
                ? !characterPaths.IsCompleteMaterial(file.Key) && outfitPaths.IsCompleteMaterial(file.Key)
                : !character.HasFile(file.Value) && outfit.HasFile(hash))).Select(file => file.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (missing.Count > 0)
            character = character with { Files = character.Files.Where(file => !missing.Contains(file.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase) };
        outfit = FitSkinSides(game, outfit, character, parts, newFiles);
        Look result;
        if (parts == RaceConversionParts.Outfit)
        {
            var files = new OutfitFiles(game, outfit, character, parts);
            result = Combine(outfit with { Files = WithoutCharacter(outfit.Files, files), Swaps = WithoutCharacter(outfit.Swaps, files) });
            GetTextures(outfit).KeepOutfit();
        }
        else
        {
            var kept = RaceConversionParts.Outfit & ~parts;
            var characterFiles = new OutfitFiles(game, character, outfit, kept);
            var outfitFiles = new OutfitFiles(game, outfit, character, parts);
            if (SeparateMaterials(outfit, outfitFiles, character, characterFiles, parts, newFiles) is { } separated)
            {
                outfit = separated;
                outfitFiles = new OutfitFiles(game, outfit, character, parts);
            }

            result = Combine(MixPieces(game, outfit, outfitFiles, character, characterFiles, parts));
            GetTextures(outfit).Keep(outfitFiles.Materials
                .Where(path => outfitFiles.IsUsedBy(path, parts) && !IsSharedBodyMaterial(path)));
            // Skin, hair and faces can use textures from the folders of gear as well.
            GetTextures(character).Keep(characterFiles.Materials
                .Where(path => GetOwner(path) != PathOwner.Outfit || characterFiles.IsUsedBy(path, kept)));
        }

        GetTextures(outfit).KeepBody(character);
        AddOtherClanSkin(result);
        KeepShownParts(game, result, outfit, character, parts);
        return (result, outfit);

        // The other character must not bring their skin along if no piece shows it.
        static Dictionary<string, string> WithoutCharacter(Dictionary<string, string> paths, OutfitFiles files)
            => paths.Where(item => !files.IsOfCharacter(item.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        Look Combine(Look clothes)
            => character with
            {
                Design = MixDesigns(clothes.Design, character.Design),
                Files = MixPaths(clothes.Files, character.Files, character.Swaps),
                Swaps = MixPaths(clothes.Swaps, character.Swaps, character.Files),
                Manipulations = MixManipulations(clothes.Manipulations, character.Manipulations)
            };

        LookTextures GetTextures(Look look)
            => new(look, result.Files, result.Swaps, newFiles, game.ReadFile, game.FileExists);
    }

    /// <summary>
    /// Raen and Xaela show the same gear, but each clan has a body of its own. Looks only have the skin of a body mod for the one
    /// that was saved, so gear of the other clan would show no skin.
    /// </summary>
    private static void AddOtherClanSkin(Look result)
    {
        const string first = "b0001", second = "b0101";
        foreach (var paths in new[] { result.Files, result.Swaps })
            foreach (var (path, value) in paths.ToArray())
            {
                if (!IsSharedBodyMaterial(path) || SnapshotRaceConverter.SkinMaterialRegex().Match(path) is not { Success: true } match
                    || match.Groups["race"].Value is not ("1301" or "1401"))
                    continue;

                var other = match.Groups["body"].Value == first[1..]
                    ? path.Replace(first, second, StringComparison.OrdinalIgnoreCase)
                    : path.Replace(second, first, StringComparison.OrdinalIgnoreCase);
                if (!result.Files.ContainsKey(other) && !result.Swaps.ContainsKey(other))
                    paths[other] = value;
            }
    }

    /// <summary>
    /// Mods use the same names for the parts of different models, and settings can be for all slots or items at once. So those
    /// of one look must not show or hide other parts of what is from the other look.
    /// </summary>
    private static void KeepShownParts(GameRaceData game, Look result, Look outfit, Look character, RaceConversionParts parts)
    {
        var race = SnapshotRaceConverter.GetGenderRace(character.Design);
        var outfitRace = SnapshotRaceConverter.GetGenderRace(outfit.Design);
        var (outfitFiles, characterFiles) = (new LookFiles(game, outfit), new LookFiles(game, character));
        foreach (var path in result.Files.Keys.Concat(result.Swaps.Keys).Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
        {
            HumanSlot[] slots;
            PrimaryId id;
            var isOutfit = false;
            if (GearModel.Parse(path) is { IsWeapon: false } gear)
            {
                // Glasses use the same kind of model as head gear.
                slots = gear.Slot == EquipSlot.Head ? [HumanSlot.Head, HumanSlot.Glasses] : [gear.Slot.ToHumanSlot()];
                id = gear.Id;
                isOutfit = parts.HasFlag(GetPart(gear.Slot));
            }
            else if (HumanPartRegex().Match(path) is { Success: true } match)
            {
                slots = [match.Groups["part"].Value.ToLowerInvariant() switch { "hair" => HumanSlot.Hair, "face" => HumanSlot.Face, _ => HumanSlot.Ear }];
                id = new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture));
            }
            else
            {
                continue;
            }

            try
            {
                if ((isOutfit ? outfitFiles : characterFiles).ReadModelNames(path) is { } model)
                    foreach (var slot in slots)
                        SnapshotRaceConverter.KeepParts(model, isOutfit ? outfit.Manipulations : character.Manipulations, slot,
                            isOutfit ? outfitRace : race, id, result.Manipulations, race, id);
            }
            catch (Exception ex)
            {
                // Damaged models have no parts to show.
                PluginLog.Verbose($"The parts of '{path}' could not be read: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// All pieces of a set share a folder, so two looks can have a different material for the same path. The selected pieces
    /// then get their own copy of it.
    /// </summary>
    /// <returns> The changed outfit, or null if nothing clashes. </returns>
    private static Look? SeparateMaterials(Look outfit, OutfitFiles outfitFiles, Look character,
        OutfitFiles characterFiles, RaceConversionParts parts, NewFiles newFiles)
    {
        var files = new Dictionary<string, string>(outfit.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(outfit.Swaps, StringComparer.OrdinalIgnoreCase);
        var isChanged = false;
        foreach (var (path, _, materials) in outfitFiles.Models.Where(model => parts.HasFlag(model.Part)))
        {
            var newNames = Array.ConvertAll(materials, name => Separate(path, name));
            if (newNames.SequenceEqual(materials))
                continue;

            var model = new MdlFile(outfitFiles.Read(path)!) { Materials = newNames };
            files[path] = newFiles.Add(model.Write(), outfit.Files.GetValueOrDefault(path));
            swaps.Remove(path);
            isChanged = true;
        }

        return isChanged ? outfit with { Files = files, Swaps = swaps, NewFiles = newFiles } : null;

        string Separate(string modelPath, string name)
        {
            // Skin always is the one of the character.
            var paths = outfitFiles.FindMaterials(modelPath, name).Where(path => !IsSharedBodyMaterial(path)).ToArray();
            if (!paths.Any(IsClash))
                return name;

            if (IsFullPath(GamePathUtil.Normalize(name)))
            {
                var target = LookTextures.GetPrivatePath(outfit, paths[0]);
                Copy(paths[0], target);
                return target;
            }

            var newName = name;
            for (var i = 2; newName == name || outfitFiles.FindMaterials(modelPath, newName).Any(); ++i)
                newName = $"{name[..^Path.GetExtension(name).Length]}_dellow{i}.mtrl";
            foreach (var source in paths)
                Copy(source, source[..^Path.GetFileName(name).Length] + Path.GetFileName(newName));
            return newName;
        }

        // The combined look has the material of the character here.
        bool IsClash(string path)
            => GetOwner(path) switch
               {
                   PathOwner.Outfit => characterFiles.IsUsedBy(path, RaceConversionParts.Outfit & ~parts),
                   PathOwner.Shared => character.Files.ContainsKey(path) || character.Swaps.ContainsKey(path),
                   _ => true
               }
               && !outfitFiles.HasSameMaterial(characterFiles, path);

        void Copy(string source, string target)
        {
            if (outfit.Files.TryGetValue(source, out var hash))
                files[target] = hash;
            else
                swaps[target] = outfit.Swaps.GetValueOrDefault(source, source);
        }
    }

    /// <summary> A look whose outfit has some pieces of one look, and the others of a character. </summary>
    private static Look MixPieces(GameRaceData game, Look outfit, OutfitFiles outfitFiles, Look character, OutfitFiles characterFiles,
        RaceConversionParts parts)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var kept = RaceConversionParts.Outfit & ~parts;
        AddPaths(character, path => GetOwner(path) == PathOwner.Outfit && characterFiles.IsUsedBy(path, kept));
        AddPaths(outfit, path => outfitFiles.IsUsedBy(path, parts));
        // What nothing is known to use must not replace a file that is needed, even if that is one of the game.
        AddPaths(character, path => GetOwner(path) == PathOwner.Outfit && characterFiles.MayBeUsedBy(path, kept)
                                                                       && !outfitFiles.IsUsedBy(path, parts));
        AddPaths(outfit, path => outfitFiles.MayBeUsedBy(path, parts) && !outfitFiles.IsOfCharacter(path) && !characterFiles.IsUsedBy(path, kept));

        return outfit with
        {
            Design = MixPieceDesigns(outfit.Design, character.Design, parts),
            Files = files,
            Swaps = swaps,
            Manipulations = MixPieceManipulations(game, outfit, character, parts)
        };

        void AddPaths(Look look, Func<string, bool> isIncluded)
        {
            foreach (var (path, hash) in look.Files.Where(item => !swaps.ContainsKey(item.Key) && isIncluded(item.Key)))
                files.TryAdd(path, hash);
            foreach (var (path, swap) in look.Swaps.Where(item => !files.ContainsKey(item.Key) && isIncluded(item.Key)))
                swaps.TryAdd(path, swap);
        }
    }

    private static JObject MixPieceDesigns(JObject outfit, JObject character, RaceConversionParts parts)
    {
        var result = (JObject)character.DeepClone();
        ReplacePieces("Equipment", GetEquipmentPart);
        ReplacePieces("Bonus", _ => RaceConversionParts.Head);
        ReplacePieces("Materials", GetMaterialPart);
        return result;

        void ReplacePieces(string section, Func<string, RaceConversionParts> getPart)
        {
            if (result[section] is not JObject target)
                result[section] = target = [];
            foreach (var property in target.Properties().Where(IsReplaced).ToArray())
                property.Remove();
            foreach (var property in (outfit[section] as JObject)?.Properties().Where(IsReplaced) ?? [])
                target[property.Name] = property.Value.DeepClone();

            bool IsReplaced(JProperty property)
                => (getPart(property.Name) & parts) != 0;
        }

        static RaceConversionParts GetEquipmentPart(string key)
            => key switch
            {
                "Hat" or "Visor" or "VieraEars" => RaceConversionParts.Head,
                "Weapon" => RaceConversionParts.Weapons,
                _ => Enum.TryParse<EquipSlot>(key, out var slot) ? GetPart(slot) : RaceConversionParts.None
            };

        // The keys of advanced dyes are hexadecimal numbers that start with the body or weapon, and the slot.
        static RaceConversionParts GetMaterialPart(string key)
            => uint.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
                ? (value >> 24) switch
                {
                    1 => GetPart((HumanSlot)((value >> 16) & 0xFF)),
                    2 or 3 => RaceConversionParts.Weapons,
                    _ => RaceConversionParts.None
                }
                : RaceConversionParts.None;
    }

    private static MetaDictionary MixPieceManipulations(GameRaceData game, Look outfitLook, Look characterLook,
        RaceConversionParts parts)
    {
        var (outfit, character) = (outfitLook.Manipulations, characterLook.Manipulations);
        var result = new MetaDictionary();
        // A suit also decides whether the feet below it are shown, so this comes with it and not with the trousers.
        var getGameEntry = GearSettings.ReadFrom(game);
        foreach (var (look, taken) in new[] { (outfitLook, parts), (characterLook, RaceConversionParts.Outfit & ~parts) })
            foreach (var gear in look.Files.Keys.Concat(look.Swaps.Keys).Select(GearModel.Parse).OfType<GearModel>().Distinct()
                         .Where(gear => !gear.IsWeapon && taken.HasFlag(GetPart(gear.Slot))).OrderBy(gear => gear.Slot))
                foreach (var id in GearSettings.FindUsed(gear.Id, gear.Slot, look.Manipulations, getGameEntry).Where(id => id.Slot != gear.Slot))
                    if (look.Manipulations.TryGetValue(id, out EqpEntryInternal entry))
                        result.TryAdd(id, entry);

        foreach (var (look, taken) in new[] { (outfit, parts), (character, RaceConversionParts.Outfit & ~parts) })
        {
            foreach (var (id, entry) in look.Imc)
                if (IsTaken(id.ObjectType == ObjectType.Weapon ? RaceConversionParts.Weapons : GetPart(id.EquipSlot)))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Eqp)
                if (IsTaken(GetPart(id.Slot)))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Eqdp)
                if (IsTaken(GetPart(id.Slot)))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Est)
                if (IsTaken(id.Slot == EstType.Head ? RaceConversionParts.Head : RaceConversionParts.Body))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Shp)
                if (IsTaken(GetPart(id.Slot)))
                    result.TryAdd(id, entry);
            foreach (var (id, entry) in look.Atr)
                if (IsTaken(GetPart(id.Slot)))
                    result.TryAdd(id, entry);
            foreach (var id in look.GlobalEqp)
                if (IsTaken(id.Type.HasCondition() ? RaceConversionParts.Accessories : RaceConversionParts.Head))
                    result.TryAdd(id);
            if (taken.HasFlag(RaceConversionParts.Head))
                foreach (var (id, entry) in look.Gmp)
                    result.TryAdd(id, entry);
            if (taken.HasFlag(RaceConversionParts.Weapons))
                foreach (var (id, entry) in look.Atch)
                    result.TryAdd(id, entry);
            continue;

            // Some shapes and attributes apply to all slots.
            bool IsTaken(RaceConversionParts part)
                => part == RaceConversionParts.None || taken.HasFlag(part);
        }

        return result;
    }

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/(?<part>hair|face|tail|zear)/[a-z](?<id>\d{4})/model/", RegexOptions.IgnoreCase)]
    private static partial Regex HumanPartRegex();
}
