using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Mods;
using Dellow.Features.Pmp;
using Dellow.Services.MaterialFixes;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary> The model of a tail in an installed mod or a saved look. </summary>
/// <param name="Folder"> The full path of the mod or look. </param>
/// <param name="Race"> Who the tail is for. </param>
/// <param name="Id"> The number of the tail that it replaces. </param>
/// <param name="Group"> The number of the option group that has it, or -1 if the mod always uses it. </param>
/// <param name="Container"> The number of the option in the group. </param>
/// <param name="OptionName"> The name of the option, or null if there is none. </param>
/// <param name="FilePath"> The full path of the model. </param>
/// <param name="HasEars"> Whether there are ears in the model. </param>
public sealed record TailChoice(string Folder, string Name, GenderRace Race, PrimaryId Id, int Group, int Container, string? OptionName,
    string FilePath, bool HasEars, bool IsLook = false);

/// <summary> What the user has set for a mod in Penumbra. </summary>
/// <param name="Options"> The names of the options that are on, by the name of their group. </param>
public sealed record ModOptionSettings(bool IsEnabled, IReadOnlyDictionary<string, List<string>> Options);

/// <summary> Finds the tails in the mods of Penumbra and in saved looks, and what else belongs to them. </summary>
public static partial class TailMods
{
    // More at once would only be slower on a hard disk, and the game is still running.
    private const int MaximumThreads = 4;
    private const int SecondClanOffset = 100;

    /// <summary> All tails of all mods and then of all looks, sorted by their names. What cannot be read is left out. </summary>
    /// <param name="modDirectory"> Where Penumbra keeps the installed mods. </param>
    /// <param name="workingDirectory"> Where the looks are saved. </param>
    public static IReadOnlyList<TailChoice> Find(string modDirectory, string workingDirectory)
        => [.. Find(modDirectory, FindInMod), .. Find(workingDirectory, FindInLook)];

