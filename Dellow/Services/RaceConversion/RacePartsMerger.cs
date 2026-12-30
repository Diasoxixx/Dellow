using Dellow.Common;
using Dellow.Features.Pmp;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary>
/// Puts the same parts, converted to several races, into one mod. Each race has to show the same as with a mod of its own. Most
/// files are only for one race. Where races need something else at the same place, the user picks the race in the mod.
/// </summary>
internal static class RacePartsMerger
{
    public const string GroupName = "Race of your character";

    /// <param name="SnapshotPath"> The temporary look that has the files of all races. </param>
    /// <param name="Groups"> The choice of the race, or nothing if it is not needed. </param>
    public sealed record Mod(string SnapshotPath, IReadOnlyDictionary<string, string> Files, IReadOnlyDictionary<string, string> Swaps,
        string Manipulations, string Design, IReadOnlyList<JObject> Groups);

    // What the races can have at a game path. Settings have the entries of Penumbra instead.
    private sealed record NewFile(string Hash);
    private sealed record Swap(string Path);

    /// <summary> Moves the files of all results to the first one, so the others cannot be used after this. </summary>
    public static Mod Merge(GameRaceData game, IReadOnlyList<(string Race, RacePartsResult Result)> results)
    {
        var first = results[0].Result;
        if (results.Count == 1)
            return new Mod(first.SnapshotPath, first.Files, first.Swaps, first.Manipulations, first.Design, []);

        var filesDirectory = SnapshotPaths.From(first.SnapshotPath).FilesDirectory;
        foreach (var (_, result) in results.Skip(1))
            foreach (var path in Directory.EnumerateFiles(SnapshotPaths.From(result.SnapshotPath).FilesDirectory).ToArray())
                // The name is the hash of the content.
                if (Path.Combine(filesDirectory, Path.GetFileName(path)) is var target && !File.Exists(target))
                    File.Move(path, target);

        var races = results.Select(item => new RaceChanges(game, item.Race, item.Result)).ToArray();
        var (shared, conflicts) = Compare(races);
        return new Mod(first.SnapshotPath, shared.Files, shared.Swaps, shared.GetManipulations(), first.Design,
            conflicts.Count == 0 ? [] : [CreateGroup(races, conflicts, filesDirectory)]);
    }

    /// <summary>
    /// Finds the races that show the gear of another race, but not in the way that the others need it. With models of their own,
    /// they do not depend on it.
    /// </summary>
    /// <returns> The numbers of their results. </returns>
    public static IReadOnlyList<int> FindSharedGear(GameRaceData game, IReadOnlyList<(string Race, RacePartsResult Result)> results)
    {
        if (results.Count == 1)
            return [];

        var races = results.Select(item => new RaceChanges(game, item.Race, item.Result)).ToArray();
        var (_, conflicts) = Compare(races);
        return races.Index().Where(item => conflicts.Exists(item.Item.ShowsOfOtherGear)).Select(item => item.Index).ToArray();
    }

    /// <returns> What is the same for all races that show it, and the places where they need something else. </returns>
    private static (Changes Shared, List<object> Conflicts) Compare(RaceChanges[] races)
    {
        var shared = new Changes();
        var conflicts = new List<object>();
        foreach (var key in races.SelectMany(race => race.Values.Keys).Distinct(KeyComparer.Instance))
        {
            // What nobody shows does no harm, but there may be a reason for it.
            var users = races.Where(race => race.Shows(key)).DefaultIfEmpty(races.First(race => race.Values.ContainsKey(key))).ToArray();
            var values = users.Select(race => race.GetValue(key)).Distinct().ToArray();
            if (values.Length == 1)
                shared.Add(key, values[0]);
            else if (key is EqpIdentifier { Slot: EquipSlot.Head } && TryMergeHats(users, key) is { } hat)
                shared.Add(key, hat);
            else
                conflicts.Add(key);
        }

        return (shared, conflicts);
    }

    /// <summary> Viera and Hrothgar each have a setting of their own in the same entry, which means nothing to all others. </summary>
    private static object? TryMergeHats(RaceChanges[] users, object key)
    {
        const EqpEntry hatFlags = EqpEntry.HeadShowVieraHat | EqpEntry.HeadShowHrothgarHat;
        var entries = users.Select(race => (race.Race, Entry: ((EqpEntryInternal)race.GetValue(key)!).ToEntry(EquipSlot.Head))).ToArray();
        var all = entries.Aggregate(default(EqpEntry), (flags, item) => flags | item.Entry);
        return entries.All(item => ((all ^ item.Entry) & ~(hatFlags & ~SnapshotRaceConverter.GetHatRule(item.Race).Flag)) == 0)
            ? new EqpEntryInternal(all, EquipSlot.Head)
            : null;
    }

