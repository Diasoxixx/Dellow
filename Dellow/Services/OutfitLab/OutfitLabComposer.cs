using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using System.Threading;
using Dellow.Common;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.OutfitLab;

/// <summary> Something that replaces a part of the character. </summary>
/// <param name="Part"> A single part. </param>
/// <param name="SnapshotPath"> The snapshot that it comes from, or null to wear nothing there. </param>
public sealed record OutfitLabChoice(RaceConversionParts Part, string? SnapshotPath);

/// <summary> A look that was put together, but is not saved. </summary>
/// <param name="Problems"> What could not be fitted to the character. </param>
public sealed class OutfitLabLook
{
    internal OutfitLabLook(Look look, NewFiles newFiles, IReadOnlyList<string> problems)
        => (Look, NewFiles, Problems) = (look, newFiles, problems);

    internal Look Look { get; }

    internal NewFiles NewFiles { get; }

    public IReadOnlyList<string> Problems { get; }
}

/// <summary>
/// Puts pieces of many snapshots on one character, fitted to its race. The result only exists in memory until it is saved,
/// and then is exactly what was shown before. Can be used from any thread.
/// </summary>
public sealed class OutfitLabComposer(Func<GameRaceData> createGameData, ISnapshotChangedItemService changedItemService)
{
    private sealed record Step(string? SnapshotPath, RaceConversionParts Parts);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Look> _sources = new(StringComparer.OrdinalIgnoreCase);
    private GameRaceData? _game;
    private volatile bool _isOutdated;

    // What came out after each step, so that changing the last one does not repeat the ones before it.
    private (string Path, GlamourerHistoryEntry? Entry)? _character;
    private readonly List<(Step? Step, OutfitLabLook Result)> _results = [];

    /// <param name="character"> The look of the character to use, or null for the newest one. </param>
    /// <param name="choices"> At most one for each part, from the first to the last one that was made. </param>
    /// <param name="skeletons"> Where to find the bones that mods add. </param>
    public async Task<OutfitLabLook> ComposeAsync(string characterPath, GlamourerHistoryEntry? character,
        IReadOnlyList<OutfitLabChoice> choices, SkeletonLibrary? skeletons = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isOutdated)
            {
                _isOutdated = false;
                _sources.Clear();
                _results.Clear();
            }

            if (_character != (characterPath, character) || _results.Count == 0)
            {
                _results.Clear();
                var look = await SnapshotMixer.ReadLookAsync(characterPath, character).ConfigureAwait(false);
                _results.Add((null, new OutfitLabLook(look, new NewFiles(), [])));
                _character = (characterPath, character);
            }

            var steps = GetSteps(choices);
            var kept = 0;
            while (kept < steps.Count && kept + 1 < _results.Count && _results[kept + 1].Step == steps[kept])
                ++kept;
            _results.RemoveRange(kept + 1, _results.Count - kept - 1);
            foreach (var step in steps.Skip(kept))
                _results.Add((step, await ApplyAsync(_results[^1].Result, step, skeletons).ConfigureAwait(false)));
            return _results[^1].Result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary> Reads all snapshots again the next time, because they may have changed. </summary>
    public void Forget()
        => _isOutdated = true;

