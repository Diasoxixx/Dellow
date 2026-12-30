using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Finds the parts of a look that can be converted on their own, and what of a converted look belongs to them. Nothing else may
/// get into the mod: no face, no other gear, and no models that only the old race shows.
/// </summary>
internal static partial class RacePartsMod
{
    private const string ModelExtension = ".mdl";

    /// <param name="Files"> The files of the chosen parts, as game path and hash. </param>
    /// <param name="LeftOut"> The names of the parts that nothing was made for. </param>
    internal sealed record Selection(Dictionary<string, string> Files, Dictionary<string, string> Swaps, MetaDictionary Manipulations,
        IReadOnlyList<RacePart> Made, IReadOnlyList<string> LeftOut, string? BoneNote);

    /// <param name="items"> The modded things that the look shows. </param>
    public static IReadOnlyList<RacePart> FindParts(SnapshotChangedItemSet items)
    {
        var result = new List<RacePart>();
        AddCustomization("Hair", "Hairstyle", RacePartKind.Hair, HairPathRegex());
        AddCustomization("Tail", "Tail", RacePartKind.Tail, TailPathRegex());

        foreach (var item in items.AllItems)
        {
            if (!items.GamePathsByItemKey.TryGetValue(item.Key, out var known))
                continue;

            var paths = known.Select(PmpFileDependencyGraph.NormalizeGamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var isUnknown = item.Key == SnapshotChangedItemService.UnidentifiedKey;
            var gear = paths.Select(GearModel.Parse).OfType<GearModel>().Where(model => !model.IsWeapon).ToHashSet();
            if (gear.Count > 0 && !isUnknown)
                result.Add(new RacePart(item.Key, item.Name, item.AdditionalData,
                    gear.All(model => model.Slot.IsAccessory()) ? RacePartKind.Accessories : RacePartKind.Gear, gear, paths));
            else if (paths.Any(IsAnimation))
                result.Add(new RacePart(item.Key, isUnknown ? "Other animations" : item.Name, isUnknown ? string.Empty : item.AdditionalData,
                    RacePartKind.Animations, new HashSet<GearModel>(), isUnknown ? paths.Where(IsAnimation).ToHashSet(StringComparer.OrdinalIgnoreCase) : paths));
        }

        return result;

        void AddCustomization(string name, string slot, RacePartKind kind, Regex regex)
        {
            var paths = items.GamePathsByItemKey.Values.SelectMany(paths => paths).Select(PmpFileDependencyGraph.NormalizeGamePath)
                .Where(path => regex.IsMatch(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (paths.Count == 0)
                return;

            var numbers = paths.Select(path => int.Parse(regex.Match(path).Groups["id"].Value, CultureInfo.InvariantCulture)).Distinct().Order();
            result.Add(new RacePart(name, name, $"{slot} {string.Join(", ", numbers)}", kind, new HashSet<GearModel>(), paths));
        }
    }

    /// <summary> What the converter has to do for some parts. </summary>
    public static RaceConversionParts GetConversionParts(IEnumerable<RacePart> parts)
        => parts.Aggregate(RaceConversionParts.None, (all, part) => all | part.Kind switch
        {
            RacePartKind.Hair => RaceConversionParts.Hair,
            RacePartKind.Tail => RaceConversionParts.Tail,
            RacePartKind.Animations => RaceConversionParts.Animations,
            _ => part.Gear.Aggregate(RaceConversionParts.None, (slots, gear) => slots | SnapshotMixer.GetPart(gear.Slot))
        });

    /// <summary>
    /// Finds the parts whose model is missing or damaged. The game would show its own model with the materials of the mod, or
    /// nothing at all.
    /// </summary>
    /// <returns> These parts, and what the user should know about them. </returns>
    public static IReadOnlyList<(RacePart Part, string Problem)> FindBroken(GameRaceData game, Look look, IEnumerable<RacePart> parts)
    {
        var files = new LookFiles(game, look);
        var race = SnapshotRaceConverter.GetGenderRace(look.Design);
        var result = new List<(RacePart, string)>();
        foreach (var part in parts)
        {
            var models = part.Kind switch
            {
                RacePartKind.Hair => [SnapshotRaceConverter.GetHairModelPath(race, new PrimaryId(ReadNumber(look, CustomizeIndex.Hairstyle)))],
                RacePartKind.Tail => SnapshotRaceConverter.GetTailIds(ReadNumber(look, CustomizeIndex.TailShape))
                    .Select(id => SnapshotRaceConverter.GetTailModelPath(race, id)),
                _ => part.Gear.Select(gear => GamePaths.Mdl.Gear(gear.Id, files.FindGearRace(race, gear.Id, gear.Slot), gear.Slot))
            };
            foreach (var path in models)
                if (look.Files.TryGetValue(path, out var hash) && FindModelProblem(look.ReadFile(hash)) is { } problem)
                {
                    result.Add((part, $"{part.Name} ({Path.GetFileName(path)}): {problem}"));
                    break;
                }
        }

        return result;
    }

    private static string? FindModelProblem(byte[]? data)
    {
        const string damaged = "The model is damaged.";
        if (data == null)
            return "The model is missing.";

        try
        {
            var model = new MdlFile(data);
            // Files that only have zeros can be read, too.
            if (model.Version is not (MdlFile.V5 or MdlFile.V6))
                return damaged;

            // Files that were cut off still have a good header.
            for (var i = 0; i < model.Meshes.Length; ++i)
            {
                if (RacialModelDeformer.FindLod(model, i) != 0)
                    continue;

                const int streamCount = 3;
                var mesh = model.Meshes[i];
                var end = model.IndexOffset[0] + sizeof(ushort) * ((long)mesh.StartIndex + mesh.IndexCount);
                for (var stream = 0; stream < streamCount; ++stream)
                    if (mesh.VertexBufferStride(stream) is > 0 and var stride)
                        end = Math.Max(end, (long)model.VertexOffset[0] + mesh.VertexBufferOffset(stream) + (long)mesh.VertexCount * stride);
                if (end > model.RemainingData.Length)
                    return damaged;
            }

            return null;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"A model could not be read: {ex.Message}");
            return damaged;
        }
    }

    /// <summary>
    /// Leaves out the gear and animations that were not chosen, so that no time is spent on them and nobody is told about their
    /// problems.
    /// </summary>
    /// <returns> The look for the converter, and the hashes of everything that the parts need. </returns>
    public static (Look Look, IReadOnlySet<string> NeededHashes) RemoveOthers(GameRaceData game, Look source, IReadOnlyCollection<RacePart> parts)
    {
        var gear = parts.SelectMany(part => part.Gear).ToHashSet();
        var animations = FindAnimationKeys(parts);
        var paths = GetPaths(source);
        var roots = parts.SelectMany(part => part.Paths)
            .Concat(paths.Where(path => GearModel.Parse(path) is { } model && gear.Contains(model)))
            .Concat(paths.Where(path => GetAnimationKey(path) is { } key && animations.Contains(key))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var models = ReadModels(new LookFiles(game, source), paths.Where(path => roots.Contains(path)
                                                                                && GearModel.Parse(path) != null));
        roots.UnionWith(FindOwnSkin(new LookFiles(game, source), paths, models, null));
        var needed = ExpandDependencies(new LookFiles(game, source), roots, paths);
        return (source with { Files = Remove(source.Files), Swaps = Remove(source.Swaps) },
            needed.Select(path => source.Files.GetValueOrDefault(path)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase));

        Dictionary<string, string> Remove(Dictionary<string, string> files)
            => files.Where(file => needed.Contains(file.Key) || !(IsOtherGear(file.Key) || GetAnimationKey(file.Key) != null))
                .ToDictionary(StringComparer.OrdinalIgnoreCase);

        bool IsOtherGear(string path)
            => GearModel.Parse(path) is { IsWeapon: false } model && !gear.Contains(model);
    }

    /// <summary>
    /// Everything that some files need. Files of the game are not in the look, but can also name some that are: models that are
    /// swapped with others, and materials that a mod only made new textures for.
    /// </summary>
    private static HashSet<string> ExpandDependencies(LookFiles files, IReadOnlySet<string> roots, IReadOnlySet<string> paths)
    {
        const int maximumVariantCount = 30;
        var look = files.Look;
        var all = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var needed = PmpExportDependencyResolver.ExpandDependencies(all, look.Files, look.Paths.FilesDirectory, look.Swaps.Keys, out _);
            var isDone = true;
            foreach (var path in needed.Where(path => (IsModel(path) || look.Swaps.ContainsKey(path)) && known.Add(path)).ToArray())
                foreach (var name in FindNames(path).Where(name => paths.Contains(name) && !needed.Contains(name)))
                    isDone &= !all.Add(name);
            if (isDone)
                return needed;
        }

        IEnumerable<string> FindNames(string path)
        {
            try
            {
                if (IsModel(path))
                    return files.ReadModelNames(path) is { } model ? model.Materials.SelectMany(name => FindMaterials(path, name)).ToArray() : [];
                return FindTextures(path);
            }
            catch (Exception ex)
            {
                PluginLog.Debug($"What '{path}' needs could not be read: {ex.Message}");
                return [];
            }
        }

        IEnumerable<string> FindMaterials(string path, string name)
        {
            if (SnapshotMixer.IsFullPath(name))
                return [PmpFileDependencyGraph.NormalizeGamePath(name), .. FindTextures(name)];
            // Hair and tails are taken with their whole folder, and skin belongs to the character.
            if (!name.StartsWith('/') || GearModel.Parse(path) == null)
                return [];

            var folder = path[..(path.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase) + 1)] + "material/";
            return Enumerable.Range(1, maximumVariantCount).Select(variant => $"{folder}v{variant:D4}{name}")
                .SelectMany(material => (string[])[material, .. FindTextures(material)]);
        }

        IEnumerable<string> FindTextures(string path)
            => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)
            && !(look.Files.TryGetValue(path, out var hash) && look.HasFile(hash))
            && (look.Swaps.ContainsKey(path) || files.Game.FileExists(path))
            && files.Read(path) is { } data
                ? new MtrlFile(data).Textures.SelectMany(texture => GamePaths.Tex.HandleDx11Path(texture, out var dx11Path)
                    ? new[] { texture.Path, dx11Path }
                    : [texture.Path]).Select(PmpFileDependencyGraph.NormalizeGamePath)
                : [];
    }

