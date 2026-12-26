using Dellow.Services.LookTools;
using Dellow.Services.OutfitLab;

namespace Dellow.Services.SnapshotManager;

/// <summary> What the user made with the looks, and that is not in their folders. Belongs into a backup of all looks. </summary>
public sealed class BackedUpChoices
{
    public List<ColorSet> ColorSets { get; set => field = value ?? []; } = [];
    public List<GroupScene> Scenes { get; set => field = value ?? []; } = [];

    /// <summary> See <see cref="Configuration.JobLooks"/>. </summary>
    public Dictionary<string, string> JobLooks { get; set => field = value ?? []; } = [];

    public List<KeptOutfit> Outfits { get; set => field = value ?? []; } = [];

    [JsonIgnore]
    public bool IsEmpty
        => ColorSets.Count == 0 && Scenes.Count == 0 && JobLooks.Count == 0 && Outfits.Count == 0;

    /// <summary> Only for the main thread. The result is a copy, so it can be used on another one. </summary>
    public static BackedUpChoices From(Configuration configuration)
        => JsonConvert.DeserializeObject<BackedUpChoices>(JsonConvert.SerializeObject(new BackedUpChoices
        {
            ColorSets = configuration.ColorSets, Scenes = configuration.GroupScenes, JobLooks = configuration.JobLooks,
            Outfits = configuration.KeptOutfits
        }))!;

    /// <summary> Leaves out what the user has already. What has the same name stays as it is now. </summary>
    public BackedUpChoices GetMissing(Configuration configuration)
        => new()
        {
            ColorSets = ColorSets.Where(set => !configuration.ColorSets.Exists(set.HasSameDyes)).ToList(),
            Scenes = Scenes.Where(scene => !configuration.GroupScenes.Exists(own => string.Equals(own.Name, scene.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList(),
            JobLooks = JobLooks.Where(look => !configuration.JobLooks.ContainsKey(look.Key)).ToDictionary(),
            Outfits = Outfits.Where(outfit => !configuration.KeptOutfits.Exists(own => string.Equals(own.Name, outfit.Name, StringComparison.OrdinalIgnoreCase)
                                                                                       || own.HasSamePieces(outfit))).ToList()
        };

    /// <summary> Only for the main thread. Does not store the configuration. </summary>
    public void AddTo(Configuration configuration)
    {
        // It may have changed since somebody looked at what is missing.
        var missing = GetMissing(configuration);
        configuration.ColorSets.AddRange(missing.ColorSets);
        configuration.GroupScenes.AddRange(missing.Scenes);
        configuration.GroupScenes.Sort((first, second) => string.Compare(first.Name, second.Name, StringComparison.OrdinalIgnoreCase));
        configuration.KeptOutfits.AddRange(missing.Outfits);
        configuration.KeptOutfits.Sort((first, second) => string.Compare(first.Name, second.Name, StringComparison.CurrentCultureIgnoreCase));
        foreach (var (key, looks) in missing.JobLooks)
            configuration.JobLooks[key] = looks;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        Add(ColorSets.Count, "color set");
        Add(Scenes.Count, "scene");
        Add(JobLooks.Count, "job or place look");
        Add(Outfits.Count, "kept outfit");
        return parts.Count > 1 ? $"{string.Join(", ", parts.SkipLast(1))} and {parts[^1]}" : string.Concat(parts);

        void Add(int count, string name)
        {
            if (count > 0)
                parts.Add($"{count} {name}{(count == 1 ? string.Empty : "s")}");
        }
    }
}