    private static TailChoice[] Find(string directory, Func<string, IEnumerable<TailChoice>> find)
        => !Directory.Exists(directory)
            ? []
            : Directory.GetDirectories(directory).AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads).SelectMany(folder =>
            {
                try
                {
                    return find(folder).ToArray();
                }
                catch (Exception ex)
                {
                    PluginLog.Verbose($"No tails were found in '{folder}': {ex.Message}");
                    return [];
                }
            }).ToArray().OrderBy(choice => choice.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    private static IEnumerable<TailChoice> FindInMod(string folder)
    {
        // Almost no mod has a tail, and some of the others have thousands of files.
        if (!Directory.EnumerateFiles(folder, "*.json").Any(file => File.ReadAllText(file).Contains("_til.mdl", StringComparison.OrdinalIgnoreCase))
            || InstalledMod.Read(folder, true) is not { } mod)
            return [];

        return FindTails(folder, mod);
    }

    /// <summary> Only what the newest version of the look has. </summary>
    private static IEnumerable<TailChoice> FindInLook(string folder)
    {
        var paths = SnapshotPaths.From(folder);
        if (!File.Exists(paths.SnapshotFile) || File.ReadAllText(paths.SnapshotFile) is not { } text
            || !text.Contains("_til.mdl", StringComparison.OrdinalIgnoreCase) || JsonConvert.DeserializeObject<SnapshotInfo>(text) is not { } info)
            return [];

        var result = new List<TailChoice>();
        foreach (var (gamePath, hash) in FileMapUtil.ResolveFileMap(info, info.CurrentFileMapId))
            if (TryParse(gamePath, out var race, out var id) && paths.FindAnyExistingHashedFilePath(hash) is { } file && FindEars(file) is { } hasEars)
                result.Add(new TailChoice(folder, Path.GetFileName(folder), race, id, -1, 0, null, file, hasEars, true));
        return LeaveOutHidden(result);
    }

    /// <summary> The game shows the first clan's model for both clans of Au Ra, so a second one at the higher number is never seen. </summary>
    private static IEnumerable<TailChoice> LeaveOutHidden(List<TailChoice> found)
        => found.Where(choice => choice.Race is not (GenderRace.AuRaMale or GenderRace.AuRaFemale) || choice.Id.Id <= SecondClanOffset
            || !found.Exists(other => other.Race == choice.Race && other.Id.Id == choice.Id.Id - SecondClanOffset));

    private static bool TryParse(string gamePath, out GenderRace race, out PrimaryId id)
    {
        var match = ModelRegex().Match(gamePath);
        race = match.Success ? Names.GenderRaceFromCode(match.Groups["race"].Value) : GenderRace.Unknown;
        id = match.Success ? new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)) : default;
        return TailFitter.HasTail(race);
    }

    private static IEnumerable<TailChoice> FindTails(string folder, InstalledMod mod)
    {
        var found = new List<TailChoice>();
        var ears = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        Add(mod.Default, -1, 0, null);
        foreach (var (group, data) in mod.Groups.Index())
            foreach (var (number, container) in PmpExportPlan.GetContainers(data).Index())
                Add(container, group, number, GetOptionName(data, container, number));

        return LeaveOutHidden(found);

        void Add(JObject container, int group, int number, string? option)
        {
            foreach (var (gamePath, target) in PmpExportPlan.GetPaths(container, "Files"))
            {
                if (!TryParse(gamePath, out var race, out var id) || mod.GetFilePath(target) is not { } file)
                    continue;

                if (found.Exists(other => other.Race == race && other.Id == id && other.FilePath.Equals(file, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!ears.TryGetValue(file, out var hasEars))
                    ears[file] = hasEars = FindEars(file);
                if (hasEars is { } known)
                    found.Add(new TailChoice(folder, mod.Info.Name, race, id, group, number, option, file, known));
            }
        }
    }

    private static string? GetOptionName(JObject group, JObject container, int number)
    {
        var name = container["Name"]?.ToString();
        if (string.IsNullOrWhiteSpace(name) && PmpExportPlan.IsCombining(group))
            name = string.Join(", ", (group["Options"] as JArray ?? []).Index().Where(item => (number & (1 << item.Index)) != 0)
                .Select(item => item.Item["Name"]?.ToString()));
        return string.IsNullOrWhiteSpace(name) ? $"Option {number + 1}" : name;
    }

    /// <returns> Null if the model is missing or damaged. </returns>
    private static bool? FindEars(string file)
    {
        try
        {
            return File.Exists(file) ? TailEars.HasEars(new MdlFile(File.ReadAllBytes(file)), _ => true) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"The tail '{file}' could not be read: {ex.Message}");
            return null;
        }
    }

    private static SnapshotMixer.Look ReadLook(TailChoice choice)
    {
        var paths = SnapshotPaths.From(choice.Folder);
        var info = File.Exists(paths.SnapshotFile) ? JsonConvert.DeserializeObject<SnapshotInfo>(File.ReadAllText(paths.SnapshotFile)) : null;
        if (info == null)
            throw new FileNotFoundException($"The look '{choice.Name}' is not there anymore.");

        var files = FileMapUtil.ResolveFileMap(info, info.CurrentFileMapId);
        var swaps = FileMapUtil.ResolveFileSwaps(info, info.CurrentFileMapId);
        MaterialFixStore.Apply(paths, files, swaps);
        PenumbraMetaCodec.TryParse(FileMapUtil.ResolveManipulation(info, info.CurrentFileMapId), out var changes);
        var look = new SnapshotMixer.Look(paths, [], files, swaps, changes ?? new MetaDictionary(), null);
        try
        {
            // What makes the tail larger or smaller is not in the files.
            var saved = SnapshotMixer.ReadLookAsync(choice.Folder).GetAwaiter().GetResult();
            return SnapshotRaceConverter.GetGenderRace(saved.Design) == choice.Race ? look with { Design = saved.Design, CustomizePlus = saved.CustomizePlus } : look;
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"The size of the tail of '{choice.Name}' is not known: {ex.Message}");
            return look;
        }
    }

    /// <summary> Everything that a mod or look changes while it shows this tail. </summary>
    /// <param name="settings"> What is set in Penumbra, or null for what the mod starts with. </param>
    internal static SnapshotMixer.Look Read(TailChoice choice, ModOptionSettings? settings)
    {
        if (choice.IsLook)
            return ReadLook(choice);

        var mod = InstalledMod.Read(choice.Folder, true) ?? throw new FileNotFoundException($"'{choice.Name}' is not there anymore.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var changes = new MetaDictionary();
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Another option may be on that has a tail of its own.
        AddFile(SnapshotRaceConverter.GetTailModelPath(choice.Race, choice.Id), choice.FilePath);
        // Of two groups that change the same, the one with the higher priority wins, or else the last one.
        foreach (var (index, group) in mod.Groups.Index().Reverse().OrderByDescending(item => item.Item["Priority"]?.Value<int>() ?? 0))
            foreach (var container in GetUsed(group, index == choice.Group ? choice.Container : null, settings))
                Add(container);
        Add(mod.Default);
        return new SnapshotMixer.Look(SnapshotPaths.From(choice.Folder), [], files, swaps, changes, null) { OtherFiles = known };

        void Add(JObject container)
        {
            foreach (var (gamePath, target) in PmpExportPlan.GetPaths(container, "Files"))
                if (!swaps.ContainsKey(gamePath) && mod.GetFilePath(target) is { } file && File.Exists(file))
                    AddFile(gamePath, file);
            foreach (var (gamePath, target) in PmpExportPlan.GetPaths(container, "FileSwaps"))
                if (!files.ContainsKey(gamePath))
                    swaps.TryAdd(gamePath, GamePathUtil.Normalize(target));
            if (container["Manipulations"] is JArray { Count: > 0 } manipulations && manipulations.ToObject<MetaDictionary>() is { } own)
            {
                foreach (var (identifier, entry) in own.Atr)
                    changes.TryAdd(identifier, entry);
                foreach (var identifier in own.GlobalEqp)
                    changes.TryAdd(identifier);
            }
        }

        void AddFile(string gamePath, string file)
        {
            // The files are only told apart here, so there is no need to read all of them.
            var token = PluginUtil.GetFileHash(System.Text.Encoding.UTF8.GetBytes(file.ToLowerInvariant()));
            if (files.TryAdd(gamePath, token))
                known[token] = file;
        }
    }

    /// <summary> The parts of a group that are on, with the most important one first. </summary>
    /// <param name="chosen"> The one that the user picked, or null for none. </param>
    private static IEnumerable<JObject> GetUsed(JObject group, int? chosen, ModOptionSettings? settings)
    {
        var containers = PmpExportPlan.GetContainers(group).ToArray();
        var options = ModConditions.GetOptions(group).ToArray();
        List<string>? names = null;
        settings?.Options.TryGetValue(group["Name"]?.ToString() ?? string.Empty, out names);
        var defaults = group["DefaultSettings"]?.Value<ulong>() ?? 0ul;
        var type = group["Type"]?.ToString();
        if (type is "Imc")
            return [];

        if (type is "Multi" or "Combining")
        {
            var enabled = Enumerable.Range(0, options.Length)
                .Where(i => names?.Contains(options[i]["Name"]?.ToString() ?? string.Empty) ?? (i < 64 && (defaults & (1ul << i)) != 0)).ToArray();
            if (type is "Combining")
                return containers.Skip(chosen ?? enabled.Aggregate(0, (mask, i) => mask | (1 << i))).Take(1);

            return enabled.Concat(chosen is { } own ? [own] : []).Distinct().Where(i => i < containers.Length)
                .OrderByDescending(i => i == chosen).ThenByDescending(i => containers[i]["Priority"]?.Value<int>() ?? 0).Select(i => containers[i]);
        }

        var single = chosen ?? (names is [var name, ..] ? Array.FindIndex(options, option => option["Name"]?.ToString() == name) : (int)Math.Min(defaults, int.MaxValue));
        return single >= 0 ? containers.Skip(single).Take(1) : [];
    }

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/obj/tail/t(?<id>\d{4})/model/c\k<race>t\k<id>_til\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex ModelRegex();
}
