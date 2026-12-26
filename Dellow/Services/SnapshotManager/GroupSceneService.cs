using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public sealed record GroupSceneActor(ICharacter Character, int ObjectIndex, string Name, bool IsPerson, bool IsSelf)
{
    public string Label => Name.Length > 0 ? Name : $"Actor {ObjectIndex}";
}

/// <summary> A look and the actor that gets it. Without an actor, a new one is spawned. </summary>
public sealed record GroupSceneTarget(GroupSceneEntry Entry, GroupSceneActor? Actor);

/// <summary> Loads the snapshots of a group scene onto the characters in GPose, one after the other. </summary>
public sealed class GroupSceneService(
    Configuration configuration,
    ISnapshotApplicationService snapshotApplicationService,
    ActorSpreader actorSpreader,
    IIpcManager ipcManager,
    IActorService actorService)
{
    private const string ActorGone = "The actor is not there anymore.";

    /// <summary>
    /// Finds an actor for every entry and returns its position in <paramref name="actors"/>, or null if there are not
    /// enough. Actors with the right name are used first. The other entries get the people that are left, in order.
    /// With <paramref name="useSelf"/> that includes the own character, but last. No actor is used twice.
    /// </summary>
    public static int?[] MatchActors(IReadOnlyList<GroupSceneEntry> entries, IReadOnlyList<GroupSceneActor> actors,
        bool useSelf)
    {
        var result = new int?[entries.Count];
        var used = new bool[actors.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            var name = entries[i].CharacterName.Trim();
            if (name.Length > 0)
                Assign(i, Enumerable.Range(0, actors.Count).Where(j =>
                    string.Equals(name, actors[j].Name.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        for (var i = 0; i < entries.Count; i++)
            if (result[i] == null)
                Assign(i, Enumerable.Range(0, actors.Count)
                    .Where(j => actors[j].IsPerson && (useSelf || !actors[j].IsSelf))
                    .OrderBy(j => actors[j].IsSelf ? 1 : 0));

        return result;

        void Assign(int entry, IEnumerable<int> candidates)
        {
            foreach (var actor in candidates)
            {
                if (used[actor])
                    continue;

                used[actor] = true;
                result[entry] = actor;
                return;
            }
        }
    }

    /// <summary> Keeps the scenes working when a snapshot gets a new name. Only for the main thread. </summary>
    public void OnSnapshotRenamed(string oldName, string newName)
    {
        var entries = configuration.GroupScenes
            .SelectMany(scene => scene.Entries)
            .Where(entry => new[] { entry.SnapshotName, entry.OutfitName }.Contains(oldName, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (entries.Length == 0)
            return;

        foreach (var entry in entries)
            entry.Rename(oldName, newName);
        configuration.Save();
    }

    /// <param name="createOutfit"> Makes a look of an outfit that is kept for later, and returns its folder. </param>
    /// <param name="onLoaded"> Called for every actor that got its look, from any thread. </param>
    public async Task LoadAsync(string sceneName, IReadOnlyList<GroupSceneTarget> targets,
        IReadOnlyList<string> unusedSnapshots, Action<float> progress,
        Func<string, Task<string>> createOutfit, Action<GroupSceneActor, IReadOnlyList<LoadedPart>>? onLoaded = null)
    {
        var workingDirectory = configuration.WorkingDirectory;
        var problems = new List<string>();
        if (unusedSnapshots.Count > 0)
            problems.Add($"Not enough actors for: {string.Join(", ", unusedSnapshots)}.");

        // Several can wear the same outfit.
        var outfits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var loaded = 0;
        // A new actor can take the place of one that was deleted meanwhile.
        var spawnedPlaces = new HashSet<int>();
        var placed = new List<(GroupSceneActor Actor, ScenePlace Place)>();
        for (var i = 0; i < targets.Count; i++)
        {
            progress(i / (float)targets.Count);
            if (!await Svc.Framework.RunOnFrameworkThread(PluginUtil.IsInGpose).ConfigureAwait(false))
            {
                problems.Add("GPose was closed.");
                break;
            }

            var target = targets[i];
            try
            {
                var isSpawned = target.Actor == null;
                if (isSpawned)
                    target = target with { Actor = await SpawnActorAsync().ConfigureAwait(false) };
                if (target.Actor == null)
                {
                    problems.Add($"{JobLookNames.DescribeLook(target.Entry.SnapshotName)}: Brio could not spawn an actor.");
                    continue;
                }

                if (isSpawned)
                    spawnedPlaces.Add(target.Actor.ObjectIndex);
                var parts = new List<LoadedPart>();
                var problem = !isSpawned && spawnedPlaces.Contains(target.Actor.ObjectIndex)
                    ? ActorGone
                    : await LoadTargetAsync(workingDirectory, await CreateOutfitsAsync(target.Entry).ConfigureAwait(false), target.Actor, parts).ConfigureAwait(false);
                if (problem == null)
                {
                    loaded++;
                    onLoaded?.Invoke(target.Actor, parts);
                    if (target.Entry.Place is { } place)
                        placed.Add((target.Actor, place));
                }
                else
                    problems.Add($"{target.Actor.Label}: {problem}");
            }
            catch (Exception ex)
            {
                problems.Add($"{JobLookNames.DescribeLook(target.Entry.SnapshotName)}: {ex.Message}");
                PluginLog.Error($"Failed to load '{target.Entry.SnapshotName}' for scene '{sceneName}': {ex}");
            }
        }

        Dictionary<int, Vector3>? places = null;
        if (configuration.RestoreScenePlaces && placed.Count > 0)
        {
            // After all looks, because every one redraws its actor. Those that left since then are not touched.
            var result = await Svc.Framework.RunOnFrameworkThread(() => actorSpreader.MoveToPlaces(placed
                .Where(item => IsInPlace(item.Actor)).Select(item => (item.Actor.Character, item.Place)).ToArray())).ConfigureAwait(false);
            places = result.Moved;
            if (result.Failed > 0)
                problems.Add($"{result.Failed} actor(s) could not be moved to their place. This needs an up to date Brio.");
        }

        if (configuration.SpreadOutSceneActors)
        {
            // Last, because every loaded look redraws its actor.
            var result = await Svc.Framework.RunOnFrameworkThread(() => actorSpreader.SpreadOut(places)).ConfigureAwait(false);
            if (result.Failed > 0)
                problems.Add($"{result.Failed} overlapping actor(s) could not be moved. This needs an up to date Brio.");
        }

        var total = targets.Count + unusedSnapshots.Count;
        if (problems.Count == 0)
            Notify.Success($"Loaded scene '{sceneName}' onto {total} character(s).");
        else
            Notify.Warning(
                $"Loaded scene '{sceneName}' onto {loaded} of {total} character(s).\n{string.Join('\n', problems)}");
        return;

        // The folders are used like the names of looks, because a whole path stays as it is when it is combined.
        async Task<GroupSceneEntry> CreateOutfitsAsync(GroupSceneEntry entry)
            => entry with
            {
                SnapshotName = await CreateOutfitAsync(entry.SnapshotName).ConfigureAwait(false),
                OutfitName = entry.Part == SnapshotLookPart.All && entry.OutfitName is { } outfit
                    ? await CreateOutfitAsync(outfit).ConfigureAwait(false)
                    : null
            };

        async Task<string> CreateOutfitAsync(string name)
        {
            if (!JobLookNames.IsOutfit(name))
                return name;
            if (!outfits.TryGetValue(name, out var path))
                outfits[name] = path = await createOutfit(name).ConfigureAwait(false);
            return path;
        }
    }

    /// <summary> Spawns an actor and loads the newest state of a snapshot onto it. Can be called from any thread. </summary>
    /// <param name="onSpawned"> Called with the new actor before the look is loaded. </param>
    public async Task SpawnSnapshotAsync(string snapshotPath, Action<GroupSceneActor> onSpawned)
    {
        if (await SpawnActorAsync().ConfigureAwait(false) is not { } actor)
        {
            Notify.Error("Brio could not spawn an actor.");
            return;
        }

        onSpawned(actor);
        await snapshotApplicationService.LoadSnapshotAsync(actor.Character, actor.ObjectIndex, snapshotPath)
            .ConfigureAwait(false);

        // Last, because loading the look redraws the actor. New actors appear inside the own character.
        if (!configuration.SpreadOutSceneActors)
            return;

        var result = await Svc.Framework.RunOnFrameworkThread(() => actorSpreader.SpreadOut()).ConfigureAwait(false);
        if (result.Failed > 0)
            Notify.Warning($"{result.Failed} overlapping actor(s) could not be moved. This needs an up to date Brio.");
    }

    private async Task<GroupSceneActor?> SpawnActorAsync()
    {
        var actor = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (ipcManager.SpawnBrioActor() is not { } spawned
                || CharacterFactory.Convert(Svc.Objects[spawned.ObjectIndex]) is not { } character)
                return null;

            return new GroupSceneActor(character, character.ObjectIndex, actorService.GetDisplayName(character), true,
                false);
        }).ConfigureAwait(false);

        // Changes that are made before the actor is shown would get lost.
        if (actor == null)
            return null;

        await SnapshotApplicationService.WaitForRedrawAsync(actor.ObjectIndex, actor.Character.Address)
            .ConfigureAwait(false);
        // Brio may only know the name of a new actor once it is shown.
        return await Svc.Framework.RunOnFrameworkThread(() => IsInPlace(actor)
            ? actor with { Name = actorService.GetDisplayName(actor.Character) }
            : actor).ConfigureAwait(false);
    }

    /// <summary> The memory of an actor that left may not be read, so the object table is asked first. </summary>
    private static bool IsInPlace(GroupSceneActor actor)
        => Svc.Objects[actor.ObjectIndex]?.Address == actor.Character.Address && actor.Character.IsValid();

    /// <summary> Returns what went wrong, or null if the look was loaded. </summary>
    /// <param name="parts"> Gets what was put on. </param>
    private async Task<string?> LoadTargetAsync(string workingDirectory, GroupSceneEntry entry, GroupSceneActor actor,
        List<LoadedPart> parts)
    {
        // Everything is looked up first, so that nobody ends up with half of a look.
        foreach (var part in WornParts.Split(entry))
        {
            var paths = SnapshotPaths.From(Path.Combine(workingDirectory, part.Name));
            if (part.Name.Length == 0 || !File.Exists(paths.SnapshotFile))
                return $"The look '{part.Name}' does not exist anymore.";

            GlamourerHistoryEntry? look = null;
            if (part.Timestamp != null)
            {
                var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile)
                    .ConfigureAwait(false);
                look = history?.Entries.Find(item => item.Timestamp == part.Timestamp);
                if (look == null)
                    return $"The chosen look was deleted from '{part.Name}'.";
            }

            parts.Add(new LoadedPart(paths.RootPath, look, part));
        }

        foreach (var (path, look, part) in parts)
        {
            // The actors were matched before the first look was loaded. Since then, another one can have taken this place.
            if (!await Svc.Framework.RunOnFrameworkThread(() =>
                    IsInPlace(actor) && actorService.GetDisplayName(actor.Character) == actor.Name).ConfigureAwait(false))
                return ActorGone;

            if (!await snapshotApplicationService.LoadSnapshotAsync(actor.Character, actor.ObjectIndex, path, look,
                    loadComponents: part.Components, part: part.Part, notifySuccess: false).ConfigureAwait(false))
                return part.Name == entry.SnapshotName ? "The look could not be loaded." : $"The outfit of '{part.Name}' could not be loaded.";
        }

        return null;
    }
}