    /// <summary> An option for each race, or for several of them if they need the same. </summary>
    private static JObject CreateGroup(IEnumerable<RaceChanges> races, IReadOnlyList<object> conflicts, string filesDirectory)
    {
        var options = new List<(List<string> Races, Dictionary<object, object?> Values)>();
        foreach (var race in races)
        {
            var values = conflicts.Where(race.Shows).ToDictionary(key => key, race.GetValue, KeyComparer.Instance);
            if (values.Count == 0)
                continue;

            var index = options.FindIndex(option
                => values.All(item => !option.Values.TryGetValue(item.Key, out var other) || Equals(other, item.Value)));
            if (index < 0)
            {
                options.Add(([race.Name], values));
                continue;
            }

            options[index].Races.Add(race.Name);
            foreach (var (key, value) in values)
                options[index].Values[key] = value;
        }

        return new JObject
        {
            ["Version"] = 0,
            ["Name"] = GroupName,
            ["Description"] = "These races need different files at the same place, so the mod can only show those of one at a time. "
                              + "Other races of this mod look the same with all options.",
            ["Priority"] = 0,
            ["Type"] = "Single",
            ["DefaultSettings"] = 0,
            ["Options"] = new JArray(options.Select(option =>
            {
                var changes = new Changes();
                foreach (var (key, value) in option.Values)
                    changes.Add(key, value);
                return new JObject
                {
                    ["Name"] = string.Join(", ", option.Races),
                    ["Description"] = string.Empty,
                    ["Files"] = JObject.FromObject(changes.Files.ToDictionary(file => file.Key,
                        file => SnapshotBlobUtil.ResolveBlobPath(filesDirectory, file.Value, file.Key))),
                    ["FileSwaps"] = JObject.FromObject(changes.Swaps),
                    ["Manipulations"] = new JArray(PenumbraMetaCodec.ConvertToJObjects(changes.GetManipulations()))
                };
            }))
        };
    }

    /// <summary> What the parts change for one race. The keys are game paths and the settings of Penumbra. </summary>
    private sealed class RaceChanges
    {
        private readonly GameRaceData _game;
        private readonly LookFiles _files;
        private readonly HashSet<GearModel> _gear;
        // Where the game looks for files that several races can share, also if this one does not change them.
        private readonly List<string> _sharedFolders = [];

        public string Name { get; }
        public GenderRace Race { get; }
        public Dictionary<object, object> Values { get; } = new(KeyComparer.Instance);