    /// <summary> Whether a file of the converted look can belong to the parts, so that the others do not have to be copied. </summary>
    public static bool MayBeNeeded(string path, string hash, IReadOnlySet<string> neededHashes, IReadOnlyDictionary<string, byte[]> newFiles)
        => neededHashes.Contains(hash) || newFiles.ContainsKey(hash) || path.Contains("/skeleton/", StringComparison.OrdinalIgnoreCase)
           || string.Equals(path, GamePaths.Pbd.Path, StringComparison.OrdinalIgnoreCase);

    /// <summary> Finds what of a converted look belongs to the parts that were chosen in the original one. </summary>
    /// <param name="source"> The original look. </param>
    /// <param name="result"> The converted look, with all of its files in its own folder. </param>
    public static Selection Select(GameRaceData game, Look source, Look result, IReadOnlyCollection<RacePart> parts)
    {
        var sourceFiles = new LookFiles(game, source);
        var files = new LookFiles(game, result);
        var from = SnapshotRaceConverter.GetGenderRace(source.Design);
        var to = SnapshotRaceConverter.GetGenderRace(result.Design);
        var hair = new PrimaryId(ReadNumber(result, CustomizeIndex.Hairstyle));
        var tails = SnapshotRaceConverter.GetTailIds(ReadNumber(result, CustomizeIndex.TailShape));
        var paths = GetPaths(result);

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var made = new List<RacePart>();
        var leftOut = new List<string>();
        foreach (var part in parts)
        {
            var found = part.Kind switch
            {
                RacePartKind.Hair => FindHair(paths, to, hair),
                RacePartKind.Tail => FindTail(paths, to, tails),
                RacePartKind.Animations => FindAnimations(part),
                _ => FindGear(paths, part, from, gear => files.FindGearRace(to, gear.Id, gear.Slot))
            };
            if (found.Count > 0 && IsComplete(part))
            {
                made.Add(part);
                roots.UnionWith(found);
            }
            else
            {
                leftOut.Add(part.Name);
            }
        }

        var models = ReadModels(files, roots);
        roots.UnionWith(FindOwnSkin(files, paths, models.Where(model => GearModel.Parse(model.Path) != null), GetSkinRaces(to)));
        var names = models.SelectMany(model => model.File.Attributes.Concat(model.File.Shapes.Select(shape => shape.ShapeName)))
            .ToHashSet(StringComparer.Ordinal);
        var gearModels = made.SelectMany(part => part.Gear).ToHashSet();
        var manipulations = FilterManipulations(result.Manipulations, gearModels, made.Any(part => part.Kind == RacePartKind.Hair) ? hair : null,
            made.Any(part => part.Kind == RacePartKind.Tail) ? tails : [], to, gear => files.FindGearRace(to, gear.Id, gear.Slot), names,
            GearSettings.ReadFrom(game));
        roots.UnionWith(PmpExportDependencyResolver.FindSkeletonFiles(paths,
            manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(manipulations)));
        var bones = FindBones(files, sourceFiles, paths, models, from, to, out var boneNote);

        var needed = ExpandDependencies(files, roots, paths);
        // The materials of nails and the like still have the names of the old race in the models, but the game uses the new one.
        var skinRaces = GetSkinRaces(to).Select(race => race.ToRaceCode()).ToHashSet();
        needed.RemoveWhere(path => !roots.Contains(path)
                                   && (path.EndsWith(ModelExtension, StringComparison.OrdinalIgnoreCase)
                                       || (SnapshotRaceConverter.SkinMaterialRegex().Match(path) is { Success: true } match
                                           && !skinRaces.Contains(match.Groups["race"].Value))));
        needed.UnionWith(bones);
        return new Selection(Pick(result.Files), Pick(result.Swaps), manipulations, made, leftOut, made.Count == 0 ? null : boneNote);

        Dictionary<string, string> Pick(Dictionary<string, string> all)
            => all.Where(file => needed.Contains(file.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

        HashSet<string> FindAnimations(RacePart part)
            => FindAnimationKeys([part])
                .Select(key => to.Dependencies().Select(race => GetAnimationPath(race, key)).FirstOrDefault(files.Exists))
                .OfType<string>().Where(files.IsModded)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) is { Count: > 0 } animations
                ? [.. animations, .. part.Paths.Where(path => files.IsModded(path) && AnimationEffectRegex().IsMatch(path))]
                : [];

        // Textures that no model shows on the new race are no conversion.
        bool IsComplete(RacePart part)
            => part.Kind switch
            {
                RacePartKind.Hair => HasModel(SnapshotRaceConverter.GetHairModelPath(from,
                    new PrimaryId(ReadNumber(source, CustomizeIndex.Hairstyle))), SnapshotRaceConverter.GetHairModelPath(to, hair)),
                RacePartKind.Tail => tails.Any(id => files.IsModded(SnapshotRaceConverter.GetTailModelPath(to, id))),
                RacePartKind.Animations => true,
                _ => part.Gear.Any(gear => HasModel(GamePaths.Mdl.Gear(gear.Id, sourceFiles.FindGearRace(from, gear.Id, gear.Slot), gear.Slot),
                    GamePaths.Mdl.Gear(gear.Id, files.FindGearRace(to, gear.Id, gear.Slot), gear.Slot)))
            };

        bool HasModel(string sourcePath, string path)
            => files.IsModded(path) || !sourceFiles.IsModded(sourcePath);
    }

    /// <summary> The model that the new race shows, and the materials, textures and effects of a piece. </summary>
    /// <param name="findRace"> The race whose model of the gear the new race shows. </param>
    internal static HashSet<string> FindGear(IReadOnlySet<string> paths, RacePart part, GenderRace from, Func<GearModel, GenderRace> findRace)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gear in part.Gear)
        {
            var race = findRace(gear);
            var model = GamePaths.Mdl.Gear(gear.Id, race, gear.Slot);
            var hasModel = paths.Contains(model);
            if (hasModel)
                result.Add(model);

            // What the new model does not name, but is called like the old race, was only there for the old one.
            var oldName = $"c{from.ToRaceCode()}{(gear.Slot.IsAccessory() ? 'a' : 'e')}{gear.Id.Id:D4}_";
            result.UnionWith(paths.Where(path => GearModel.Parse(path) == gear && !IsModel(path)
                                                 && (!hasModel || race == from
                                                               || !Path.GetFileName(path).Contains(oldName, StringComparison.OrdinalIgnoreCase))));
        }

