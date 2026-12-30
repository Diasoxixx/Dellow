using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary> Finds what a look still has of its old race, but the game can never show on the new one. </summary>
internal static partial class RaceLeftovers
{
    /// <summary> Removes the files, swaps and settings that only other races use. </summary>
    /// <param name="race"> The race that the look has now. </param>
    /// <param name="read"> Gives the file that the look has at a game path, or null if it is not there. </param>
    /// <param name="readModel"> The same for a model, which only needs the names of its materials. </param>
    /// <param name="findGearRace"> Which race's model of a piece of gear the new race shows. </param>
    /// <param name="gameModels"> Models of the game that the new race can also show, such as its hairstyles. </param>
    /// <returns> The game paths that were removed. </returns>
    public static IReadOnlyCollection<string> Remove(Dictionary<string, string> files, Dictionary<string, string> swaps,
        MetaDictionary manipulations, GenderRace race, Func<string, byte[]?> read, Func<string, MdlFile?> readModel,
        Func<PrimaryId, EquipSlot, GenderRace> findGearRace, IEnumerable<string> gameModels)
    {
        var races = race.Dependencies().ToHashSet();
        RemoveSettings(manipulations, race, races);

        var animationRaces = FindAnimationRaces(race, races, read);
        var paths = files.Keys.Concat(swaps.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var leftovers = paths.Where(path => !CanLoad(path, race, races, animationRaces, findGearRace,
                other => files.ContainsKey(other) || swaps.ContainsKey(other)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        KeepUsed(paths, leftovers, race, read, readModel, gameModels);
        foreach (var path in leftovers)
        {
            files.Remove(path);
            swaps.Remove(path);
        }

        return leftovers;
    }

    private static void RemoveSettings(MetaDictionary manipulations, GenderRace race, HashSet<GenderRace> races)
    {
        foreach (var id in manipulations.Eqdp.Keys.Where(id => IsPlayer(id.GenderRace) && !races.Contains(id.GenderRace)).ToArray())
            manipulations.Remove(id);
        // Hair and faces are only looked up for the race itself, but gear for the race that its model is from.
        foreach (var id in manipulations.Est.Keys.Where(id => IsPlayer(id.GenderRace) && id.GenderRace != race
                         && (id.Slot is EstType.Hair or EstType.Face || !races.Contains(id.GenderRace))).ToArray())
            manipulations.Remove(id);
        foreach (var id in manipulations.Shp.Keys.Where(id => IsPlayer(id.GenderRaceCondition) && id.GenderRaceCondition != race).ToArray())
            manipulations.Remove(id);
        foreach (var id in manipulations.Atr.Keys.Where(id => IsPlayer(id.GenderRaceCondition) && id.GenderRaceCondition != race).ToArray())
            manipulations.Remove(id);
    }

    /// <summary> The races whose animations the new one can use, or null if its skeleton could not be read. </summary>
    private static HashSet<GenderRace>? FindAnimationRaces(GenderRace race, HashSet<GenderRace> races, Func<string, byte[]?> read)
    {
        try
        {
            return read(GamePaths.Sklb.Customization(race, "base", new PrimaryId(1))) is { } data
                   && SkeletonFile.Read(data).AnimationRaces is { } others
                ? [.. races, .. others]
                : null;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Could not read the skeleton of {race}: {ex.Message}");
            return null;
        }
    }

    /// <summary> Whether the game can ask for a file by itself. It can still need the others if another file names them. </summary>
    private static bool CanLoad(string path, GenderRace race, HashSet<GenderRace> races, HashSet<GenderRace>? animationRaces,
        Func<PrimaryId, EquipSlot, GenderRace> findGearRace, Func<string, bool> isInLook)
    {
        if (GearModelRegex().Match(path) is { Success: true } gear)
        {
            if (!IsPlayer(GetRace(gear)))
                return true;
            if (!races.Contains(GetRace(gear)))
                return false;
            if (!Names.SuffixToEquipSlot.TryGetValue(gear.Groups["slot"].Value.ToLowerInvariant(), out var slot))
                return true;

            // Looks do not have all settings, so a model only goes if there is one that is shown instead.
            var id = new PrimaryId(ParseNumber(gear, "id"));
            var shown = findGearRace(id, slot);
            return shown == GetRace(gear) || !isInLook(GamePaths.Mdl.Gear(id, shown, slot));
        }

        if (HumanFileRegex().Match(path) is not { Success: true } human || GetRace(human) is var owner && (owner == race || !IsPlayer(owner)))
            return true;

        var isShared = races.Contains(owner);
        return human.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "animation" => animationRaces == null || animationRaces.Contains(owner),
            // Only the bones of gear are the ones of the race that the model is from.
            "skeleton" => isShared && human.Groups["part"].Value.ToLowerInvariant() is not ("base" or "face" or "hair"),
            "obj" => human.Groups["part"].Value.ToLowerInvariant() switch
            {
                "face" or "tail" or "zear" => false,
                // Most races take the materials of shared hairstyles from the Midlanders, but have models of their own.
                "hair" => !path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
                          && HairFolderRegex().Match(path) is { Success: true } hair
                          && MaterialHandling.GetGameGenderRace(race, new PrimaryId(ParseNumber(hair, "id"))) == owner,
                // Female Roegadyn share the skin of Highlanders.
                "body" => isShared || (race == GenderRace.RoegadynFemale && owner == GenderRace.HighlanderFemale),
                _ => isShared
            },
            _ => isShared
        };
    }

    /// <summary> Takes everything off the list that something else names, and what these files name in turn. </summary>
    private static void KeepUsed(IReadOnlyCollection<string> paths, HashSet<string> leftovers, GenderRace race,
        Func<string, byte[]?> read, Func<string, MdlFile?> readModel, IEnumerable<string> gameModels)
    {
        var byName = leftovers.Where(path => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            .ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        var known = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(paths.Where(path => !leftovers.Contains(path)));
        var isComplete = true;
        Follow();
        // The game has many of them, so they are only read if there is something that they could need.
        if (leftovers.Any(CanBeNamed))
        {
            foreach (var path in gameModels)
                pending.Enqueue(path);
            Follow();
        }

        if (isComplete)
            return;

        // Nobody knows what the damaged files need, so only what clearly belongs to the old race can still go.
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in leftovers.Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
                                                     || path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)))
            owned.UnionWith(FindNames(path, race, byName, read, readModel) ?? []);
        foreach (var path in leftovers.Where(path => CanBeNamed(path) && !owned.Contains(path)).ToArray())
        {
            leftovers.Remove(path);
            pending.Enqueue(path);
        }

        Follow();
        return;

        void Follow()
        {
            while (pending.TryDequeue(out var path))
            {
                if (!visited.Add(path))
                    continue;

                if (FindNames(path, race, byName, read, readModel) is not { } names)
                {
                    isComplete &= !known.Contains(path);
                    continue;
                }

                foreach (var name in names)
                    // Materials of the game can also need files of the look.
                    if (leftovers.Remove(name) || (!known.Contains(name) && name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)))
                        pending.Enqueue(name);
            }
        }
    }

    /// <summary> The game asks for models, bones and animations by itself, so other files do not name them. </summary>
    private static bool CanBeNamed(string path)
        => Path.GetExtension(path).ToLowerInvariant() is not (".mdl" or ".sklb" or ".skp" or ".phyb" or ".kdb" or ".eid" or ".pap");

    /// <summary> The game paths that a file needs, or null if it is damaged. </summary>
    private static IReadOnlyCollection<string>? FindNames(string path, GenderRace race, ILookup<string?, string> byName,
        Func<string, byte[]?> read, Func<string, MdlFile?> readModel)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".mdl" or ".mtrl" or ".avfx" or ".tmb" or ".pap"))
            return [];

        try
        {
            // New looks do not get files that are missing, so these cannot need any others.
            if (extension == ".mdl")
                return readModel(path)?.Materials.SelectMany(name => FindMaterial(name, race, byName)).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            if (read(path) is not { } data)
                return [];

            return extension switch
            {
                ".mtrl" => new MtrlFile(data).Textures.SelectMany(texture => GamePaths.Tex.HandleDx11Path(texture, out var dx11Path)
                    ? new[] { texture.Path, dx11Path }
                    : [texture.Path]).Select(PmpFileDependencyGraph.NormalizeGamePath).ToHashSet(StringComparer.OrdinalIgnoreCase),
                ".avfx" => PmpFileDependencyGraph.FindNamedFiles(data).ToArray(),
                _ => PmpFileDependencyGraph.NamedFiles(data).Select(PmpFileDependencyGraph.NormalizeGamePath).ToArray()
            };
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"Could not read what '{path}' needs: {ex.Message}");
            return null;
        }
    }

    /// <summary> Models mostly leave out the folder, so this can be more than the game really uses. </summary>
    private static IEnumerable<string> FindMaterial(string name, GenderRace race, ILookup<string?, string> byName)
    {
        if (SnapshotMixer.IsFullPath(name))
            return [PmpFileDependencyGraph.NormalizeGamePath(name)];

        var result = byName[Path.GetFileName(name)].ToList();
        if (HumanMaterialRegex().Match(name) is not { Success: true } match)
            return result;

        // Hair can also show a part of the face, with the material of another race.
        var id = new PrimaryId(ParseNumber(match, "id"));
        BodySlot? slot = match.Groups["slot"].Value.ToLowerInvariant() switch
        {
            "h" => BodySlot.Hair,
            "f" => BodySlot.Face,
            "t" => BodySlot.Tail,
            "z" => BodySlot.Ear,
            _ => null
        };
        if (slot is not { } part)
            return result;

        foreach (var variant in new[] { Variant.None, new Variant(1) })
            result.Add(GamePaths.Mtrl.CustomizationFolder(GetRace(match), part, id, variant) + name);
        if (part == BodySlot.Hair)
            result.Add(GamePaths.Mtrl.Hair(race, id, name, out _));
        return result;
    }

    /// <summary> The others are for special characters, or mean every race. </summary>
    private static bool IsPlayer(GenderRace race)
        => (ushort)race % 100 == 1;

    private static GenderRace GetRace(Match match)
        => (GenderRace)ParseNumber(match, "race");

    private static ushort ParseNumber(Match match, string group)
        => ushort.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^chara/(equipment/e|accessory/a)(?<id>\d{4})/model/c(?<race>\d{4})[ea]\k<id>_(?<slot>[a-z]{3})\.mdl$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearModelRegex();

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/(?<kind>[^/]+)(/(?<part>[^/]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex HumanFileRegex();

    [GeneratedRegex(@"/obj/hair/h(?<id>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex HairFolderRegex();

    [GeneratedRegex(@"^/mt_c(?<race>\d{4})(?<slot>[a-z])(?<id>\d{4})_", RegexOptions.IgnoreCase)]
    private static partial Regex HumanMaterialRegex();
}