        public RaceChanges(GameRaceData game, string name, RacePartsResult result)
        {
            (_game, Name) = (game, name);
            if (!GlamourerDesignUtil.TryDecodeDesignJson(result.Design, out var design) || design == null)
                throw new InvalidDataException($"The converted look for {name} cannot be read.");

            Race = SnapshotRaceConverter.GetGenderRace(design);
            if (!PenumbraMetaCodec.TryParse(result.Manipulations, out var settings) || settings == null)
                settings = new MetaDictionary();
            _files = new LookFiles(game, new SnapshotMixer.Look(SnapshotPaths.From(result.SnapshotPath), design,
                new Dictionary<string, string>(result.Files, StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(result.Swaps, StringComparer.OrdinalIgnoreCase), settings, null));
            _gear = result.Made.SelectMany(part => part.Gear).ToHashSet();
            foreach (var (path, hash) in result.Files)
                Values[path] = new NewFile(hash);
            foreach (var (path, target) in result.Swaps)
                Values[path] = new Swap(target);
            Add(settings.Imc);
            Add(settings.Eqp);
            Add(settings.Eqdp);
            Add(settings.Est);
            Add(settings.Gmp);
            Add(settings.Shp);
            Add(settings.Atr);
            foreach (var id in settings.GlobalEqp)
                Values[id] = true;

            if (result.Hairstyle is { } hairstyle)
                _sharedFolders.Add($"{RacePartsMod.GetFolder(MaterialHandling.GetGameGenderRace(Race, hairstyle), BodySlot.Hair, hairstyle)}material/");
            foreach (var gear in _gear)
                if (SnapshotRaceConverter.GetSkeletonType(gear.Slot) is { } type && FindGearRace(gear.Id, gear.Slot) is var race
                    && GetValue(new EstIdentifier(gear.Id, type, race)) is EstEntry { Value: > 0 } entry)
                    _sharedFolders.Add(Path.GetDirectoryName(GamePaths.Sklb.Customization(race, type.ToSuffix(), entry.AsId))!.Replace('\\', '/') + '/');
            return;

            void Add<TId, TEntry>(IReadOnlyDictionary<TId, TEntry> entries) where TId : notnull where TEntry : notnull
            {
                foreach (var (id, entry) in entries)
                    Values[id] = entry;
            }
        }

        /// <returns> What the race has there with a mod of its own. Null is the file of the game. </returns>
        public object? GetValue(object key)
            => Values.GetValueOrDefault(key) ?? key switch
            {
                EqdpIdentifier id => _game.GetEqdp(id),
                EstIdentifier id => _game.GetEst(id),
                EqpIdentifier id => new EqpEntryInternal(_game.GetEqp(id.SetId) & Eqp.Mask(id.Slot), id.Slot),
                _ => null
            };

        /// <summary> Whether it matters for the parts of this race what is there, also if it has the one of the game. </summary>
        public bool Shows(object key)
        {
            var isChanged = Values.ContainsKey(key);
            return key switch
            {
                // The game only asks for the next race if this one has no model of its own.
                EqdpIdentifier id => (isChanged || _gear.Contains(new GearModel(id.SetId, id.Slot)))
                                     && (id.GenderRace == Race || (id.GenderRace == Race.Fallback() && id.GenderRace != GenderRace.MidlanderMale
                                                                                                    && FindGearRace(id.SetId, id.Slot) != Race)),
                EqpIdentifier id => isChanged || _gear.Contains(new GearModel(id.SetId, id.Slot)),
                // The game looks for the bones of gear at the race that the model is from.
                EstIdentifier id => isChanged || _gear.Any(gear => SnapshotRaceConverter.GetSkeletonType(gear.Slot) == id.Slot && gear.Id == id.SetId
                                                                   && FindGearRace(gear.Id, gear.Slot) == id.GenderRace),
                string path => ShowsFile(path, isChanged),
                _ => isChanged
            };
        }

        /// <summary> Whether this only matters because the race shows the model of another one for some gear. </summary>
        public bool ShowsOfOtherGear(object key)
            => Shows(key) && key switch
            {
                EqdpIdentifier id => id.GenderRace != Race,
                EstIdentifier id => id.GenderRace != Race,
                string path => !path.Contains($"c{Race.ToRaceCode()}", StringComparison.OrdinalIgnoreCase)
                               && (path.Contains("/skeleton/", StringComparison.OrdinalIgnoreCase)
                                   || (path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && GearModel.Parse(path) != null)),
                _ => false
            };

        private bool ShowsFile(string path, bool isChanged)
        {
            if (path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && GearModel.Parse(path) is { IsWeapon: false } gear)
                return (isChanged || _gear.Contains(gear)) && IsSame(path, GamePaths.Mdl.Gear(gear.Id, FindGearRace(gear.Id, gear.Slot), gear.Slot));

            // The game takes the first one that is there.
            if (SnapshotRaceConverter.AnimationRegex().Match(path) is { Success: true } animation)
                return IsSame(path, Race.Dependencies().Select(race => RacePartsMod.GetAnimationPath(race, animation.Groups["key"].Value))
                    .FirstOrDefault(other => IsSame(path, other) || _files.Exists(other)));

            // Skin of other races is only there in case that there is none for this one. Female Roegadyn use the one of Highlanders.
            if (SnapshotRaceConverter.SkinMaterialRegex().Match(path) is { Success: true } skin)
                return isChanged && ((Race == GenderRace.RoegadynFemale && skin.Groups["race"].Value == GenderRace.HighlanderFemale.ToRaceCode())
                                     || skin.Groups["race"].Value == Race.ToRaceCode()
                                     || !Values.ContainsKey(path.Replace($"c{skin.Groups["race"].Value}", $"c{Race.ToRaceCode()}")));

            return isChanged || _sharedFolders.Exists(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        }

        private GenderRace FindGearRace(PrimaryId id, EquipSlot slot)
            => _files.FindGearRace(Race, id, slot);

        private static bool IsSame(string path, string? other)
            => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Changes
    {
        private readonly MetaDictionary _manipulations = new();

        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Swaps { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string GetManipulations()
            => _manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(_manipulations);

        /// <param name="value"> Null leaves the file of the game there. </param>
        public void Add(object key, object? value)
        {
            var _ = (key, value) switch
            {
                (string path, NewFile file) => Files.TryAdd(path, file.Hash),
                (string path, Swap swap) => Swaps.TryAdd(path, swap.Path),
                (ImcIdentifier id, ImcEntry entry) => _manipulations.TryAdd(id, entry),
                (EqpIdentifier id, EqpEntryInternal entry) => _manipulations.TryAdd(id, entry),
                (EqdpIdentifier id, EqdpEntryInternal entry) => _manipulations.TryAdd(id, entry),
                (EstIdentifier id, EstEntry entry) => _manipulations.TryAdd(id, entry),
                (GmpIdentifier id, GmpEntry entry) => _manipulations.TryAdd(id, entry),
                (ShpIdentifier id, ShpEntry entry) => _manipulations.TryAdd(id, entry),
                (AtrIdentifier id, AtrEntry entry) => _manipulations.TryAdd(id, entry),
                (GlobalEqpManipulation id, _) => _manipulations.TryAdd(id),
                (_, null) => false,
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            };
        }
    }

    /// <summary> Game paths do not care about upper and lower case. </summary>
    private sealed class KeyComparer : IEqualityComparer<object>
    {
        public static readonly KeyComparer Instance = new();

        bool IEqualityComparer<object>.Equals(object? left, object? right)
            => left is string path ? right is string other && string.Equals(path, other, StringComparison.OrdinalIgnoreCase) : Equals(left, right);

        int IEqualityComparer<object>.GetHashCode(object key)
            => key is string path ? StringComparer.OrdinalIgnoreCase.GetHashCode(path) : key.GetHashCode();
    }
}