        result.UnionWith(part.Paths.Where(path => paths.Contains(path) && !IsModel(path) && GearModel.Parse(path) == null
                                                  && !path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)));
        return result;
    }

    /// <summary> The files of a hairstyle. Races can share the materials of it, but never the model. </summary>
    internal static HashSet<string> FindHair(IReadOnlySet<string> paths, GenderRace race, PrimaryId id)
    {
        var model = SnapshotRaceConverter.GetHairModelPath(race, id);
        string[] folders = [GetFolder(race, BodySlot.Hair, id), GetFolder(MaterialHandling.GetGameGenderRace(race, id), BodySlot.Hair, id)];
        return paths.Where(path => IsModel(path)
            ? string.Equals(path, model, StringComparison.OrdinalIgnoreCase)
            : folders.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="ids"> The numbers of the tail for both clans. </param>
    internal static HashSet<string> FindTail(IReadOnlySet<string> paths, GenderRace race, IReadOnlyCollection<PrimaryId> ids)
    {
        var folders = ids.Select(id => GetFolder(race, BodySlot.Tail, id)).ToArray();
        // Hrothgar have the materials of all tails at the first one.
        GamePaths.Mtrl.Tail(race, ids.First(), string.Empty, new Variant(1), out var materialId);
        var materials = $"{GetFolder(race, BodySlot.Tail, materialId)}material/";
        return paths.Where(path => folders.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                                   || path.StartsWith(materials, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> The changes that are about the parts, and that count for the new race. </summary>
    /// <param name="hair"> The converted hairstyle, or null if it is not one of the parts. </param>
    /// <param name="tails"> The converted tail, or nothing if it is not one of the parts. </param>
    /// <param name="findRace"> The race whose model of the gear the new race shows. </param>
    /// <param name="names"> The shapes and attributes of the models of the parts. </param>
    /// <param name="getGameEntry"> What a piece hides without mods. </param>
    internal static MetaDictionary FilterManipulations(MetaDictionary all, IReadOnlySet<GearModel> gear, PrimaryId? hair,
        IReadOnlyCollection<PrimaryId> tails, GenderRace to, Func<GearModel, GenderRace> findRace, IReadOnlySet<string> names,
        Func<PrimaryId, EqpEntry?>? getGameEntry = null)
    {
        var slots = gear.Select(model => (Slot: model.Slot.ToHumanSlot(), model.Id)).Concat(tails.Select(id => (Slot: HumanSlot.Ear, Id: id))).ToHashSet();
        if (hair is { } hairstyle)
            slots.Add((HumanSlot.Hair, hairstyle));

        var result = new MetaDictionary();
        foreach (var (id, entry) in all.Imc)
            if (GearModel.From(id) is { IsWeapon: false } model && gear.Contains(model))
                result.TryAdd(id, entry);
        var shown = gear.SelectMany(model => GearSettings.FindUsed(model.Id, model.Slot, all, getGameEntry ?? (_ => null))).ToHashSet();
        foreach (var (id, entry) in all.Eqp)
            if (shown.Contains(id))
                result.TryAdd(id, entry);
        foreach (var (id, entry) in all.Gmp)
            if (gear.Contains(new GearModel(id.SetId, EquipSlot.Head)))
                result.TryAdd(id, entry);
        foreach (var (id, entry) in all.Eqdp)
            if (new GearModel(id.SetId, id.Slot) is var model && gear.Contains(model)
                // The game only asks for the next race if the new one has no model of its own.
                && (id.GenderRace == to || (id.GenderRace == to.Fallback() && id.GenderRace != GenderRace.MidlanderMale && findRace(model) != to)))
                result.TryAdd(id, entry);
        foreach (var (id, entry) in all.Est)
        {
            if (id.Slot switch
                {
                    EstType.Hair => id.GenderRace == to && id.SetId == hair,
                    EstType.Head => IsForGear(new GearModel(id.SetId, EquipSlot.Head)),
                    EstType.Body => IsForGear(new GearModel(id.SetId, EquipSlot.Body)),
                    _ => false
                })
                result.TryAdd(id, entry);
            continue;

            // The game looks for the bones of gear at the race that the model is from.
            bool IsForGear(GearModel model)
                => gear.Contains(model) && (id.GenderRace == to || id.GenderRace == findRace(model));
        }

        foreach (var (id, entry) in all.Shp)
            if (IsIncluded(id.Slot, id.Id, id.GenderRaceCondition, id.Shape.ToString()))
                result.TryAdd(id, entry);
        foreach (var (id, entry) in all.Atr)
            if (IsIncluded(id.Slot, id.Id, id.GenderRaceCondition, id.Attribute.ToString()))
                result.TryAdd(id, entry);
        foreach (var id in all.GlobalEqp)
            if (IsUsed(id))
                result.TryAdd(id);
        return result;

        bool IsIncluded(HumanSlot slot, PrimaryId? id, GenderRace race, string name)
        {
            if (race != GenderRace.Unknown && race != to)
                return false;
            // Unknown means all slots.
            if (id is { Id: > 0 } number)
                return slot == HumanSlot.Unknown ? slots.Any(item => item.Id == number) : slots.Contains((slot, number));
            return names.Contains(name) && (slot == HumanSlot.Unknown || slots.Any(item => item.Slot == slot));
        }

        bool IsUsed(GlobalEqpManipulation item)
            => item.Type switch
            {
                GlobalEqpType.DoNotHideEarrings => gear.Contains(new GearModel(item.Condition, EquipSlot.Ears)),
                GlobalEqpType.DoNotHideNecklace => gear.Contains(new GearModel(item.Condition, EquipSlot.Neck)),
                GlobalEqpType.DoNotHideBracelets => gear.Contains(new GearModel(item.Condition, EquipSlot.Wrists)),
                GlobalEqpType.DoNotHideRingR => gear.Contains(new GearModel(item.Condition, EquipSlot.RFinger)),
                GlobalEqpType.DoNotHideRingL => gear.Contains(new GearModel(item.Condition, EquipSlot.LFinger)),
                GlobalEqpType.DoNotHideHrothgarHats => HasHat() && to is GenderRace.HrothgarMale or GenderRace.HrothgarFemale,
                GlobalEqpType.DoNotHideVieraHats => HasHat() && to is GenderRace.VieraMale or GenderRace.VieraFemale,
                // Hair and tails with ears of their own hide the ones of the face.
                GlobalEqpType.HideMiqoteEars => (hair != null || tails.Count > 0) && to is GenderRace.MiqoteMale or GenderRace.MiqoteFemale,
                GlobalEqpType.HideVieraEars => hair != null && to is GenderRace.VieraMale or GenderRace.VieraFemale,
                GlobalEqpType.HideHorns => hair != null && to is GenderRace.AuRaMale or GenderRace.AuRaFemale,
                _ => false
            };

        bool HasHat()
            => gear.Any(model => model.Slot == EquipSlot.Head);
    }

    /// <summary>
    /// The skeleton of a race counts for everything that its characters do, so it is only there if a part cannot move without it.
    /// </summary>
    private static HashSet<string> FindBones(LookFiles files, LookFiles source, IReadOnlySet<string> paths, IReadOnlyCollection<(string Path, MdlFile File)> models,
        GenderRace from, GenderRace to, out string? note)
    {
        note = null;
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = GamePaths.Sklb.Customization(to, "base", new PrimaryId(1));
        if (!files.IsModded(path))
            return result;

        var extra = files.Read(path) is { } data && files.Game.ReadFile(path) is { } gameData && SkeletonFile.Read(gameData) is { Bones.Count: > 0 } original
            ? SkeletonFile.Read(data).Bones.Where(bone => !original.Has(bone)).ToHashSet(StringComparer.Ordinal)
            : [];
        var users = models.Where(model => model.File.Bones.Any(extra.Contains)).ToArray();
        if (users.Length == 0)
        {
            if (source.IsModded(GamePaths.Sklb.Customization(from, "base", new PrimaryId(1))))
                note = "The modded skeleton of the look is not in it, because these parts do not need it.";
            return result;
        }

        var folder = path[..(path.LastIndexOf('/') + 1)];
        result.UnionWith(paths.Where(file => file.StartsWith(folder, StringComparison.OrdinalIgnoreCase)));
        // This is only about models that the game reshapes itself, because they are of another race.
        if (files.IsModded(GamePaths.Pbd.Path) && users.Any(model => !model.Path.Contains($"c{to.ToRaceCode()}", StringComparison.OrdinalIgnoreCase)))
            result.Add(GamePaths.Pbd.Path);
        note = "It also has a skeleton with extra bones that these parts need. This one counts for all characters of this race, "
               + "so give it a lower priority than your own skeleton mod if you have one.";
        return result;
    }

    /// <summary>
    /// Nails, piercings and the like of gear are at the materials of the body. The game looks for them at the race of the character,
    /// whatever the model says.
    /// </summary>
    /// <param name="races"> The races that the character shows the skin of, or null for all. </param>
    private static HashSet<string> FindOwnSkin(LookFiles files, IReadOnlySet<string> paths, IEnumerable<(string Path, MdlFile File)> models,
        IReadOnlyCollection<GenderRace>? races)
    {
        var suffixes = models.SelectMany(model => model.File.Materials).Select(name => SkinNameRegex().Match(name)).Where(match => match.Success)
            .Select(match => match.Groups["suffix"].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codes = races?.Select(race => race.ToRaceCode()).ToHashSet();
        return suffixes.Count == 0
            ? []
            : paths.Where(path => SnapshotRaceConverter.SkinMaterialRegex().Match(path) is { Success: true } match
                                  && codes?.Contains(match.Groups["race"].Value) != false && suffixes.Contains(match.Groups["suffix"].Value)
                                  && CustomizationFiles.IsMadeForGear(path, ReadShaders(path))).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] ReadShaders(string path)
        {
            try
            {
                return files.Read(path) is { } data && new MtrlFile(data).ShaderPackage.Name is { Length: > 0 } name ? [name] : [];
            }
            catch (Exception ex)
            {
                PluginLog.Debug($"The material '{path}' could not be read: {ex.Message}");
                return [];
            }
        }
    }

    private static GenderRace[] GetSkinRaces(GenderRace race)
        => race == GenderRace.RoegadynFemale ? [race, GenderRace.HighlanderFemale, race.Fallback()] : [race, race.Fallback()];

    private static List<(string Path, MdlFile File)> ReadModels(LookFiles files, IEnumerable<string> paths)
    {
        var result = new List<(string, MdlFile)>();
        foreach (var path in paths.Where(IsModel))
            try
            {
                if (files.Read(path) is { } data)
                    result.Add((path, new MdlFile(data)));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"The model '{path}' could not be read: {ex.Message}");
            }

        return result;
    }

    private static HashSet<string> GetPaths(Look look)
        => look.Files.Keys.Concat(look.Swaps.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static byte ReadNumber(Look look, CustomizeIndex index)
        => SnapshotRaceConverter.ReadCustomize((JObject)look.Design["Customize"]!, index);

    private static HashSet<string> FindAnimationKeys(IEnumerable<RacePart> parts)
        => parts.Where(part => part.Kind == RacePartKind.Animations).SelectMany(part => part.Paths).Select(GetAnimationKey).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string? GetAnimationKey(string path)
        => SnapshotRaceConverter.AnimationRegex().Match(path) is { Success: true } match ? match.Groups["key"].Value : null;

    private static bool IsAnimation(string path)
        => GetAnimationKey(path) != null;

    internal static string GetAnimationPath(GenderRace race, string key)
        => $"chara/human/c{race.ToRaceCode()}/animation/{key}";

    internal static string GetFolder(GenderRace race, BodySlot slot, PrimaryId id)
        => $"chara/human/c{race.ToRaceCode()}/obj/{slot.ToSuffix()}/{slot.ToAbbreviation()}{id.Id:D4}/";

    private static bool IsModel(string path)
        => path.EndsWith(ModelExtension, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/hair/h(?<id>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex HairPathRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/tail/t(?<id>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex TailPathRegex();

    [GeneratedRegex("^(chara/action|vfx|sound)/", RegexOptions.IgnoreCase)]
    private static partial Regex AnimationEffectRegex();

    [GeneratedRegex(@"^/mt_c\d{4}b\d{4}_(?<suffix>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinNameRegex();
}
