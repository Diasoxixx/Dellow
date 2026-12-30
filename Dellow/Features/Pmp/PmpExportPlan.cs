using System.IO.Compression;
using System.Security.Cryptography;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp.Models;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Files;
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
    /// <summary> The first format of Penumbra that has everything in meta.json. </summary>
    public const int SingleFileVersion = 4;

    private const string OptionFolder = "options";

    /// <summary> The files of the snapshot that the mod always uses. </summary>
    public Dictionary<string, string> Files { get; } = new(files, StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Swaps { get; } = new(swaps, StringComparer.OrdinalIgnoreCase);

    /// <summary> Files from elsewhere that the mod uses if no option replaces them, as game path and full path. </summary>
    public Dictionary<string, string> OtherFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Files of the snapshot that someone chose not to export. </summary>
    public HashSet<string> ExcludedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Files that the look uses, but does not have. </summary>
    public HashSet<string> MissingPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public MetaDictionary Manipulations { get; } = manipulations;

    /// <summary> The option groups in the format of Penumbra, but with full paths to their files. </summary>
    public List<JObject> Groups { get; } = [];

    /// <summary> Paths that belong to an option, so that no other option may change them. </summary>
    public HashSet<string> ClaimedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> What to tell the user after the export. </summary>
    public List<string> Notes { get; } = [];

    /// <summary> What went wrong, although the mod can still be used. </summary>
    public List<string> Problems { get; } = [];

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

    /// <summary>
    /// Penumbra repairs textures and updates old models while it adds a mod, and stops with the whole mod if one of them cannot
    /// be read. The game could not show such a file anyway.
    /// </summary>
    /// <returns> A note for the user, or null if nothing was left out. </returns>
    public string? RemoveDamagedFiles()
    {
        var known = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, hash) in Files.ToArray())
            if (IsDamaged(gamePath, GetSnapshotFile(hash, gamePath)))
                Files.Remove(gamePath);
        foreach (var (gamePath, filePath) in OtherFiles.ToArray())
            if (IsDamaged(gamePath, filePath))
                OtherFiles.Remove(gamePath);
        foreach (var file in Groups.SelectMany(GetContainers).Select(container => container["Files"]).OfType<JObject>()
                     .SelectMany(files => files.Properties()).ToArray())
            if (IsDamaged(file.Name, file.Value.ToString()))
                file.Remove();
        if (removed.Count == 0)
            return null;

        PluginLog.Warning($"[PMP] Left out damaged files: {string.Join(", ", removed.Take(10))}");
        return $"{removed.Count} damaged file(s) were left out, because Penumbra cannot add a mod with them.";

        bool IsDamaged(string gamePath, string filePath)
        {
            if (!known.TryGetValue(filePath, out var result))
                known[filePath] = result = !IsReadable(gamePath, filePath);
            if (result)
                removed.Add(gamePath);
            return result;
        }
    }

    /// <summary> Whether Penumbra can add a file of a mod. </summary>
    internal static bool IsReadable(string gamePath, string filePath)
    {
        const int textureHeaderSize = 80;
        try
        {
            // The name in the archive ends like one of them.
            if (Has(".tex") && new FileInfo(filePath).Length < textureHeaderSize)
                return false;
            if (!Has(".mdl"))
                return true;

            using (var reader = new BinaryReader(File.OpenRead(filePath)))
                if (reader.ReadUInt32() != MdlFile.V5)
                    return true;

            var model = new MdlFile(File.ReadAllBytes(filePath));
            model.ConvertV5ToV6();
            model.Write();
            return true;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] '{gamePath}' is damaged: {ex.Message}");
            return false;
        }

        bool Has(string extension)
            => gamePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || filePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary> Writes everything except for the files of the snapshot, which have to be in the archive already. </summary>
    /// <param name="archive"> The mod pack. </param>
    /// <param name="metadata"> The general information about the mod. </param>
    /// <param name="data"> What the mod always uses, with the paths of the files of the snapshot in the archive. </param>
    internal void Write(ZipWriter archive, ModMetadata metadata, PmpDefaultMod data)
    {
        var defaultFiles = data.Files;
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Different mods and saves often have the same textures, so files with the same content are only written once.
        var sizes = new Dictionary<long, List<string>>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (gamePath, hash) in Files)
            if (defaultFiles.TryGetValue(gamePath, out var path) && new FileInfo(GetSnapshotFile(hash, gamePath)) is { Exists: true } file)
                Remember(file, path);
        foreach (var (gamePath, filePath) in OtherFiles)
            defaultFiles[gamePath] = AddFile(gamePath, filePath);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Groups)
        {
            // Installed mods can have groups without a name, which must not stop the whole export.
            var original = group["Name"]?.ToString();
            if (string.IsNullOrWhiteSpace(original))
                original = "Options";
            var name = original;
            for (var number = 2; !names.Add(name); ++number)
                name = $"{original} ({number})";
            group["Name"] = name;

            foreach (var container in GetContainers(group))
                if (container["Files"] is JObject files)
                    foreach (var file in files.Properties())
                        file.Value = AddFile(file.Name, file.Value.ToString());
        }

        // Penumbra forgets what the groups depend on when it converts a mod from the older format, but older versions of
        // Penumbra can only read that one.
        if (Groups.Any(ModConditions.IsDependent))
        {
            var mod = JObject.FromObject(metadata);
            mod["FileVersion"] = SingleFileVersion;
            mod["DefaultData"] = JObject.FromObject(data);
            mod["Groups"] = new JArray(Groups);
            ArchiveUtil.WriteJsonEntry(archive, "meta.json", mod);
            return;
        }

        ArchiveUtil.WriteJsonEntry(archive, "meta.json", metadata);
        ArchiveUtil.WriteJsonEntry(archive, "default_mod.json", data);
        foreach (var (index, group) in Groups.Index())
        {
            var fileName = PathSanitizer.SanitizeFileSystemName(group["Name"]!.ToString(), "group").ToLowerInvariant();
            if (fileName.Length > 60)
                fileName = fileName[..60].Trim();
            ArchiveUtil.WriteJsonEntry(archive, $"group_{index + 1:D3}_{fileName}.json", group);
        }

        return;

        string AddFile(string gamePath, string filePath)
        {
            if (written.TryGetValue(filePath, out var path))
                return path;

            var file = new FileInfo(filePath);
            if (sizes.GetValueOrDefault(file.Length)?.FirstOrDefault(other => GetHash(other) == GetHash(file.FullName)) is { } same)
                return written[filePath] = written[same];

            var name = PathSanitizer.SanitizeFileSystemName(Path.GetFileName(gamePath), "file");
            path = $"{OptionFolder}/{written.Count + 1:D4}/{name}";
            archive.AddFile(filePath, path);
            path = path.Replace('/', '\\');
            Remember(file, path);
            return path;
        }

        string GetHash(string filePath)
        {
            if (!hashes.TryGetValue(filePath, out var hash))
            {
                using var stream = File.OpenRead(filePath);
                hashes[filePath] = hash = Convert.ToHexString(SHA256.HashData(stream));
            }

            return hash;
        }

        void Remember(FileInfo file, string path)
        {
            if (!written.TryAdd(file.FullName, path))
                return;

            if (!sizes.TryGetValue(file.Length, out var files))
                sizes[file.Length] = files = [];
            files.Add(file.FullName);
        }
    }
}
