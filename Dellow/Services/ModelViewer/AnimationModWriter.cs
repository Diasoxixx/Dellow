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

/// <summary> Makes a mod for Penumbra out of the modded animations of a look, without the look itself. </summary>
internal sealed partial class AnimationModWriter(LookFiles files, GenderRace race)
{
    // Penumbra has 32 switches in a group.
    private const int MaximumOptionCount = 32;

    private static readonly string[] Phases = ["", "_start", "_loop", "_end"];

    private static readonly GenderRace[] Races = Enum.GetValues<GenderRace>().Where(race => race != GenderRace.Unknown && (ushort)race % 100 == 1)
        .ToArray();

    /// <summary> What one emote or pose changes, as game path and full path or other game path. </summary>
    private sealed record Option(string Name, Dictionary<string, string> Files, Dictionary<string, string> Swaps);

    /// <summary> Writes a mod. With more than one emote, each has a switch. </summary>
    /// <returns> How many emotes and poses are in it. </returns>
    /// <exception cref="FileNotFoundException"> None of the files is there anymore. </exception>
    public int Write(string outputPath, IEnumerable<AnimationEntry> animations)
    {
        // The own animations of the character come before the ones of the races that it shares them with.
        var order = race.Dependencies().ToList();
        var options = animations.Where(animation => animation.IsModded)
            .Select(animation => (Animation: animation, Place: Place.Parse(animation.PapPath)))
            .Where(item => item.Place != null)
            .GroupBy(item => (item.Place!.Folder.ToLowerInvariant(), item.Place.Stance.ToLowerInvariant(), item.Place.Stem.ToLowerInvariant()))
            .Select(group => CreateOption(group.OrderBy(item => order.IndexOf(item.Animation.Race) is >= 0 and var index ? index : int.MaxValue)
                .Select(item => (item.Animation, item.Place!)).ToArray()))
            .Where(option => option.Files.Count + option.Swaps.Count > 0)
            .ToArray();
        if (options.Length == 0)
            throw new FileNotFoundException("The files of this animation are missing.");

        var plan = new PmpExportPlan(new Dictionary<string, string>(), new Dictionary<string, string>(), new MetaDictionary(),
            files.Look.Paths.FilesDirectory);
        if (options.Length == 1)
        {
            foreach (var (gamePath, filePath) in options[0].Files)
                plan.OtherFiles[gamePath] = filePath;
            foreach (var (gamePath, otherPath) in options[0].Swaps)
                plan.Swaps[gamePath] = otherPath;
        }
        else
        {
            foreach (var chunk in options.OrderBy(option => option.Name, StringComparer.OrdinalIgnoreCase).Chunk(MaximumOptionCount))
                plan.Groups.Add(CreateGroup(chunk));
        }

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

    private static JObject CreateGroup(Option[] options)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return new JObject
        {
            ["Version"] = 0,
            ["Name"] = "Animations",
            ["Description"] = "Turns each emote or pose on and off.",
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
            var result = name;
            for (var number = 2; !names.Add(result); ++number)
                result = $"{name} ({number})";
            return result;
        }
    }

    private Option CreateOption((AnimationEntry Animation, Place Place)[] animations)
    {
        var option = new Option(StartRegex().Replace(animations[0].Animation.Name, string.Empty),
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

    /// <summary> Adds a file of the look with all sounds and effects that it starts. </summary>
    private void Add(Option option, string gamePath)
    {
        var pending = new Queue<string>([gamePath]);
        while (pending.TryDequeue(out var path))
        {
            if (option.Files.ContainsKey(path) || option.Swaps.ContainsKey(path))
                continue;

            if (files.Look.Swaps.TryGetValue(path, out var swap))
            {
                option.Swaps[path] = swap;
                continue;
            }

            if (!files.Look.Files.TryGetValue(path, out var hash) || files.Look.FindFile(hash) is not { } file)
                continue;

            option.Files[path] = file;
            if (Path.GetExtension(path).ToLowerInvariant() is ".pap" or ".tmb" or ".avfx")
                foreach (var name in PmpFileDependencyGraph.NamedFiles(File.ReadAllBytes(file)))
                    pending.Enqueue(PmpFileDependencyGraph.NormalizeGamePath(name));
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
