using System.IO.Compression;
using Newtonsoft.Json.Linq;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <summary> What a mod pack is made of, before it is written. </summary>
/// <param name="files"> The exported files of the snapshot, as game path and hash. </param>
/// <param name="swaps"> The exported file swaps. </param>
/// <param name="manipulations"> The exported changes. </param>
/// <param name="filesDirectory"> Where the snapshot keeps its files. </param>
public sealed class PmpExportPlan(IReadOnlyDictionary<string, string> files, IReadOnlyDictionary<string, string> swaps,
    MetaDictionary manipulations, string filesDirectory)
{
    private const string OptionFolder = "options";

    /// <summary> The files of the snapshot that the mod always uses. </summary>
    public Dictionary<string, string> Files { get; } = new(files, StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Swaps { get; } = new(swaps, StringComparer.OrdinalIgnoreCase);

    /// <summary> Files from elsewhere that the mod uses if no option replaces them, as game path and full path. </summary>
    public Dictionary<string, string> OtherFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public MetaDictionary Manipulations { get; } = manipulations;

    /// <summary> The option groups in the format of Penumbra, but with full paths to their files. </summary>
    public List<JObject> Groups { get; } = [];

    /// <summary> Paths that belong to an option, so that no other option may change them. </summary>
    public HashSet<string> ClaimedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<IMetaIdentifier> ClaimedManipulations { get; } = [];

    /// <summary> The models that the mod can show, with all options. </summary>
    public IEnumerable<(string GamePath, string FilePath)> GetModels()
        => Files.Select(file => (file.Key, GetSnapshotFile(file.Value, file.Key)))
            .Concat(OtherFiles.Select(file => (file.Key, file.Value)))
            .Concat(Groups.SelectMany(GetContainers).SelectMany(container => GetPaths(container, "Files")))
            .Where(file => file.Item1.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .Distinct();

    public string GetSnapshotFile(string hash, string gamePath)
        => SnapshotBlobUtil.ResolveBlobPath(filesDirectory, hash, gamePath);

    /// <summary> The parts of a group that replace files or change something. </summary>
    public static IEnumerable<JObject> GetContainers(JObject group)
        => ((group[IsCombining(group) ? "Containers" : "Options"] as JArray) ?? []).OfType<JObject>();

    public static bool IsCombining(JObject group)
        => group["Type"]?.ToString() == "Combining";

    public static IEnumerable<(string GamePath, string Target)> GetPaths(JObject container, string kind)
        => ((container[kind] as JObject)?.Properties() ?? [])
            .Select(property => (GamePathUtil.Normalize(property.Name), property.Value.ToString()))
            .Where(path => path.Item1.Length > 0);

    /// <summary> Writes the files from outside of the snapshot and the groups. </summary>
    public void WriteOptions(ZipArchive archive, Dictionary<string, string> defaultFiles)
    {
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, filePath) in OtherFiles)
            defaultFiles[gamePath] = AddFile(gamePath, filePath);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (index, group) in Groups.Index())
        {
            var name = group["Name"]!.ToString();
            for (var number = 2; !names.Add(name); ++number)
                name = $"{group["Name"]} ({number})";
            group["Name"] = name;

            foreach (var container in GetContainers(group))
                if (container["Files"] is JObject files)
                    foreach (var file in files.Properties())
                        file.Value = AddFile(file.Name, file.Value.ToString());

            var fileName = PathSanitizer.SanitizeFileSystemName(name, "group").ToLowerInvariant();
            if (fileName.Length > 60)
                fileName = fileName[..60].Trim();
            ArchiveUtil.WriteJsonEntry(archive, $"group_{index + 1:D3}_{fileName}.json", group);
        }

        return;

        string AddFile(string gamePath, string filePath)
        {
            if (!written.TryGetValue(filePath, out var path))
            {
                var name = PathSanitizer.SanitizeFileSystemName(Path.GetFileName(gamePath), "file");
                path = $"{OptionFolder}/{written.Count + 1:D4}/{name}";
                archive.CreateEntryFromFile(filePath, path);
                path = path.Replace('/', '\\');
                written.Add(filePath, path);
            }

            return path;
        }
    }
}
