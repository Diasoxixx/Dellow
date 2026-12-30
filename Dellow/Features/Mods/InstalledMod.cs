using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Newtonsoft.Json.Linq;

namespace Dellow.Features.Mods;

/// <summary> A mod in the folder of Penumbra. </summary>
public sealed record InstalledMod(string Directory, ModInfo Info, JObject Default, List<JObject> Groups)
{
    /// <summary> Everything in the mod that can replace files. </summary>
    public IEnumerable<JObject> Containers
        => Groups.SelectMany(PmpExportPlan.GetContainers).Prepend(Default);

    /// <summary> The full path of a file that the mod uses, or null if it is outside of the mod. </summary>
    public string? GetFilePath(string target)
    {
        var root = Path.GetFullPath(Directory) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, target.Replace('\\', '/').TrimStart('/')));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    /// <summary> Returns null if there is no mod in the folder, or only one that Dellow made from a snapshot. </summary>
    public static ModInfo? ReadInfo(string directory)
        => ReadMeta(directory, false) is { } meta ? CreateInfo(directory, meta) : null;

    /// <inheritdoc cref="ReadInfo"/>
    /// <param name="withExports"> Whether mods that Dellow made from a snapshot count as well. </param>
    public static InstalledMod? Read(string directory, bool withExports = false)
    {
        if (ReadMeta(directory, withExports) is not { } meta)
            return null;

        JObject? defaults;
        List<JObject> groups;
        if (meta["FileVersion"]?.Value<int>() >= PmpExportPlan.SingleFileVersion)
        {
            defaults = meta["DefaultData"] as JObject;
            groups = (meta["Groups"] as JArray ?? []).OfType<JObject>().ToList();
        }
        else
        {
            var defaultFile = Path.Combine(directory, "default_mod.json");
            defaults = File.Exists(defaultFile) ? ReadJson(defaultFile) : null;
            groups = System.IO.Directory.EnumerateFiles(directory, "group_*.json").Order(StringComparer.OrdinalIgnoreCase)
                .Select(file => ReadJson(file)).ToList();
        }

        return new InstalledMod(directory, CreateInfo(directory, meta), defaults ?? [], groups);
    }

    private static JObject? ReadMeta(string directory, bool withExports)
    {
        var metaFile = Path.Combine(directory, "meta.json");
        if (!File.Exists(metaFile))
            return null;

        var meta = ReadJson(metaFile);
        return !withExports && ModMetadataBuilder.IsExport(meta["Author"]?.ToString(), meta["Description"]?.ToString()) ? null : meta;
    }

    private static ModInfo CreateInfo(string directory, JObject meta)
    {
        var name = meta["Name"]?.ToString();
        return new ModInfo(string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name.Trim(),
            meta["Author"]?.ToString().Trim() ?? string.Empty, meta["Website"]?.ToString().Trim() ?? string.Empty,
            Path.GetFileName(directory));
    }

    /// <summary> Like Penumbra, this does not mind if there is something left after the end. </summary>
    private static JObject ReadJson(string filePath)
    {
        using var text = File.OpenText(filePath);
        using var reader = new JsonTextReader(text);
        return JObject.Load(reader);
    }
}
