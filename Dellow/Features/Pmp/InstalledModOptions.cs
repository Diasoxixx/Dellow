using System.Collections;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary>
/// Finds the mods that a snapshot was made with among the installed ones, and brings back all options that they have for the
/// exported files. The options start with the settings that lead to the look of the snapshot. A group for which no such
/// settings can be found is left out, so that the exported look never changes.
/// </summary>
/// <param name="plan"> The export to add the options to. </param>
/// <param name="state"> Everything the mods had changed when the snapshot was saved. </param>
public sealed partial class InstalledModOptions(PmpExportPlan plan, MetaDictionary state)
{
    private sealed record Mod(string Name, string Directory, JObject Default, List<JObject> Groups);

    /// <param name="Settings"> The settings in the format of Penumbra. </param>
    /// <param name="Active"> The active parts of the group, those that win first. </param>
    private sealed record GroupState(JObject Group, ulong Settings, IReadOnlyList<JObject> Active);

    private readonly Dictionary<IMetaIdentifier, object> _state = Flatten(state);
    private readonly Dictionary<string, string> _files = new(plan.Files, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _swaps = new(plan.Swaps, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string FilePath, string Hash), bool> _comparisons = [];
    private readonly HashSet<(PrimaryId Id, EquipSlot Slot)> _gear = plan.Files.Keys.Concat(plan.Swaps.Keys)
        .Select(ParseGear).OfType<(PrimaryId, EquipSlot)>().ToHashSet();

    /// <summary> Adds the options and returns the names of the mods that they are from. </summary>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    /// <param name="modelNames"> The custom attributes and shapes of the exported models. </param>
    public List<string> Add(string modDirectory, IReadOnlySet<string> modelNames)
    {
        var result = new List<string>();
        if (!Directory.Exists(modDirectory))
            return result;

        var matches = new List<(Mod Mod, int Count)>();
        foreach (var directory in Directory.EnumerateDirectories(modDirectory))
        {
            try
            {
                if (ReadMod(directory) is not { Groups.Count: > 0 } mod)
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
                PluginLog.Verbose($"[PMP] Skipped the installed mod in '{directory}': {ex.Message}");
            }
        }

        foreach (var (mod, _) in matches.OrderByDescending(match => match.Count)
                     .ThenBy(match => match.Mod.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (AddMod(mod, modelNames))
                    result.Add(mod.Name);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[PMP] The options of '{mod.Name}' could not be used: {ex.Message}");
            }
        }

        return result;
    }

    private bool AddMod(Mod mod, IReadOnlySet<string> modelNames)
    {
        var defaults = ReadManipulations(mod.Default);
        var groups = mod.Groups.Where(group => IsRelevant(group, modelNames) && !IsClaimed(group))
            .Select(FindSettings).OfType<GroupState>().ToList();

        // Leaves out one group after the other until the rest looks like the snapshot.
        Dictionary<string, GroupState> paths;
        Dictionary<IMetaIdentifier, GroupState> changes;
        while (FindMismatch(groups, out paths, out changes) is { } mismatch)
        {
            PluginLog.Debug($"[PMP] Left out '{mismatch.Group["Name"]}' of '{mod.Name}', since its settings are unclear.");
            groups.Remove(mismatch);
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
        foreach (var path in paths.Keys)
        {
            plan.Files.Remove(path);
            plan.Swaps.Remove(path);
            if (defaultFiles.TryGetValue(path, out var file))
                plan.OtherFiles[path] = file;
            else if (defaultSwaps.TryGetValue(path, out var swap))
                plan.Swaps[path] = swap;
        }

        foreach (var identifier in changes.Keys)
        {
            plan.Manipulations.Remove(identifier);
            if (defaults.TryGetValue(identifier, out var entry))
                AddManipulation(plan.Manipulations, identifier, entry);
        }

        foreach (var state in groups)
        {
            foreach (var container in PmpExportPlan.GetContainers(state.Group))
            {
                plan.ClaimedPaths.UnionWith(GetAllPaths(container));
                plan.ClaimedManipulations.UnionWith(ReadManipulations(container).Keys);
            }

            if (ReadImcIdentifier(state.Group) is { } identifier)
                plan.ClaimedManipulations.Add(identifier);
            plan.Groups.Add(CreateGroup(state, mod));
        }

        return true;
    }

    private static JObject CreateGroup(GroupState state, Mod mod)
    {
        var group = (JObject)state.Group.DeepClone();
        group["DefaultSettings"] = state.Settings;
        // The identifiers would refer to the original mod.
        group.Remove("Id");
        group.Remove("Page");
        foreach (var option in (group["Options"] as JArray ?? []).OfType<JObject>())
            option.Remove("Id");
        var description = group["Description"]?.ToString();
        group["Description"] = string.IsNullOrWhiteSpace(description) ? $"From {mod.Name}." : $"{description}\n\nFrom {mod.Name}.";
        return group;
    }

    /// <summary> Finds a group that does not lead to the look of the snapshot, and otherwise what is set by which group. </summary>
    private GroupState? FindMismatch(IReadOnlyList<GroupState> groups, out Dictionary<string, GroupState> paths,
        out Dictionary<IMetaIdentifier, GroupState> changes)
    {
        paths = new Dictionary<string, GroupState>(StringComparer.OrdinalIgnoreCase);
        changes = [];
        // Penumbra lets the highest priority win, and the last one of those with the same priority.
        foreach (var group in groups.Reverse().OrderByDescending(group => group.Group["Priority"]?.Value<int>() ?? 0))
        {
            foreach (var container in group.Active)
            {
                foreach (var (path, matches) in ComparePaths(container))
                    if (paths.TryAdd(path, group) && matches == false)
                        return group;
                foreach (var (identifier, entry) in ReadManipulations(container))
                    if (changes.TryAdd(identifier, group) && _state.TryGetValue(identifier, out var current) && !current.Equals(entry))
                        return group;
            }
        }

        return null;
    }

    private GroupState? FindSettings(JObject group)
    {
        var containers = PmpExportPlan.GetContainers(group).ToArray();
        switch (group["Type"]?.ToString())
        {
            case "Imc":
                return FindImcSettings(group);
            case "Multi":
            {
                var active = containers.Index().Where(item => Compare(item.Item) is { Mismatches: 0, Matches: > 0 } result
                                                              && result.Matches >= result.Unknown).ToArray();
                return new GroupState(group, active.Aggregate(0ul, (settings, item) => settings | (1ul << item.Index)),
                    active.OrderByDescending(item => item.Item["Priority"]?.Value<int>() ?? 0).Select(item => item.Item).ToArray());
            }
            default:
            {
                var best = containers.Index().Select(item => (item.Index, item.Item, Result: Compare(item.Item)))
                    .Where(item => item.Result.Mismatches == 0)
                    .OrderByDescending(item => item.Result.Matches).ThenBy(item => item.Result.Unknown)
                    .Cast<(int Index, JObject Container, (int Matches, int Mismatches, int Unknown) Result)?>().FirstOrDefault();
                return best == null ? null : new GroupState(group, (ulong)best.Value.Index, [best.Value.Container]);
            }
        }
    }

    private GroupState? FindImcSettings(JObject group)
    {
        if (ReadImcIdentifier(group) is not { } identifier || group["DefaultEntry"] is not JObject defaultEntry)
            return null;

        var current = state.Imc.TryGetValue(identifier, out var exact)
            ? exact
            : state.Imc.Where(change => (change.Key with { Variant = identifier.Variant }) == identifier)
                .Select(change => (ImcEntry?)change.Value).FirstOrDefault();
        if (current == null)
            return null;

        var difference = current.Value.AttributeMask ^ (defaultEntry["AttributeMask"]?.Value<int>() ?? 0);
        var settings = 0ul;
        foreach (var (index, option) in (group["Options"] as JArray ?? []).OfType<JObject>().Index())
        {
            var mask = option["AttributeMask"]?.Value<int>() ?? 0;
            if (mask == 0 || (difference & mask) == 0)
                continue;
            if ((difference & mask) != mask)
                return null;

            settings |= 1ul << index;
            difference &= ~mask;
        }

        return difference == 0 ? new GroupState(group, settings, []) : null;
    }

    private (int Matches, int Mismatches, int Unknown) Compare(JObject container)
    {
        var (matches, mismatches, unknown) = (0, 0, 0);
        foreach (var (_, result) in ComparePaths(container))
            Count(result);
        foreach (var (identifier, entry) in ReadManipulations(container))
            Count(_state.TryGetValue(identifier, out var current) ? current.Equals(entry) : null);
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

    /// <summary> Whether the files are the same as in the snapshot, or null if they are not exported. </summary>
    private IEnumerable<(string GamePath, bool? Matches)> ComparePaths(JObject container)
    {
        foreach (var (path, file) in PmpExportPlan.GetPaths(container, "Files"))
            yield return (path, _files.ContainsKey(path) ? IsSnapshotFile(path, file) : _swaps.ContainsKey(path) ? false : null);
        foreach (var (path, target) in PmpExportPlan.GetPaths(container, "FileSwaps"))
            yield return (path, _swaps.TryGetValue(path, out var swap)
                ? string.Equals(swap, GamePathUtil.Normalize(target), StringComparison.OrdinalIgnoreCase)
                : _files.ContainsKey(path) ? false : null);
    }

    private bool IsSnapshotFile(string gamePath, string filePath)
    {
        var hash = _files[gamePath];
        if (!_comparisons.TryGetValue((filePath, hash), out var result))
            _comparisons[(filePath, hash)] = result = HaveSameContent(filePath, plan.GetSnapshotFile(hash, gamePath));
        return result;
    }

    private static bool HaveSameContent(string left, string right)
    {
        var (leftInfo, rightInfo) = (new FileInfo(left), new FileInfo(right));
        if (!leftInfo.Exists || !rightInfo.Exists || leftInfo.Length != rightInfo.Length)
            return false;

        using var leftStream = leftInfo.OpenRead();
        using var rightStream = rightInfo.OpenRead();
        var (leftBuffer, rightBuffer) = (new byte[81920], new byte[81920]);
        while (true)
        {
            var count = leftStream.ReadAtLeast(leftBuffer, leftBuffer.Length, false);
            if (rightStream.ReadAtLeast(rightBuffer, rightBuffer.Length, false) != count
                || !leftBuffer.AsSpan(0, count).SequenceEqual(rightBuffer.AsSpan(0, count)))
                return false;
            if (count < leftBuffer.Length)
                return true;
        }
    }

    /// <summary> Whether a group has an influence on what is exported, with settings that do not depend on other groups. </summary>
    private bool IsRelevant(JObject group, IReadOnlySet<string> modelNames)
    {
        var options = (group["Options"] as JArray ?? []).OfType<JObject>().ToArray();
        if (options.Length == 0 || options.Prepend(group).Any(item => HasValue(item, "Condition") || HasValue(item, "ParentSetting")))
            return false;

        if (ReadImcIdentifier(group) is { } imc)
            return _gear.Contains((imc.PrimaryId, imc.EquipSlot));

        return PmpExportPlan.GetContainers(group).Any(container
            => GetAllPaths(container).Any(path => _files.ContainsKey(path) || _swaps.ContainsKey(path))
               || ReadManipulations(container).Keys.Any(IsExported));

        bool IsExported(IMetaIdentifier identifier)
            => identifier switch
            {
                AtrIdentifier attribute => modelNames.Contains(attribute.Attribute.ToString()),
                ShpIdentifier shape => modelNames.Contains(shape.Shape.ToString()),
                ImcIdentifier change => _gear.Contains((change.PrimaryId, change.EquipSlot)),
                EqdpIdentifier change => _gear.Contains((change.SetId, change.Slot)),
                EqpIdentifier change => _gear.Contains((change.SetId, change.Slot)),
                _ => false
            };

        static bool HasValue(JObject item, string name)
            => item[name] is { Type: not JTokenType.Null };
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
    private Mod? ReadMod(string directory)
    {
        var metaFile = Path.Combine(directory, "meta.json");
        if (!File.Exists(metaFile))
            return null;

        const int singleFileVersion = 4;
        var meta = JObject.Parse(File.ReadAllText(metaFile));
        // Exports of Dellow would only lead back to the same incomplete options.
        if (meta["Author"]?.ToString() == Packaging.ModMetadataBuilder.ExportAuthor)
            return null;

        JObject? defaults;
        List<JObject> groups;
        if (meta["FileVersion"]?.Value<int>() >= singleFileVersion)
        {
            defaults = meta["DefaultData"] as JObject;
            groups = (meta["Groups"] as JArray ?? []).OfType<JObject>().ToList();
        }
        else
        {
            var defaultFile = Path.Combine(directory, "default_mod.json");
            defaults = File.Exists(defaultFile) ? JObject.Parse(File.ReadAllText(defaultFile)) : null;
            groups = Directory.EnumerateFiles(directory, "group_*.json").Order(StringComparer.OrdinalIgnoreCase)
                .Select(file => JObject.Parse(File.ReadAllText(file))).ToList();
        }

        defaults ??= [];
        var containers = groups.SelectMany(PmpExportPlan.GetContainers).Prepend(defaults).ToArray();
        if (!containers.SelectMany(container => PmpExportPlan.GetPaths(container, "Files")).Any(file => _files.ContainsKey(file.GamePath)))
            return null;

        foreach (var container in containers)
            UseFullPaths(container, directory);
        return new Mod(meta["Name"]?.ToString() ?? Path.GetFileName(directory), directory, defaults, groups);
    }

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

    private static Dictionary<IMetaIdentifier, object> ReadManipulations(JObject container)
        => container["Manipulations"] is JArray { Count: > 0 } manipulations
            ? Flatten(manipulations.ToObject<MetaDictionary>()!)
            : [];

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

    /// <summary> The item that a model, material or texture is named after. </summary>
    internal static (PrimaryId Id, EquipSlot Slot)? ParseGear(string gamePath)
    {
        var match = GearFileRegex().Match(gamePath);
        return match.Success && Names.SuffixToEquipSlot.TryGetValue(match.Groups["slot"].Value.ToLowerInvariant(), out var slot)
            ? (new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)), slot)
            : null;
    }

    [GeneratedRegex(
        @"^chara/(equipment/e|accessory/a)(?<id>\d{4})/(model|material|texture)/(.*/)?[^/]*c\d{4}[ea]\k<id>_(?<slot>[a-z]{3})[_.][^/]*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearFileRegex();
}
