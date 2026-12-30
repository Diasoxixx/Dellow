using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Features.Pmp;

public sealed class PmpFileDependencyGraph
{
    private static readonly byte[][] NamedExtensions =
        [".avfx"u8.ToArray(), ".scd"u8.ToArray(), ".tmb"u8.ToArray(), ".pap"u8.ToArray(), ".atex"u8.ToArray()];

    // More at once would only be slower on a hard disk.
    private const int MaximumThreads = 4;
    private const int MaximumKept = 20_000;

    /// <summary> What a file names, as it is in there. </summary>
    /// <param name="Full"> Whole game paths. </param>
    /// <param name="Relative"> Paths that can also begin at the folder of the file. </param>
    /// <param name="Materials"> The materials of a model, mostly without their folder. </param>
    private sealed record References(string[] Full, string[] Relative, string[] Materials);

    // Files of looks are called after their content, so this never changes. Several looks and exports need the same ones.
    private static readonly ConcurrentDictionary<(string Hash, string Extension), References> Known = new();

    private readonly Dictionary<string, HashSet<string>> _dependencies =
        new(StringComparer.OrdinalIgnoreCase);

    // The materials that show skin, hair and the like, and those of the body that are only there for clothes.
    private readonly HashSet<string> _customizationMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gearMaterials = new(StringComparer.OrdinalIgnoreCase);
    // Everything of the character, also outside of its folders.
    private readonly HashSet<string> _characterFiles = new(StringComparer.OrdinalIgnoreCase);
    // The textures of skin among them.
    private readonly HashSet<string> _skinTextures = new(StringComparer.OrdinalIgnoreCase);

    private PmpFileDependencyGraph()
    {
    }

