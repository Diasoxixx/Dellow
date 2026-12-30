using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.Models;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.ModelViewer;

/// <summary> A pose or emote from mods, with all files that belong together, such as its start. </summary>
/// <param name="Group"> The kind that it is listed with. </param>
internal sealed record ModdedPose(string Name, string Group, AnimationEntry[] Animations);

/// <summary> Makes a mod for Penumbra out of the modded animations of a look, without the look itself. </summary>
internal sealed partial class AnimationModWriter(LookFiles files, GenderRace race)
{
    // Penumbra has 32 switches in a group.
    private const int MaximumOptionCount = 32;
    private const int MaximumNameCount = 3;

    private static readonly string[] Phases = ["", "_start", "_loop", "_end"];

    private static readonly GenderRace[] Races = Enum.GetValues<GenderRace>().Where(race => race != GenderRace.Unknown && (ushort)race % 100 == 1)
        .ToArray();

    /// <summary> How many files the look only knows by name. That happens with looks of friends that were not downloaded completely. </summary>
    public int MissingCount
        => _missing.Count;

    private readonly HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> What one emote or pose changes, as game path and full path or other game path. </summary>
    private sealed record Option(string Name, Dictionary<string, string> Files, Dictionary<string, string> Swaps)
    {
        public bool IsEmpty
            => Files.Count + Swaps.Count == 0;

        /// <summary> Only some of the files. </summary>
        public Option Take(Func<string, bool> isWanted)
            => new(Name, Select(Files, isWanted), Select(Swaps, isWanted));

        public bool Overlaps(Option other)
            => Files.Keys.Any(other.Files.ContainsKey) || Swaps.Keys.Any(other.Swaps.ContainsKey);

        private static Dictionary<string, string> Select(Dictionary<string, string> paths, Func<string, bool> isWanted)
            => paths.Where(path => isWanted(path.Key)).ToDictionary(path => path.Key, path => path.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> What the user can choose from, in the same order. These are also the switches of the mod. </summary>
    public static IReadOnlyList<ModdedPose> FindPoses(IEnumerable<AnimationEntry> animations)
        => Join(animations).Select(group => group.Select(item => item.Animation).ToArray())
            .Select(group => new ModdedPose(GetName(group[0]), group[0].Group, group)).ToArray();

    private static IEnumerable<IGrouping<(string, string, string), (AnimationEntry Animation, Place Place)>> Join(IEnumerable<AnimationEntry> animations)
        => animations.Where(animation => animation.IsModded)
            .Select(animation => (Animation: animation, Place: Place.Parse(animation.PapPath)!))
            .Where(item => item.Place != null!)
            .GroupBy(item => (item.Place.Folder.ToLowerInvariant(), item.Place.Stance.ToLowerInvariant(), item.Place.Stem.ToLowerInvariant()));

    private static string GetName(AnimationEntry animation)
        => StartRegex().Replace(animation.Name, string.Empty);

    /// <summary> Writes a mod. Music and effects have a switch, and with more than one emote, each of them does. </summary>
    /// <returns> How many emotes and poses are in it. </returns>
    /// <exception cref="FileNotFoundException"> None of the files is there anymore. </exception>
    public int Write(string outputPath, IEnumerable<AnimationEntry> animations)
    {
        // The own animations of the character come before the ones of the races that it shares them with.
        var order = race.Dependencies().ToList();
        var options = Join(animations)
            .Select(group => CreateOption(group.OrderBy(item => order.IndexOf(item.Animation.Race) is >= 0 and var index ? index : int.MaxValue).ToArray()))
            .Where(option => !option.IsEmpty)
            .ToArray();
        if (options.Length == 0)
            throw new FileNotFoundException("The files of this animation are missing.");

        var plan = new PmpExportPlan(new Dictionary<string, string>(), new Dictionary<string, string>(), new MetaDictionary(),
            files.Look.Paths.FilesDirectory);
        var movements = options.Select(option => option.Take(path => !IsSound(path) && !IsEffect(path))).Where(option => !option.IsEmpty).ToArray();
        if (movements.Length == 1)
        {
            foreach (var (gamePath, filePath) in movements[0].Files)
                plan.OtherFiles[gamePath] = filePath;
            foreach (var (gamePath, otherPath) in movements[0].Swaps)
                plan.Swaps[gamePath] = otherPath;
        }
        else
        {
            AddGroups(plan, "Animations", "Turns each emote or pose on and off.", movements);
        }

        AddGroups(plan, "Music", "Turns the music and sounds of each emote on and off.", JoinShared(options.Select(option => option.Take(IsSound))));
        AddGroups(plan, "Effects", "Turns the effects of each emote on and off.", JoinShared(options.Select(option => option.Take(IsEffect))));

        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
        try
        {
            using (var archive = new ZipWriter(temporaryPath))
            {
                plan.Write(archive, ModMetadataBuilder.BuildSnapshotMetadata(Path.GetFileNameWithoutExtension(outputPath)),
                    new PmpDefaultMod { FileSwaps = plan.Swaps });
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryPath, outputPath);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }

        return options.Length;
    }

    private static bool IsSound(string path)
        => path.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    private static bool IsEffect(string path)
        => path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase);

