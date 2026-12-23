using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public sealed record GroupSceneTarget(GroupSceneEntry Entry, ICharacter Character, int ObjectIndex);

/// <summary> Loads the snapshots of a group scene onto the characters in GPose, one after the other. </summary>
public sealed class GroupSceneService(Configuration configuration, ISnapshotApplicationService snapshotApplicationService)
{
    /// <summary>
    /// Finds the character for every entry and returns its position in <paramref name="presentNames"/>, or null if
    /// it is not there. Several characters with the same name are used in order, and none is used twice.
    /// </summary>
    public static int?[] MatchCharacters(IReadOnlyList<GroupSceneEntry> entries, IReadOnlyList<string> presentNames)
    {
        var result = new int?[entries.Count];
        var used = new bool[presentNames.Count];
        for (var i = 0; i < entries.Count; i++)
        for (var j = 0; j < presentNames.Count; j++)
        {
            if (used[j] || !string.Equals(entries[i].CharacterName.Trim(), presentNames[j].Trim(),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            used[j] = true;
            result[i] = j;
            break;
        }

        return result;
    }

    /// <summary> Keeps the scenes working when a snapshot gets a new name. Only for the main thread. </summary>
    public void OnSnapshotRenamed(string oldName, string newName)
    {
        var entries = configuration.GroupScenes
            .SelectMany(scene => scene.Entries)
            .Where(entry => string.Equals(entry.SnapshotName, oldName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (entries.Length == 0)
            return;

        foreach (var entry in entries)
            entry.SnapshotName = newName;
        configuration.Save();
    }

    public async Task LoadAsync(string sceneName, IReadOnlyList<GroupSceneTarget> targets,
        IReadOnlyList<string> absentNames, Action<float> progress)
    {
        var workingDirectory = configuration.WorkingDirectory;
        var problems = new List<string>();
        if (absentNames.Count > 0)
            problems.Add($"Not here: {string.Join(", ", absentNames)}.");

        var loaded = 0;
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
                var problem = await LoadTargetAsync(workingDirectory, target).ConfigureAwait(false);
                if (problem == null)
                    loaded++;
                else
                    problems.Add($"{target.Entry.CharacterName}: {problem}");
            }
            catch (Exception ex)
            {
                problems.Add($"{target.Entry.CharacterName}: {ex.Message}");
                PluginLog.Error($"Failed to load '{target.Entry.SnapshotName}' for scene '{sceneName}': {ex}");
            }
        }

        var total = targets.Count + absentNames.Count;
        if (problems.Count == 0)
            Notify.Success($"Loaded scene '{sceneName}' onto {total} character(s).");
        else
            Notify.Warning(
                $"Loaded scene '{sceneName}' onto {loaded} of {total} character(s).\n{string.Join('\n', problems)}");
    }

    /// <summary> Returns what went wrong, or null if the look was loaded. </summary>
    private async Task<string?> LoadTargetAsync(string workingDirectory, GroupSceneTarget target)
    {
        var entry = target.Entry;
        var paths = SnapshotPaths.From(Path.Combine(workingDirectory, entry.SnapshotName));
        if (entry.SnapshotName.Length == 0 || !File.Exists(paths.SnapshotFile))
            return $"The snapshot '{entry.SnapshotName}' does not exist anymore.";

        GlamourerHistoryEntry? look = null;
        if (entry.LookTimestamp != null)
        {
            var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(paths.GlamourerHistoryFile)
                .ConfigureAwait(false);
            look = history?.Entries.Find(item => item.Timestamp == entry.LookTimestamp);
            if (look == null)
                return $"The chosen look was deleted from '{entry.SnapshotName}'.";
        }

        return await snapshotApplicationService.LoadSnapshotAsync(target.Character, target.ObjectIndex,
            paths.RootPath, look, notifySuccess: false).ConfigureAwait(false)
            ? null
            : "The look could not be loaded.";
    }
}