    public static PmpFileDependencyGraph Build(IReadOnlyDictionary<string, string>? fileMap,
        string? filesDirectory, IEnumerable<string>? additionalGamePaths = null)
    {
        var graph = new PmpFileDependencyGraph();
        if ((fileMap == null || fileMap.Count == 0) && additionalGamePaths == null)
            return graph;
        if (string.IsNullOrWhiteSpace(filesDirectory)
            || !Directory.Exists(filesDirectory))
            return graph;

        var files = (fileMap ?? new Dictionary<string, string>())
            .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
            .Select(kvp => new FileEntry(kvp.Key, NormalizeGamePath(kvp.Key), kvp.Value))
            .GroupBy(entry => entry.NormalizedPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToDictionary(entry => entry.NormalizedPath, StringComparer.OrdinalIgnoreCase);
        if (additionalGamePaths != null)
        {
            foreach (var gamePath in additionalGamePaths)
            {
                if (string.IsNullOrWhiteSpace(gamePath))
                    continue;

                var normalized = NormalizeGamePath(gamePath);
                files.TryAdd(normalized, new FileEntry(gamePath, normalized, null));
            }
        }

        var byFileName = files.Values
            .GroupBy(entry => Path.GetFileName(entry.NormalizedPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        // Nearly all of the time goes into reading the files.
        foreach (var (entry, references) in files.Values.Where(entry => !string.IsNullOrWhiteSpace(entry.Hash)).ToArray()
                     .AsParallel().AsOrdered().WithDegreeOfParallelism(MaximumThreads)
                     .Select(entry => (Entry: entry, References: ReadReferences(entry, filesDirectory))).ToArray())
        {
            if (references == null)
                continue;

            graph.FindOwner(entry.NormalizedPath, references);
            var directory = GetGamePathDirectory(entry.NormalizedPath);
            foreach (var name in references.Full)
                graph.AddResolvedDependency(entry.NormalizedPath, name, files);
            // Mods can also have folders of their own at the top, which look like they were relative.
            foreach (var name in references.Relative)
                if (!graph.AddResolvedDependency(entry.NormalizedPath, name, files))
                    graph.AddResolvedDependency(entry.NormalizedPath, ResolveRelativeGamePath(directory, name), files);
            foreach (var material in references.Materials)
                foreach (var dependency in ResolveModelMaterial(entry.NormalizedPath, material, files, byFileName))
                    graph.AddDependency(entry.NormalizedPath, dependency.NormalizedPath);
        }

        graph.FindCharacterFiles(files.Keys);
        return graph;
    }

    /// <summary> Null if the file is not there, is damaged or is of a kind that names no others. </summary>
    private static References? ReadReferences(FileEntry entry, string filesDirectory)
    {
        var extension = Path.GetExtension(entry.NormalizedPath).ToLowerInvariant();
        if (extension is not (".mdl" or ".mtrl" or ".avfx" or ".pap" or ".tmb"))
            return null;

        try
        {
            var path = SnapshotBlobUtil.ResolveBlobPath(filesDirectory, entry.Hash!, entry.OriginalPath);
            if (!File.Exists(path))
                return null;

            var key = (entry.Hash!.ToUpperInvariant(), extension);
            if (Known.TryGetValue(key, out var known))
                return known;

            var bytes = File.ReadAllBytes(path);
            var references = extension switch
            {
                ".mdl" => new References([], [], new MdlFile(bytes).Materials.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray()),
                ".mtrl" => ReadMaterial(bytes),
                ".avfx" => new References(ReadNames(bytes), ReadEffectTextures(entry, bytes), []),
                _ => new References(ReadNames(bytes), [], [])
            };
            if (Known.Count >= MaximumKept)
                Known.Clear();
            return Known[key] = references;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Failed to inspect dependencies for '{entry.OriginalPath}': {ex.Message}");
            return null;
        }

        static string[] ReadNames(byte[] bytes)
            => NamedFiles(bytes).Distinct().ToArray();
    }

    /// <summary> The names of other files are found without understanding the effect, so they stay if this does not work. </summary>
    private static string[] ReadEffectTextures(FileEntry entry, byte[] bytes)
    {
        try
        {
            return ReadEffect(bytes).Textures.Distinct().ToArray();
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Failed to read the textures of '{entry.OriginalPath}': {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// The reader makes room for as many bytes as a block says it has before it reads them, so a damaged effect can ask for
    /// gigabytes.
    /// </summary>
    private static AvfxFile ReadEffect(byte[] bytes)
    {
        const int headerSize = 2 * sizeof(uint);
        long position = headerSize;
        var end = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(sizeof(uint)));
        while (position < end)
        {
            if (position + headerSize > bytes.Length)
                throw new InvalidDataException("The effect is cut off.");

            // Blocks are filled up to four bytes.
            var next = position + headerSize
                + (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)position + sizeof(uint))) + 3L) / 4 * 4;
            if (next > bytes.Length)
            {
                if (end > bytes.Length)
                    throw new InvalidDataException("The effect is cut off.");

                // Everything before the damage is still good.
                bytes = (byte[])bytes.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(sizeof(uint)), (uint)position);
                break;
            }

            position = next;
        }

        return new AvfxFile(bytes);
    }

    private static References ReadMaterial(byte[] bytes)
    {
        var material = new MtrlFile(bytes);
        var textures = new HashSet<string>();
        foreach (var texture in material.Textures.Where(texture => !string.IsNullOrWhiteSpace(texture.Path)))
        {
            if (GamePaths.Tex.HandleDx11Path(texture, out var dx11Path))
                textures.Add(dx11Path);
            textures.Add(texture.Path);
        }

        return new References(string.IsNullOrWhiteSpace(material.ShaderPackage.Name) ? [] : [GamePaths.Shader(material.ShaderPackage.Name)],
            [.. textures], []);
    }

    private void FindOwner(string path, References references)
    {
        if (!path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
            return;

        if (references.Full.Any(CustomizationFiles.IsShader))
            _customizationMaterials.Add(path);
        if (CustomizationFiles.IsMadeForGear(path, references.Full))
            _gearMaterials.Add(path);
    }

    /// <summary> Body mods keep the textures of the skin in folders of their own, so only its materials tell which ones these are. </summary>
    private void FindCharacterFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            var kind = CustomizationFiles.GetKind(path);
            if (kind == null || _gearMaterials.Contains(path))
                continue;

            var isMaterial = path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);
            if (isMaterial || !IsUsedByGearMaterial(path))
                _characterFiles.Add(path);
            if (!isMaterial || !_dependencies.TryGetValue(path, out var used))
                continue;

            var textures = used.Where(file => file.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)).ToArray();
            _characterFiles.UnionWith(textures);
            if (kind is "body" or "face")
                _skinTextures.UnionWith(textures);
        }

        return;

        // Such as the texture of nails that is next to the ones of the skin.
        bool IsUsedByGearMaterial(string path)
            => _gearMaterials.Any(material => !_customizationMaterials.Contains(material)
                                              && _dependencies.TryGetValue(material, out var used) && used.Contains(path));
    }

    /// <summary> Everything that the files need, and what these need in turn. </summary>
    /// <remarks>
    /// Clothes that show skin use its materials, but the skin belongs to the character and not to them. The same goes for
    /// everything else of the character, so it is only there if it is asked for.
    /// </remarks>
    public HashSet<string> ExpandDependencies(IEnumerable<string> roots)
        => ExpandDependencies(roots, out _);

    /// <param name="leftOut"> What was left out because it belongs to the character, such as the skin. </param>
    public HashSet<string> ExpandDependencies(IEnumerable<string> roots, out IReadOnlySet<string> leftOut)
    {
        var character = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root))
                continue;

            var normalized = NormalizeGamePath(root);
            if (expanded.Add(normalized))
                pending.Enqueue(normalized);
        }

        while (pending.TryDequeue(out var path))
        {
            if (!_dependencies.TryGetValue(path, out var dependencies))
                continue;

            var isCharacter = _characterFiles.Contains(path);
            // Skin that was made for the clothes needs its textures wherever they are.
            var isOwnSkin = _gearMaterials.Contains(path);
            foreach (var dependency in dependencies)
                if (!isCharacter && !isOwnSkin && _characterFiles.Contains(dependency) && !IsShared(path, dependency))
                    character.Add(dependency);
                else if (expanded.Add(dependency))
                    pending.Enqueue(dependency);
        }

        character.ExceptWith(expanded);
        leftOut = character;
        return expanded;

        // Clothes can have the same texture as the hair, such as one that is only black.
        bool IsShared(string material, string texture)
            => material.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) && !_customizationMaterials.Contains(material)
               && CustomizationFiles.GetKind(texture) == null && !_skinTextures.Contains(texture);
    }

    /// <summary> Every game path in the bytes that ends like an effect, sound, animation or effect texture. </summary>
    public static List<string> NamedFiles(ReadOnlySpan<byte> bytes)
    {
        var names = new List<string>();
        foreach (var extension in NamedExtensions)
        {
            var end = 0;
            while (bytes[end..].IndexOf(extension) is var offset and >= 0)
            {
                var start = end + offset;
                end = start + extension.Length;
                while (start > 0 && bytes[start - 1] is > (byte)' ' and < 0x7F)
                    --start;
                names.Add(Encoding.ASCII.GetString(bytes[start..end]));

                // Mods can have folders with spaces, but a space can also be something else in front of the name.
                var longStart = start;
                while (longStart > Math.Max(0, start - 260) && bytes[longStart - 1] is >= (byte)' ' and < 0x7F)
                    --longStart;
                if (longStart < start && Encoding.ASCII.GetString(bytes[longStart..end]).TrimStart() is var longName && longName.Length > end - start)
                    names.Add(longName);
            }
        }

        return names;
    }

    /// <summary> The game paths of everything that an effect names. </summary>
    public static IEnumerable<string> FindNamedFiles(byte[] effect)
    {
        var names = NamedFiles(effect);
        try
        {
            names.AddRange(ReadEffect(effect).Textures);
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[PMP] Failed to read the textures of an effect: {ex.Message}");
        }

        return names.Select(NormalizeGamePath).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <returns> Whether the file is there. </returns>
    private bool AddResolvedDependency(string parent, string dependency,
        IReadOnlyDictionary<string, FileEntry> files)
    {
        var normalized = NormalizeGamePath(dependency);
        if (!files.ContainsKey(normalized))
            return false;

        AddDependency(parent, normalized);
        return true;
    }

    private void AddDependency(string parent, string dependency)
    {
        if (string.Equals(parent, dependency, StringComparison.OrdinalIgnoreCase))
            return;

        if (!_dependencies.TryGetValue(parent, out var dependencies))
        {
            dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _dependencies[parent] = dependencies;
        }

        dependencies.Add(dependency);
    }

    private static IEnumerable<FileEntry> ResolveModelMaterial(string modelPath, string materialReference,
        IReadOnlyDictionary<string, FileEntry> files,
        IReadOnlyDictionary<string, FileEntry[]> byFileName)
    {
        var normalizedReference = NormalizeGamePath(materialReference);
        if (files.TryGetValue(normalizedReference, out var exact))
            return [exact];

        var fileName = Path.GetFileName(normalizedReference);
        if (string.IsNullOrEmpty(fileName))
            return [];

        byFileName.TryGetValue(fileName, out var candidates);
        // The game uses the skin of the character for any race in the name, so female feet can ask for the one of a man.
        // Hrothgar have the same names in a folder for each pattern of their fur.
        if (OutfitFiles.SkinMaterialNameRegex().Match(fileName) is { Success: true } skin)
            return candidates ?? byFileName.Where(group => OutfitFiles.SkinMaterialNameRegex().Match(group.Key) is { Success: true } other
                                                           && other.Groups["suffix"].Value.Equals(skin.Groups["suffix"].Value, StringComparison.OrdinalIgnoreCase))
                .SelectMany(group => group.Value);
        if (candidates == null)
            return [];

        var assetRoot = GetAssetRoot(modelPath);
        var rootedCandidates = candidates
            .Where(candidate => string.Equals(GetAssetRoot(candidate.NormalizedPath), assetRoot,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (rootedCandidates.Length > 0)
            return rootedCandidates;

        return candidates.Length == 1 ? candidates : [];
    }

    private static string ResolveRelativeGamePath(string baseDirectory, string path)
    {
        var normalized = NormalizeGamePath(path);
        if (normalized.StartsWith("--", StringComparison.Ordinal))
            normalized = normalized[2..];
        if (IsRootedGamePath(normalized) || normalized.IndexOf(':') >= 0)
            return normalized;

        var segments = baseDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count > 0)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    private static string GetAssetRoot(string path)
    {
        var normalized = NormalizeGamePath(path);
        var modelIndex = normalized.IndexOf("/model/", StringComparison.OrdinalIgnoreCase);
        var materialIndex = normalized.IndexOf("/material/", StringComparison.OrdinalIgnoreCase);
        var splitIndex = modelIndex >= 0 && materialIndex >= 0
            ? Math.Min(modelIndex, materialIndex)
            : Math.Max(modelIndex, materialIndex);
        return splitIndex >= 0 ? normalized[..splitIndex] : GetGamePathDirectory(normalized);
    }

    private static string GetGamePathDirectory(string path)
    {
        var normalized = NormalizeGamePath(path);
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash <= 0 ? string.Empty : normalized[..lastSlash];
    }

    private static bool IsRootedGamePath(string path)
        => path.StartsWith("chara/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("vfx/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("ui/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("common/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase)
           || path.StartsWith("shader/", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeGamePath(string path)
        => path.Replace('\\', '/').Trim().TrimStart('/');

    private readonly record struct FileEntry(string OriginalPath, string NormalizedPath, string? Hash);
}