    /// <summary> A file that two emotes use would stay on until both are off, so they get one switch together. </summary>
    private static List<Option> JoinShared(IEnumerable<Option> options)
    {
        var result = new List<Option>();
        foreach (var option in options.Where(option => !option.IsEmpty))
        {
            var joined = option;
            foreach (var other in result.Where(option.Overlaps).ToArray())
            {
                result.Remove(other);
                joined = new Option($"{other.Name}, {joined.Name}", Join(other.Files, joined.Files), Join(other.Swaps, joined.Swaps));
            }

            result.Add(joined);
        }

        return result;

        static Dictionary<string, string> Join(Dictionary<string, string> first, Dictionary<string, string> second)
            => first.Concat(second).DistinctBy(path => path.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(path => path.Key, path => path.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static void AddGroups(PmpExportPlan plan, string name, string description, IEnumerable<Option> options)
    {
        foreach (var chunk in options.OrderBy(option => option.Name, StringComparer.OrdinalIgnoreCase).Chunk(MaximumOptionCount))
            plan.Groups.Add(CreateGroup(name, description, chunk));
    }

    private static JObject CreateGroup(string title, string description, Option[] options)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new JObject
        {
            ["Version"] = 0,
            ["Name"] = title,
            ["Description"] = description,
            ["Priority"] = 0,
            ["Type"] = "Multi",
            ["DefaultSettings"] = (1ul << options.Length) - 1,
            ["Options"] = new JArray(options.Select(option => (object)new JObject
            {
                ["Name"] = GetFreeName(option.Name),
                ["Description"] = string.Empty,
                ["Priority"] = 0,
                ["Files"] = JObject.FromObject(option.Files),
                ["FileSwaps"] = JObject.FromObject(option.Swaps),
                ["Manipulations"] = new JArray()
            }).ToArray())
        };

        string GetFreeName(string name)
        {
            if (name.Split(", ") is { Length: > MaximumNameCount } all)
                name = $"{string.Join(", ", all.Take(MaximumNameCount))} and {all.Length - MaximumNameCount} more";
            var result = name;
            for (var number = 2; !names.Add(result); ++number)
                result = $"{name} ({number})";
            return result;
        }
    }

    private Option CreateOption((AnimationEntry Animation, Place Place)[] animations)
    {
        var option = new Option(GetName(animations[0].Animation),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        // An emote starts with one file, goes on with another one, and both belong together.
        foreach (var phase in Phases)
        {
            var races = animations.Select(item => item.Animation.Race).Distinct().ToArray();
            var place = animations[0].Place with { Phase = phase };
            foreach (var owner in races)
                Add(option, place.GetPath(owner));
            // Otherwise it would only be for characters like this one. The game has no own file for races that share another one.
            if (races.Select(place.GetPath).FirstOrDefault(files.IsModded) is { } source)
                foreach (var target in Races.Select(place.GetPath).Where(path => !files.IsModded(path) && files.Game.FileExists(path)))
                    Copy(option, source, target);
            foreach (var other in Races.Select(place.GetPath).Where(files.IsModded))
                Add(option, other);
            foreach (var timeline in place.GetTimelines())
                Add(option, timeline);
        }

        return option;
    }

    private static void Copy(Option option, string source, string target)
    {
        if (option.Files.TryGetValue(source, out var file))
            option.Files.TryAdd(target, file);
        else if (option.Swaps.TryGetValue(source, out var swap) && !swap.Equals(target, StringComparison.OrdinalIgnoreCase))
            option.Swaps.TryAdd(target, swap);
    }

    /// <summary>
    /// Adds a file of the look with all sounds and effects that it starts. Mods often replace only the music of a dance, whose
    /// name is then in a file of the game.
    /// </summary>
    private void Add(Option option, string gamePath)
    {
        var pending = new Queue<string>([gamePath]);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out var path))
        {
            if (!known.Add(path) || option.Files.ContainsKey(path) || option.Swaps.ContainsKey(path))
                continue;

            if (files.Look.Swaps.TryGetValue(path, out var swap))
            {
                option.Swaps[path] = swap;
                AddNamedByGame(path, swap);
                continue;
            }

            if (!files.Look.Files.TryGetValue(path, out var hash))
            {
                AddNamedByGame(path, path);
                continue;
            }

            if (files.Look.FindFile(hash) is not { } file)
            {
                _missing.Add(path);
                continue;
            }

            option.Files[path] = file;
            if (NamesOthers(path))
                AddNamed(File.ReadAllBytes(file));
        }

        return;

        static bool NamesOthers(string path)
            => Path.GetExtension(path).ToLowerInvariant() is ".pap" or ".tmb" or ".avfx";

        void AddNamedByGame(string path, string source)
        {
            // Not everything that looks like a name in a file is one.
            if (NamesOthers(path) && source.Contains('/') && files.Game.ReadFile(source) is { } data)
                AddNamed(data);
        }

        void AddNamed(byte[] data)
        {
            foreach (var name in PmpFileDependencyGraph.NamedFiles(data))
                pending.Enqueue(PmpFileDependencyGraph.NormalizeGamePath(name).ToLowerInvariant());
        }
    }

    /// <summary> The parts of the path of an animation. </summary>
    /// <param name="Folder"> Such as a0001. </param>
    /// <param name="Stance"> Such as bt_common. </param>
    /// <param name="Stem"> The name without the part that says whether it is the start of an emote. </param>
    private sealed record Place(string Folder, string Stance, string Stem, string Phase)
    {
        public static Place? Parse(string papPath)
        {
            if (PathRegex().Match(papPath) is not { Success: true } match)
                return null;

            return new Place(match.Groups["folder"].Value, match.Groups["stance"].Value, match.Groups["stem"].Value, match.Groups["phase"].Value);
        }

        public string GetPath(GenderRace race)
            => $"chara/human/c{race.ToRaceCode()}/animation/{Folder}/{Stance}/{Stem}{Phase}.pap";

        /// <summary> They say what happens at which time of an animation. </summary>
        public IEnumerable<string> GetTimelines()
        {
            yield return $"chara/action/{Stem}{Phase}.tmb";
            if ($"{Stem}{Phase}".Equals(AnimationCatalog.ResidentIdleKey, StringComparison.OrdinalIgnoreCase))
                yield return $"chara/action/{AnimationCatalog.IdleKey}.tmb";
        }
    }

    [GeneratedRegex(@"^chara/human/c\d{4}/animation/(?<folder>a\d{4})/(?<stance>[^/]+)/(?<stem>.+?)(?<phase>_start|_loop|_end)?\.pap$", RegexOptions.IgnoreCase)]
    private static partial Regex PathRegex();

    [GeneratedRegex(@" \(start\)$")]
    private static partial Regex StartRegex();
}
