namespace Dellow.Models;

public record SnapshotInfo
{
    public int FormatVersion { get; set; } = 1;
    public string SourceActor { get; set; } = string.Empty;
    public int? SourceWorldId { get; set; }
    public string? SourceWorldName { get; set; }
    public string LastUpdate { get; set; } = string.Empty;

    public Dictionary<string, string> FileReplacements { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FileSwaps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FileMapEntry> FileMaps { get; set; } = new();
    public string? CurrentFileMapId { get; set; }
    public string ManipulationString { get; set; } = string.Empty;

    /// <summary> Whether this is one look that a synced player wore once, or a copy. Saving the character again does not add to it. </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool IsRememberedLook { get; set; }

    /// <summary> The mods that files were taken from. Only known for files that came from installed mods. </summary>
    public List<SourceMod> SourceMods { get; set; } = new();
}
