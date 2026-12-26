using Dellow.Models;

namespace Dellow.Services.SnapshotManager;

/// <summary> What of the settings needs a look, and would miss it if it was deleted. </summary>
public static class LookUses
{
    /// <param name="describePlace"> Gets the name of a job or place. </param>
    /// <returns> One line for each kind of thing, in plain words. </returns>
    public static IReadOnlyList<string> Find(Configuration configuration, string lookName, Func<string, string> describePlace)
    {
        var result = new List<string>();
        // The same job of several characters is only named once.
        Add("Job or place", "Jobs and places", configuration.JobLooks.Where(item => JobLookNames.Contains(item.Value, lookName))
            .Select(item => describePlace(item.Key[(item.Key.LastIndexOf('/') + 1)..])));
        Add("Scene", "Scenes", configuration.GroupScenes
            .Where(scene => scene.Entries.Exists(entry => entry.LookNames.Contains(lookName, StringComparer.OrdinalIgnoreCase))).Select(scene => scene.Name));
        Add("Outfit for later", "Outfits for later", configuration.KeptOutfits.Where(outfit => outfit.Uses(lookName)).Select(outfit => outfit.Name));
        return result;

        void Add(string one, string several, IEnumerable<string> names)
        {
            var found = names.Distinct().ToArray();
            if (found.Length > 0)
                result.Add($"{(found.Length == 1 ? one : several)}: {string.Join(", ", found)}");
        }
    }

    /// <summary> The names of the scenes that put on exactly this version, and not just the newest one. </summary>
    public static IReadOnlyList<string> FindScenesWithVersion(Configuration configuration, string lookName, string timestamp)
        => configuration.GroupScenes.Where(scene => scene.Entries.Exists(entry => WornParts.Split(entry).Any(part =>
                part.Timestamp == timestamp && string.Equals(part.Name, lookName, StringComparison.OrdinalIgnoreCase))))
            .Select(scene => scene.Name).ToArray();
}
