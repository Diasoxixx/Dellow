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

    /// <summary> Returns null if there is no mod in the folder, or only one that Dellow made from a snapshot. </summary>
    public static ModInfo? ReadInfo(string directory)
        => ReadMeta(directory) is { } meta ? CreateInfo(directory, meta) : null;

    /// <inheritdoc cref="ReadInfo"/>
    public static InstalledMod? Read(string directory)
    {
        if (ReadMeta(directory) is not { } meta)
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
            defaults = File.Exists(defaultFile) ? JObject.Parse(File.ReadAllText(defaultFile)) : null;
            groups = System.IO.Directory.EnumerateFiles(directory, "group_*.json").Order(StringComparer.OrdinalIgnoreCase)
                .Select(file => JObject.Parse(File.ReadAllText(file))).ToList();
        }

        return new InstalledMod(directory, CreateInfo(directory, meta), defaults ?? [], groups);
    }

    private static JObject? ReadMeta(string directory)
    {
        var metaFile = Path.Combine(directory, "meta.json");
        if (!File.Exists(metaFile))
            return null;

        var meta = JObject.Parse(File.ReadAllText(metaFile));
        return meta["Author"]?.ToString() == ModMetadataBuilder.ExportAuthor ? null : meta;
    }

    private static ModInfo CreateInfo(string directory, JObject meta)
    {
        var name = meta["Name"]?.ToString();
        return new ModInfo(string.IsNullOrWhiteSpace(name) ? Path.GetFileName(directory) : name.Trim(),
            meta["Author"]?.ToString().Trim() ?? string.Empty, meta["Website"]?.ToString().Trim() ?? string.Empty);
    }
}