    /// <summary> Saves a look as a new snapshot. </summary>
    /// <param name="source"> What made the look, for its description. </param>
    public static SnapshotMixResult Save(OutfitLabLook look, string workingDirectory, string name, Action<float>? progress = null,
        string source = "Outfit lab")
    {
        var result = look.Look;
        if (!GlamourerDesignUtil.TryEncodeDesignJson(result.Design, out var design))
            throw new InvalidDataException("The Glamourer look could not be saved.");

        // One snapshot can be there for more than one step, such as for its gear and its eyes.
        var sources = result.OtherPaths.Prepend(result.Paths).DistinctBy(paths => paths.RootPath, StringComparer.OrdinalIgnoreCase).ToArray();
        // Missing files are removed from the list, but the look is still in use.
        return SnapshotMixer.WriteSnapshot(workingDirectory, name,
            $"{source}: {string.Join(", ", sources.Select(paths => Path.GetFileName(paths.RootPath)))}", design,
            new Dictionary<string, string>(result.Files, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, string>(result.Swaps, StringComparer.OrdinalIgnoreCase), result.Manipulations,
            result.CustomizePlus, sources, look.NewFiles, progress);
    }

    /// <summary> Takes everything from the same snapshot at once. The newest choice is last, since it is the likeliest to change. </summary>
    private static List<Step> GetSteps(IReadOnlyList<OutfitLabChoice> choices)
        // What is painted on the skin depends on the body in the gear, so it comes after that.
        => [.. Group(choices.Where(choice => !IsPaint(choice))), .. Group(choices.Where(IsPaint))];

    private static bool IsPaint(OutfitLabChoice choice)
        => (choice.Part & RaceConversionParts.Paint) != 0;

    private static IEnumerable<Step> Group(IEnumerable<OutfitLabChoice> choices)
        => choices.Index()
            .GroupBy(item => item.Item.SnapshotPath, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Max(item => item.Index))
            .Select(group => new Step(group.Key,
                group.Aggregate(RaceConversionParts.None, (parts, item) => parts | item.Item.Part)));

    private async Task<OutfitLabLook> ApplyAsync(OutfitLabLook previous, Step step, SkeletonLibrary? skeletons)
    {
        _game ??= createGameData();
        var wearer = previous.Look;
        var newFiles = previous.NewFiles.Clone();
        if (step.SnapshotPath == null)
        {
            var (undressed, _) = SnapshotMixer.PutOn(_game, Undress(wearer), wearer, step.Parts, newFiles);
            return new OutfitLabLook(undressed with { NewFiles = newFiles }, newFiles, previous.Problems);
        }

        if (!_sources.TryGetValue(step.SnapshotPath, out var source))
            _sources[step.SnapshotPath] = source =
                await SnapshotMixer.ReadCompleteLookAsync(step.SnapshotPath).ConfigureAwait(false);

        var result = wearer;
        var parts = step.Parts;
        IReadOnlyList<string> problems = [];
        if ((parts & RaceConversionParts.Paint) != 0)
        {
            (result, problems) = SkinPaint.PutOn(_game, await OpenAsync(source).ConfigureAwait(false),
                await OpenAsync(result).ConfigureAwait(false), parts, newFiles);
            parts &= ~RaceConversionParts.Paint;
        }

        if (SnapshotRaceConverter.GetGenderRace(source.Design) == SnapshotRaceConverter.GetGenderRace(wearer.Design)
            && (parts & RaceConversionParts.Outfit) != 0)
        {
            (result, _) = SnapshotMixer.PutOn(_game, source, wearer, parts, newFiles);
            result = result with { NewFiles = newFiles, OtherPaths = [.. wearer.OtherPaths, source.Paths] };
            if (ExtraBones.Keep(_game, skeletons, source, wearer, result, newFiles) is { } problem)
                problems = [problem];
            parts &= ~RaceConversionParts.Outfit;
        }

        if (parts != RaceConversionParts.None)
        {
            (result, var otherProblems) = SnapshotRaceConverter.PutOn(_game, source, result, parts, newFiles, skeletons);
            problems = [.. problems.Union(otherProblems)];
        }

        return new OutfitLabLook(result with
        {
            NewFiles = newFiles,
            OtherPaths = [.. wearer.OtherPaths, source.Paths]
        }, newFiles, [.. previous.Problems, .. problems.Select(problem => $"{Path.GetFileName(step.SnapshotPath)}: {problem}")]);
    }

    private Task<SnapshotModelReader> OpenAsync(Look look)
        => SnapshotModelReader.OpenAsync(_game!, changedItemService, look, [], null);

    /// <summary> The same character without any outfit or mods for it. </summary>
    private static Look Undress(Look look)
    {
        var design = (JObject)look.Design.DeepClone();
        design.Remove("Materials");
        if (design["Equipment"] is JObject equipment)
            foreach (var (key, value) in equipment)
            {
                if (value is not JObject item || !item.ContainsKey("ItemId") || !Enum.TryParse<EquipSlot>(key, out var slot)
                    || slot is EquipSlot.MainHand or EquipSlot.OffHand)
                    continue;

                item["ItemId"] = GetNothingId(slot);
                foreach (var stain in new[] { "Stain", "Stain2" })
                    if (item.ContainsKey(stain))
                        item[stain] = 0;
            }

        if (design["Bonus"]?["Glasses"] is JObject glasses)
            glasses["BonusId"] = NoGlassesId;
        return look with
        {
            Design = design,
            Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Swaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Manipulations = new MetaDictionary()
        };
    }

    // Both as Glamourer saves them.
    private const ulong NoGlassesId = 3ul << 48;

    internal static uint GetNothingId(EquipSlot slot)
        => uint.MaxValue - 128 - (uint)(slot == EquipSlot.LFinger ? EquipSlot.RFinger : slot);
}
