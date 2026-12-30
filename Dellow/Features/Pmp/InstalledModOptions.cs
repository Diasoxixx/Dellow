using System.Collections;
using Dellow.Features.Mods;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary>
/// Finds the mods that a snapshot was made with among the installed ones, and brings back all options that they have for the
/// exported files. The options start with the settings that lead to the look of the snapshot. A group for which no such
/// settings can be found is left out, so that the exported look never changes.
/// </summary>
/// <param name="plan"> The export to add the options to. </param>
/// <param name="state"> Everything the mods had changed when the snapshot was saved. </param>
/// <param name="modelNames"> The custom attributes and shapes of the exported models. </param>
/// <param name="readGameFile"> Reads a file of the unmodded game. </param>
/// <param name="race"> The race of the character, or unknown. </param>
/// <param name="getModelSettings"> Whether a race has its own model for a piece of gear in the unmodded game. </param>
public sealed class InstalledModOptions(PmpExportPlan plan, MetaDictionary state, IReadOnlySet<string> modelNames, Func<string, byte[]?> readGameFile,
    GenderRace race, Func<EqdpIdentifier, EqdpEntryInternal> getModelSettings)
{
    // More at once would only be slower on a hard disk.
    private const int MaximumThreads = 4;

    private sealed record Mod(string Name, string Directory, JObject Default, List<JObject> Groups);

    /// <summary> A group with the settings that belong to the look of the snapshot. </summary>
    private sealed class GroupState(JObject group, ulong settings, HashSet<Guid> references)
    {
        public JObject Group { get; } = group;

        public string Type { get; } = group["Type"]?.ToString() ?? string.Empty;

        public int Priority { get; } = group["Priority"]?.Value<int>() ?? 0;

        /// <summary> The options of other groups that this one depends on. </summary>
        public HashSet<Guid> References { get; } = references;

        public JObject[] Options { get; } = ModConditions.GetOptions(group).ToArray();

        public JObject[] Containers { get; } = PmpExportPlan.GetContainers(group).ToArray();

        /// <summary> The settings in the format of Penumbra. </summary>
        public ulong Settings { get; set; } = settings;

        public bool IsSingle
            => Type is not ("Multi" or "Imc" or "Combining");

        public bool IsEnabled(int option)
            => IsSingle ? Settings == (ulong)option : (Settings & (1ul << option)) != 0;

        public void Enable(int option)
            => Settings = IsSingle ? (ulong)option : Settings | (1ul << option);
    }

    /// <summary> What some settings lead to. </summary>
    private sealed class Look
    {
        public readonly Dictionary<string, GroupState> Paths = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<IMetaIdentifier> Changes = [];

        /// <summary> A group that does not lead to the look of the snapshot. </summary>
        public GroupState? Mismatch;

        /// <summary> How close the look is to the snapshot. </summary>
        public int Score;
    }

    private readonly Dictionary<IMetaIdentifier, object> _state = Flatten(state);
    private readonly Dictionary<string, string> _files = new(plan.Files, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _swaps = new(plan.Swaps, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string FilePath, string Hash), bool> _comparisons = [];
    private readonly Dictionary<JObject, Dictionary<IMetaIdentifier, object>> _manipulations = [];
    private readonly Dictionary<JObject, (string GamePath, bool? Matches)[]> _paths = [];
    private readonly Dictionary<JObject, string[]> _defaultMatches = [];
    private readonly Dictionary<string, byte[]?> _gameFiles = [];
    private readonly HashSet<GearModel> _gear = plan.Files.Keys.Concat(plan.Swaps.Keys)
        .Select(GearModel.Parse).OfType<GearModel>().SelectMany(gear => new[] { gear, gear.GetPartOwner() }).ToHashSet();

    private readonly HashSet<GearModel> _modeledGear = plan.Files.Keys.Concat(plan.Swaps.Keys).Concat(plan.MissingPaths)
        .Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)).Select(GearModel.Parse).OfType<GearModel>().ToHashSet();

    /// <summary> Adds the options and returns the names of the mods that they are from. </summary>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    public List<string> Add(string modDirectory)
    {
        var result = new List<string>();
        if (!Directory.Exists(modDirectory))
            return result;

        var matches = new List<(Mod Mod, int Count)>();
        // Nearly all of the time goes into reading the mods, and only few of them have anything to do with the export.
        foreach (var installed in Directory.GetDirectories(modDirectory).AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads)
                     .Select(ReadUsedMod).OfType<InstalledMod>())
        {
            try
            {
                if (Prepare(installed) is not { Groups.Count: > 0 } mod)
                    continue;

                var count = mod.Groups.SelectMany(PmpExportPlan.GetContainers).Prepend(mod.Default)
                    .SelectMany(container => PmpExportPlan.GetPaths(container, "Files"))
                    .Where(file => _files.ContainsKey(file.GamePath) && IsSnapshotFile(file.GamePath, file.Target))
                    .Select(file => file.GamePath).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                if (count > 0)
                    matches.Add((mod, count));
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"[PMP] Skipped the installed mod in '{installed.Directory}': {ex.Message}");
            }
        }

        foreach (var (mod, _) in matches.OrderByDescending(match => match.Count)
                     .ThenBy(match => match.Mod.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (AddMod(mod))
                    result.Add(mod.Name);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[PMP] The options of '{mod.Name}' could not be used: {ex.Message}");
            }
        }

        return result;
    }

    private bool AddMod(Mod mod)
    {
        var defaults = ReadManipulations(mod.Default);
        var groups = FindGroups(mod);
        FindDependentSettings(groups, mod);

        // Leaves out one group after the other until the rest looks like the snapshot.
        Look look;
        while (true)
        {
            look = GetLook(groups, mod);
            if (look.Mismatch is { } mismatch)
            {
                PluginLog.Debug($"[PMP] Left out '{mismatch.Group["Name"]}' of '{mod.Name}', since its settings are unclear.");
                groups.Remove(mismatch);
                RemoveUnresolved(groups);
            }
            // Groups that only control others are of no use without them.
            else if (groups.RemoveAll(state => !IsRelevant(state.Group) && !IsReferenced(state, groups)) == 0)
            {
                break;
            }
        }

        if (groups.Count == 0)
            return false;

        // What the options replace has to show what the mod has without them.
        var defaultFiles = PmpExportPlan.GetPaths(mod.Default, "Files")
            .Where(file => File.Exists(file.Target)).DistinctBy(file => file.GamePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(file => file.GamePath, file => file.Target, StringComparer.OrdinalIgnoreCase);
        var defaultSwaps = PmpExportPlan.GetPaths(mod.Default, "FileSwaps")
            .DistinctBy(file => file.GamePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(file => file.GamePath, file => file.Target, StringComparer.OrdinalIgnoreCase);
        foreach (var path in look.Paths.Keys)
        {
            plan.Files.Remove(path);
            plan.Swaps.Remove(path);
            if (defaultFiles.TryGetValue(path, out var file))
                plan.OtherFiles[path] = file;
            else if (defaultSwaps.TryGetValue(path, out var swap))
                plan.Swaps[path] = swap;
        }

        foreach (var identifier in look.Changes)
        {
            plan.Manipulations.Remove(identifier);
            if (defaults.TryGetValue(identifier, out var entry))
                AddManipulation(plan.Manipulations, identifier, entry);
        }

        var ids = groups.SelectMany(state => state.Options.Prepend(state.Group)).Select(item => ModConditions.GetId(item))
            .OfType<Guid>().Distinct().ToDictionary(id => id, _ => Guid.NewGuid());
        foreach (var state in groups)
        {
            foreach (var container in PmpExportPlan.GetContainers(state.Group))
            {
                plan.ClaimedPaths.UnionWith(GetAllPaths(container));
                plan.ClaimedManipulations.UnionWith(ReadManipulations(container).Keys);
            }

            if (ReadImcIdentifier(state.Group) is { } identifier)
                plan.ClaimedManipulations.Add(identifier);
            plan.Groups.Add(CreateGroup(state, mod, ids));
        }

        AddUsedDefaults(groups, defaultFiles, defaultSwaps);
        return true;
    }

    /// <summary>
    /// A look only has the materials and textures of the options that were on. What the other options need can be part of the
    /// mod itself instead of the option, so without this they would be missing as soon as someone turns them on.
    /// </summary>
    private void AddUsedDefaults(IEnumerable<GroupState> groups, IReadOnlyDictionary<string, string> defaultFiles,
        IReadOnlyDictionary<string, string> defaultSwaps)
    {
        // Models only name the file of a material, but materials have the whole path of their textures.
        var unused = defaultFiles.Keys.Concat(defaultSwaps.Keys).Where(path => !IsKnown(path)).ToArray();
        var materials = unused.Where(path => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            .ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        var textures = unused.Where(path => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (materials.Count == 0 && textures.Count == 0)
            return;

        var pending = new Queue<(string GamePath, string FilePath)>(groups.SelectMany(state => state.Containers)
            .SelectMany(container => PmpExportPlan.GetPaths(container, "Files")));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var file))
        {
            if (!seen.Add(file.FilePath))
                continue;

            var used = Path.GetExtension(file.GamePath).ToLowerInvariant() switch
            {
                ".mdl" => ReadNames(file.FilePath, ReadMaterials).SelectMany(name => materials[Path.GetFileName(name)]),
                ".mtrl" => ReadNames(file.FilePath, ReadTextures).Select(GamePathUtil.Normalize).Where(textures.Contains),
                _ => []
            };
            foreach (var path in used.Where(path => !IsKnown(path)).ToArray())
                if (defaultFiles.TryGetValue(path, out var defaultFile))
                {
                    plan.OtherFiles[path] = defaultFile;
                    pending.Enqueue((path, defaultFile));
                }
                else
                {
                    plan.Swaps[path] = defaultSwaps[path];
                }
        }

        return;

        bool IsKnown(string path)
            => plan.Files.ContainsKey(path) || plan.Swaps.ContainsKey(path) || plan.OtherFiles.ContainsKey(path);
    }

    private static JObject CreateGroup(GroupState state, Mod mod, IReadOnlyDictionary<Guid, Guid> ids)
    {
        var group = (JObject)state.Group.DeepClone();
        group["DefaultSettings"] = state.Settings;
        group.Remove("Page");
        ModConditions.ReplaceIds(group, ids);
        var description = group["Description"]?.ToString();
        group["Description"] = string.IsNullOrWhiteSpace(description) ? $"From {mod.Name}." : $"{description}\n\nFrom {mod.Name}.";
        return group;
    }

    /// <summary> Finds the groups for the exported files, and those that they depend on, with the settings that fit best on their own. </summary>
    private List<GroupState> FindGroups(Mod mod)
    {
        var used = mod.Groups.Where(group => IsRelevant(group)).ToHashSet();
        var pending = new Queue<JObject>(used);
        while (pending.TryDequeue(out var group))
            foreach (var controller in mod.Groups.Where(other => HasAny(other, ModConditions.GetReferences(group) ?? [])))
                if (used.Add(controller))
                    pending.Enqueue(controller);

        var references = used.SelectMany(group => ModConditions.GetReferences(group) ?? []).ToHashSet();
        var result = new List<GroupState>();
        // The order matters, since the last one of several groups wins.
        foreach (var group in mod.Groups.Where(group => used.Contains(group) && !IsClaimed(group)))
        {
            if (ModConditions.GetReferences(group) is not { } own)
                continue;

            var isDependent = own.Count > 0 || HasAny(group, references);
            if (FindSettings(group, isDependent) is { } settings)
                result.Add(new GroupState(group, settings, own));
        }

        RemoveUnresolved(result);
        return result;

        static bool HasAny(JObject group, HashSet<Guid> ids)
            => ids.Count > 0 && ModConditions.GetOptions(group).Any(option => ModConditions.GetId(option) is { } id && ids.Contains(id));
    }

    /// <summary> Penumbra rejects the whole mod if a condition refers to an option that does not exist. </summary>
    private static void RemoveUnresolved(List<GroupState> groups)
    {
        HashSet<Guid> ids;
        do
        {
            ids = groups.SelectMany(state => state.Options).Select(option => ModConditions.GetId(option)).OfType<Guid>().ToHashSet();
        } while (groups.RemoveAll(state => !state.References.IsSubsetOf(ids)) > 0);
    }

    private static bool IsReferenced(GroupState state, IEnumerable<GroupState> groups)
        => state.Options.Any(option => ModConditions.GetId(option) is { } id && groups.Any(other => other.References.Contains(id)));

    /// <summary>
    /// The settings of groups that depend on each other cannot be told from their own files alone. This changes them step by
    /// step as long as that gets closer to the snapshot.
    /// </summary>
    private void FindDependentSettings(IReadOnlyList<GroupState> groups, Mod mod)
    {
        const int maximumRounds = 8;
        const int maximumTries = 5000;
        var dependent = groups.Where(state => state.References.Count > 0 || IsReferenced(state, groups)).ToArray();
        if (dependent.Length == 0)
            return;

        var tries = 0;
        var best = GetLook(groups, mod).Score;
        for (var round = 0; round < maximumRounds; ++round)
        {
            var previous = best;
            foreach (var state in dependent)
            {
                foreach (var settings in GetOtherSettings(state).ToArray())
                    Try(() => state.Settings = settings);

                // Some need several other options at once.
                foreach (var condition in state.Options.Prepend(state.Group).Select(item => item["Condition"]).OfType<JObject>())
                    Try(() => EnableAll(ModConditions.GetRequired(condition).ToHashSet()));
            }

            if (best == previous)
                return;
        }

        return;

        void Try(Action change)
        {
            if (++tries > maximumTries)
                return;

            var original = dependent.Select(state => state.Settings).ToArray();
            change();
            var score = GetLook(groups, mod).Score;
            if (score > best)
            {
                best = score;
                return;
            }

            foreach (var (state, settings) in dependent.Zip(original))
                state.Settings = settings;
        }

        void EnableAll(HashSet<Guid> ids)
        {
            foreach (var state in dependent)
                foreach (var (index, option) in state.Options.Index())
                    if (ModConditions.GetId(option) is { } id && ids.Contains(id))
                        state.Enable(index);
        }
    }

    private static IEnumerable<ulong> GetOtherSettings(GroupState state)
        => state.IsSingle
            ? Enumerable.Range(0, state.Options.Length).Select(index => (ulong)index)
            : Enumerable.Range(0, state.Options.Length).Select(index => state.Settings ^ (1ul << index));

    /// <summary> Compares what the settings of all groups lead to with the snapshot. </summary>
    private Look GetLook(IReadOnlyList<GroupState> groups, Mod mod)
    {
        const int mismatchScore = -10000;
        var enabled = groups.SelectMany(state => state.Options.Where((_, index) => state.IsEnabled(index)))
            .Select(option => ModConditions.GetId(option)).OfType<Guid>().ToHashSet();
        var look = new Look();
        // Penumbra lets the highest priority win, and the last one of those with the same priority.
        foreach (var state in groups.Reverse().OrderByDescending(state => state.Priority))
        {
            if (!ModConditions.Evaluate(state.Group["Condition"], enabled))
                continue;

            if (state.Type == "Imc" && HasSameParts(state, enabled) is { } sameParts)
                Count(state, sameParts && HasSameEntry(state.Group));
            foreach (var container in GetActive(state, enabled))
            {
                foreach (var (path, matches) in ComparePaths(container))
                    if (look.Paths.TryAdd(path, state))
                        Count(state, matches);
                foreach (var (identifier, entry) in ReadManipulations(container))
                    if (look.Changes.Add(identifier))
                    {
                        var matches = CompareChange(identifier, entry);
                        Count(state, matches);
                        // Settings that change something that the snapshot does not have are less likely.
                        if (matches == null)
                            --look.Score;
                    }
            }
        }

        look.Score += GetDefaultMatches(mod).Count(path => !look.Paths.ContainsKey(path));
        return look;

        void Count(GroupState state, bool? matches)
        {
            if (matches == false)
                look.Mismatch ??= state;
            look.Score += matches switch
            {
                true => 1,
                false => mismatchScore,
                _ => 0
            };
        }
    }

    /// <summary> The active parts of a group, those that win first. </summary>
    private static IEnumerable<JObject> GetActive(GroupState state, HashSet<Guid> enabled)
    {
        var active = state.Options.Index()
            .Where(item => state.IsEnabled(item.Index) && ModConditions.Evaluate(item.Item["Condition"], enabled)).ToArray();
        return state.Type switch
        {
            "Imc" => [],
            "Combining" => state.Containers.Skip(active.Aggregate(0, (index, item) => index | (1 << item.Index))).Take(1),
            _ => active.Select(item => item.Item).OrderByDescending(option => option["Priority"]?.Value<int>() ?? 0)
        };
    }

    /// <summary> Whether a group shows the same parts of the model as the snapshot, or null if it does not do anything. </summary>
    private bool? HasSameParts(GroupState state, HashSet<Guid> enabled)
    {
        var mask = state.Group["DefaultEntry"]?["AttributeMask"]?.Value<int>() ?? 0;
        foreach (var (index, option) in state.Options.Index())
        {
            if (!state.IsEnabled(index) || !ModConditions.Evaluate(option["Condition"], enabled))
                continue;
            if (option["IsDisableSubMod"]?.Value<bool>() == true)
                return null;

            mask ^= option["AttributeMask"]?.Value<int>() ?? 0;
        }

        return FindCurrentEntry(state.Group)?.AttributeMask == mask;
    }

    /// <summary>
    /// A group also sets the material and effects of the item, unless it only changes parts. Those of the mod can differ from
    /// the snapshot, for example if another mod changed them.
    /// </summary>
    private bool HasSameEntry(JObject group)
    {
        if (group["OnlyAttributes"]?.Value<bool>() == true || group["DefaultEntry"] is not JObject defaultEntry
            || FindCurrentEntry(group) is not { } current || ReadImcIdentifier(group) is not { } identifier)
            return true;

        var serialized = MetaDictionary.Serialize(identifier, current with { AttributeMask = 0 })["Manipulation"]!["Entry"]!;
        return new[] { "MaterialId", "DecalId", "VfxId", "MaterialAnimationId", "SoundId" }
            .All(name => serialized[name]?.Value<int>() == (defaultEntry[name]?.Value<int>() ?? 0));
    }

    /// <param name="group"> The group. </param>
    /// <param name="isDependent"> Whether something depends on the group or the other way around, so that it does not have to fit on its own. </param>
    private ulong? FindSettings(JObject group, bool isDependent)
    {
        var defaults = group["DefaultSettings"]?.Value<ulong>() ?? 0ul;
        var containers = PmpExportPlan.GetContainers(group).ToArray();
        switch (group["Type"]?.ToString())
        {
            case "Imc":
                return FindImcSettings(group) ?? (isDependent && FindCurrentEntry(group) != null ? defaults : null);
            case "Multi":
                return containers.Index().Where(item => Compare(item.Item) switch
                {
                    (0, 0, 0) => isDependent && (defaults & (1ul << item.Index)) != 0,
                    var (matches, mismatches, unknown) => mismatches == 0 && matches > 0 && matches >= unknown
                }).Aggregate(0ul, (settings, item) => settings | (1ul << item.Index));
            default:
            {
                var best = containers.Index().Select(item => (item.Index, Result: Compare(item.Item)))
                    .Where(item => item.Result.Mismatches == 0)
                    .OrderByDescending(item => item.Result.Matches).ThenBy(item => item.Result.Unknown)
                    .Cast<(int Index, (int Matches, int Mismatches, int Unknown) Result)?>().FirstOrDefault();
                if (!isDependent || best is { Result.Matches: > 0 } || containers.Length == 0)
                    return (ulong?)best?.Index;

                // Without any files to tell the options apart, the one that the mod starts with is the best guess.
                var original = (int)Math.Min(defaults, (ulong)containers.Length - 1);
                return best is { } other && Compare(containers[original]) is var result
                                         && (result.Mismatches > 0 || result.Unknown > other.Result.Unknown)
                    ? (ulong)other.Index
                    : (ulong)original;
            }
        }
    }

    private ImcEntry? FindCurrentEntry(JObject group)
        => ReadImcIdentifier(group) is not { } identifier
            ? null
            : state.Imc.TryGetValue(identifier, out var exact)
                ? exact
                : state.Imc.Where(change => (change.Key with { Variant = identifier.Variant }) == identifier)
                    .Select(change => (ImcEntry?)change.Value).FirstOrDefault();

    private ulong? FindImcSettings(JObject group)
    {
        if (FindCurrentEntry(group) is not { } current || group["DefaultEntry"] is not JObject defaultEntry)
            return null;

        var difference = current.AttributeMask ^ (defaultEntry["AttributeMask"]?.Value<int>() ?? 0);
        var settings = 0ul;
        foreach (var (index, option) in ModConditions.GetOptions(group).Index())
        {
            var mask = option["AttributeMask"]?.Value<int>() ?? 0;
            if (mask == 0 || (difference & mask) == 0)
                continue;
            if ((difference & mask) != mask)
                return null;

            settings |= 1ul << index;
            difference &= ~mask;
        }

        return difference == 0 ? settings : null;
    }

    private (int Matches, int Mismatches, int Unknown) Compare(JObject container)
    {
        var (matches, mismatches, unknown) = (0, 0, 0);
        foreach (var (_, result) in ComparePaths(container))
            Count(result);
        foreach (var (identifier, entry) in ReadManipulations(container))
            Count(CompareChange(identifier, entry));
        return (matches, mismatches, unknown);

        void Count(bool? result)
        {
            switch (result)
            {
                case true: ++matches; break;
                case false: ++mismatches; break;
                default: ++unknown; break;
            }
        }
    }

    /// <summary> Whether a change is part of the snapshot, or null if that is not known. </summary>
    private bool? CompareChange(IMetaIdentifier identifier, object entry)
        => _state.TryGetValue(identifier, out var current)
            ? current.Equals(entry)
            // The snapshot has all custom attributes and shapes that were set, so this one was not.
            : (identifier is AtrIdentifier or ShpIdentifier && IsExported(identifier))
              || (identifier is EqdpIdentifier model && model.GenderRace == race && IsExportedGear(model) == true
                  && getModelSettings(model) != (EqdpEntryInternal)entry)
              || (identifier is ImcIdentifier item && IsExportedGear(item) == true && IsOtherThanInGame(item, (ImcEntry)entry))
                ? false
                : null;

    /// <summary> A snapshot can lack changes that change nothing, but none of the others. </summary>
    private bool IsOtherThanInGame(ImcIdentifier identifier, ImcEntry entry)
    {
        var path = identifier.GamePathString();
        if (!_gameFiles.TryGetValue(path, out var file))
            _gameFiles[path] = file = readGameFile(path);
        return file != null && ImcFile.GetEntry(file, identifier.EquipSlot, identifier.Variant, out var exists) is var original && exists
               && original != entry;
    }

    private (string GamePath, bool? Matches)[] ComparePaths(JObject container)
    {
        if (!_paths.TryGetValue(container, out var result))
            _paths[container] = result = FindPaths(container).ToArray();
        return result;
    }

    private string[] GetDefaultMatches(Mod mod)
    {
        if (!_defaultMatches.TryGetValue(mod.Default, out var result))
            _defaultMatches[mod.Default] = result = ComparePaths(mod.Default).Where(file => file.Matches == true)
                .Select(file => file.GamePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return result;
    }

    /// <summary> Whether the files are the same as in the snapshot, or null if they are not exported. </summary>
    private IEnumerable<(string GamePath, bool? Matches)> FindPaths(JObject container)
    {
        foreach (var (path, file) in PmpExportPlan.GetPaths(container, "Files"))
            yield return (path, _files.ContainsKey(path) ? IsSnapshotFile(path, file) : _swaps.ContainsKey(path) || IsUnusedModel(path) ? false : null);
        foreach (var (path, target) in PmpExportPlan.GetPaths(container, "FileSwaps"))
            yield return (path, _swaps.TryGetValue(path, out var swap)
                ? string.Equals(swap, GamePathUtil.Normalize(target), StringComparison.OrdinalIgnoreCase)
                : _files.ContainsKey(path) || IsUnusedModel(path) ? false : null);
    }

    /// <summary> A look has all models that its character shows. So if it has none for an item, no option with one was on. </summary>
    private bool IsUnusedModel(string path)
        => race != GenderRace.Unknown && path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && !plan.MissingPaths.Contains(path)
           && GearModel.Parse(path) is { IsWeapon: false } gear && _gear.Contains(gear) && !_modeledGear.Contains(gear)
           && path.Contains($"c{race.ToRaceCode()}", StringComparison.OrdinalIgnoreCase);

    private bool IsSnapshotFile(string gamePath, string filePath)
    {
        var hash = _files[gamePath];
        if (!_comparisons.TryGetValue((filePath, hash), out var result))
            _comparisons[(filePath, hash)] = result = plan.GetSnapshotFile(hash, gamePath) is var file
                && (FileContent.IsSame(filePath, file) || (TextureContent.IsTexture(gamePath) && TextureContent.LooksSame(filePath, file)));
        return result;
    }

    /// <summary> Whether a group has an influence on what is exported. </summary>
    private bool IsRelevant(JObject group)
    {
        if (!ModConditions.GetOptions(group).Any())
            return false;

        if (ReadImcIdentifier(group) is { } imc)
            return IsExportedGear(imc) == true;

        return PmpExportPlan.GetContainers(group).Any(container
            => GetAllPaths(container).Any(path => _files.ContainsKey(path) || _swaps.ContainsKey(path))
               || ReadManipulations(container).Keys.Any(IsExported));
    }

    private bool IsExported(IMetaIdentifier identifier)
        => identifier switch
        {
            AtrIdentifier attribute => modelNames.Contains(attribute.Attribute.ToString()),
            ShpIdentifier shape => modelNames.Contains(shape.Shape.ToString()),
            _ => IsExportedGear(identifier) == true
        };

    /// <summary> Whether a change belongs to an exported item, or null if it does not belong to a certain item. </summary>
    private bool? IsExportedGear(IMetaIdentifier identifier)
    {
        GearModel? gear = identifier switch
        {
            ImcIdentifier change => GearModel.From(change),
            EqdpIdentifier change => new GearModel(change.SetId, change.Slot),
            EqpIdentifier change => new GearModel(change.SetId, change.Slot),
            _ => null
        };
        return gear is { } item ? _gear.Contains(item) : null;
    }

    private bool IsClaimed(JObject group)
        => (ReadImcIdentifier(group) is { } imc && plan.ClaimedManipulations.OfType<ImcIdentifier>()
               .Any(claimed => (claimed with { Variant = imc.Variant }) == imc))
           || PmpExportPlan.GetContainers(group).Any(container
               => GetAllPaths(container).Any(plan.ClaimedPaths.Contains)
                  || ReadManipulations(container).Keys.Any(plan.ClaimedManipulations.Contains));

    private static IEnumerable<string> GetAllPaths(JObject container)
        => PmpExportPlan.GetPaths(container, "Files").Concat(PmpExportPlan.GetPaths(container, "FileSwaps"))
            .Select(path => path.GamePath);

    private static ImcIdentifier? ReadImcIdentifier(JObject group)
        => group["Type"]?.ToString() == "Imc" ? ImcIdentifier.FromJson(group["Identifier"] as JObject) : null;

    /// <summary> Reads a mod that has any of the exported files, in the current format of Penumbra, or in the older one with a file for each group. </summary>
    /// <returns> Null if the mod has none of the exported files. Runs for several mods at once, so this only reads. </returns>
    private InstalledMod? ReadUsedMod(string directory)
    {
        try
        {
            // Exports of Dellow are skipped, since they would only lead back to the same incomplete options.
            return InstalledMod.Read(directory) is { } mod
                   && mod.Containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files")).Any(file => _files.ContainsKey(file.GamePath))
                ? mod
                : null;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Skipped the installed mod in '{directory}': {ex.Message}");
            return null;
        }
    }

    private Mod Prepare(InstalledMod mod)
    {
        var directory = mod.Directory;
        var containers = mod.Containers.ToArray();
        foreach (var container in containers)
            UseFullPaths(container, directory);
        RemoveExcluded(containers);
        RemoveCustomization(containers);
        RemoveOtherGear(containers);
        return new Mod(mod.Info.Name, directory, mod.Default, mod.Groups.FindAll(IsKnownType));
    }

    /// <summary> What a group of any other kind does is not known, so its options could change the look. </summary>
    private static bool IsKnownType(JObject group)
        => group["Type"]?.ToString() is null or "" or "Single" or "Multi" or "Imc" or "Combining";

    private static void UseFullPaths(JObject container, string directory)
    {
        if (container["Files"] is not JObject files)
            return;

        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        foreach (var file in files.Properties().ToArray())
        {
            var path = Path.GetFullPath(Path.Combine(root, file.Value.ToString().Replace('\\', '/').TrimStart('/')));
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                file.Value = path;
            else
                file.Remove();
        }
    }

    /// <summary> The options must not bring back what someone chose not to export, such as emotes. </summary>
    private void RemoveExcluded(IEnumerable<JObject> containers)
    {
        var hasAnimations = _files.Keys.Concat(_swaps.Keys).Any(IsAnimation);
        foreach (var file in containers.SelectMany(container => new[] { container["Files"], container["FileSwaps"] }).OfType<JObject>()
                     .SelectMany(files => files.Properties()).ToArray())
        {
            var path = GamePathUtil.Normalize(file.Name);
            if (plan.ExcludedPaths.Contains(path) || (!hasAnimations && IsAnimation(path)))
                file.Remove();
        }

        return;

        static bool IsAnimation(string path)
            => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".tmb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Mods for clothes can come with a skin or hair, also for other races. The options only have these if the export has
    /// something of that kind.
    /// </summary>
    private void RemoveCustomization(IReadOnlyList<JObject> containers)
    {
        var exported = _files.Keys.Concat(_swaps.Keys).Select(CustomizationFiles.GetKind).OfType<string>().ToHashSet();
        foreach (var manipulation in containers.Select(container => container["Manipulations"]).OfType<JArray>()
                     .SelectMany(manipulations => manipulations.OfType<JObject>()).ToArray())
            if (manipulation["Type"]?.ToString() is "Rsp" or "Est"
                && Flatten(new JArray(manipulation.DeepClone()).ToObject<MetaDictionary>()!).Keys.Any(IsLeftOut))
                manipulation.Remove();

        var files = containers.SelectMany(container => new[] { container["Files"], container["FileSwaps"] }).OfType<JObject>()
            .SelectMany(files => files.Properties()).ToArray();
        var kept = new List<JProperty>();
        var removed = new List<JProperty>();
        foreach (var file in files)
        {
            var path = GamePathUtil.Normalize(file.Name);
            if (CustomizationFiles.GetKind(path) is { } kind && !exported.Contains(kind)
                                                             && !CustomizationFiles.IsMadeForGear(path, ReadShader(file)))
                removed.Add(file);
            else
                kept.Add(file);
        }

        // The textures of the skin can be in other folders. Those next to it can also be for nails and the like.
        var skin = ReadUsed(removed);
        var others = ReadUsed(kept);
        foreach (var file in kept.Where(file => IsTexture(file) && GetName(file) is var name && skin.Contains(name) && !others.Contains(name)
                                                && !_files.ContainsKey(name) && !_swaps.ContainsKey(name)))
            file.Remove();
        foreach (var file in removed.Where(file => !IsTexture(file) || !others.Contains(GetName(file))))
            file.Remove();
        return;

        bool IsLeftOut(IMetaIdentifier change)
            => change switch
            {
                RspIdentifier => plan.Manipulations.Rsp.Count == 0,
                EstIdentifier { Slot: EstType.Hair or EstType.Face } bones => !plan.Manipulations.Est.ContainsKey(bones)
                                                                             && !exported.Contains(bones.Slot == EstType.Hair ? "hair" : "face"),
                _ => false
            };

        static string GetName(JProperty file)
            => GamePathUtil.Normalize(file.Name);

        static bool IsTexture(JProperty file)
            => file.Name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase);

        static bool IsMaterial(JProperty file)
            => file.Name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

        static IEnumerable<string> ReadShader(JProperty file)
            => IsMaterial(file) ? ReadNames(file.Value.ToString(), data => [new MtrlFile(data).ShaderPackage.Name]) : [];

        static HashSet<string> ReadUsed(IEnumerable<JProperty> files)
            => files.Where(IsMaterial).Select(file => file.Value.ToString()).Distinct().SelectMany(path => ReadNames(path, ReadTextures))
                .Select(GamePathUtil.Normalize).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> Mods for a whole outfit often have options that change all of its items at once. Only the exported ones are needed. </summary>
    private void RemoveOtherGear(IReadOnlyList<JObject> containers)
    {
        var others = containers.SelectMany(container => new[] { container["Files"], container["FileSwaps"] }).OfType<JObject>()
            .SelectMany(files => files.Properties()).Where(file => IsOtherGear(GamePathUtil.Normalize(file.Name))).ToArray();
        // Models may use materials that are named after another item, and materials such textures.
        Remove(".mdl", []);
        Remove(".mtrl", ReadAll(".mdl", ReadMaterials));
        Remove(".tex", ReadAll(".mtrl", ReadTextures));

        foreach (var manipulation in containers.Select(container => container["Manipulations"]).OfType<JArray>()
                     .SelectMany(manipulations => manipulations.OfType<JObject>()).ToArray())
            if (manipulation["Type"]?.ToString() is "Imc" or "Eqp" or "Eqdp"
                && Flatten(new JArray(manipulation.DeepClone()).ToObject<MetaDictionary>()!).Keys.Any(change => IsExportedGear(change) == false))
                manipulation.Remove();
        return;

        bool IsOtherGear(string path)
            => GearModel.Parse(path) is { } gear && !_gear.Contains(gear) && !_files.ContainsKey(path) && !_swaps.ContainsKey(path);

        // Models only name the file of a material.
        void Remove(string extension, IEnumerable<string> used)
        {
            var files = others.Where(file => file.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (files.Length == 0)
                return;

            var names = used.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.Where(file => !names.Contains(Path.GetFileName(GamePathUtil.Normalize(file.Name)))))
                file.Remove();
        }

        // Only runs if there is something to remove.
        IEnumerable<string> ReadAll(string extension, Func<byte[], IEnumerable<string>> read)
            => _files.Select(file => (GamePath: file.Key, FilePath: plan.GetSnapshotFile(file.Value, file.Key)))
                .Concat(containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files"))
                    .Select(file => (file.GamePath, FilePath: file.Target)))
                .Where(file => file.GamePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                .Select(file => file.FilePath).Distinct().SelectMany(path => ReadNames(path, read));
    }

    private static IEnumerable<string> ReadMaterials(byte[] model)
        => new MdlFile(model).Materials;

    private static IEnumerable<string> ReadTextures(byte[] material)
        => new MtrlFile(material).Textures.SelectMany(texture
            => GamePaths.Tex.HandleDx11Path(texture, out var path) ? new[] { path, texture.Path } : [texture.Path]);

    private static IEnumerable<string> ReadNames(string filePath, Func<byte[], IEnumerable<string>> read)
    {
        try
        {
            return read(File.ReadAllBytes(filePath)).ToArray();
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Could not read what '{filePath}' uses: {ex.Message}");
            return [];
        }
    }

    private Dictionary<IMetaIdentifier, object> ReadManipulations(JObject container)
    {
        if (!_manipulations.TryGetValue(container, out var result))
            _manipulations[container] = result = container["Manipulations"] is JArray { Count: > 0 } manipulations
                ? Flatten(manipulations.ToObject<MetaDictionary>()!)
                : [];
        return result;
    }

    private static Dictionary<IMetaIdentifier, object> Flatten(MetaDictionary manipulations)
    {
        var result = new Dictionary<IMetaIdentifier, object>();
        foreach (var entries in new IEnumerable[]
                 {
                     manipulations.Imc, manipulations.Eqp, manipulations.Eqdp, manipulations.Est, manipulations.Gmp,
                     manipulations.Rsp, manipulations.Atch, manipulations.Shp, manipulations.Atr
                 })
            foreach (dynamic entry in entries)
                result[(IMetaIdentifier)entry.Key] = (object)entry.Value;
        foreach (var identifier in manipulations.GlobalEqp)
            result[identifier] = true;
        return result;
    }

    private static void AddManipulation(MetaDictionary target, IMetaIdentifier identifier, object entry)
    {
        switch (identifier)
        {
            case ImcIdentifier id: target.TryAdd(id, (ImcEntry)entry); break;
            case EqpIdentifier id: target.TryAdd(id, (EqpEntryInternal)entry); break;
            case EqdpIdentifier id: target.TryAdd(id, (EqdpEntryInternal)entry); break;
            case EstIdentifier id: target.TryAdd(id, (EstEntry)entry); break;
            case GmpIdentifier id: target.TryAdd(id, (GmpEntry)entry); break;
            case RspIdentifier id: target.TryAdd(id, (RspEntry)entry); break;
            case AtchIdentifier id: target.TryAdd(id, (Penumbra.GameData.Files.AtchStructs.AtchEntry)entry); break;
            case ShpIdentifier id: target.TryAdd(id, (ShpEntry)entry); break;
            case AtrIdentifier id: target.TryAdd(id, (AtrEntry)entry); break;
            case GlobalEqpManipulation id: target.TryAdd(id); break;
        }
    }
}
