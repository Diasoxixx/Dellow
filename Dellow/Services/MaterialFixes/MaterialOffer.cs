using Dellow.Services.ModelViewer;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.MaterialFixes;

/// <summary> A material that could be used for one that is missing. </summary>
/// <param name="Title"> Where it is from, for people. </param>
/// <param name="ReadFile"> Finds what the material needs by its game path, in the place where the material is from. </param>
public sealed record MaterialOffer(string Title, byte[] Content, Func<string, byte[]?> ReadFile)
{
    // For textures whose path has something else in this look.
    private const string OwnFolder = "chara/dellow/";

    /// <summary> A material from a file on the computer. Its textures are looked for close to it. </summary>
    public static MaterialOffer FromFile(string filePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        return new MaterialOffer(Path.GetFileName(filePath), File.ReadAllBytes(filePath), Find);

        byte[]? Find(string gamePath)
        {
            var name = Path.GetFileName(gamePath);
            List<string> places = [Path.Combine(folder, name)];
            // Mods mostly have the folders of the game, or one for the textures.
            const int maximumDepth = 10;
            var parent = folder;
            for (var i = 0; i < maximumDepth && parent != null; ++i, parent = Path.GetDirectoryName(parent))
            {
                places.Add(Path.Combine(parent, gamePath));
                places.Add(Path.Combine(parent, "texture", name));
                places.Add(Path.Combine(parent, "textures", name));
            }

            return places.FirstOrDefault(File.Exists) is { } path ? File.ReadAllBytes(path) : null;
        }
    }

    private MtrlFile ReadMaterial()
    {
        try
        {
            if (new MtrlFile(Content) is { Valid: true } material)
                return material;
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Materials] '{Title}' is not a material: {ex}");
        }

        throw new InvalidDataException("This is not a material that Dellow can read.");
    }

    /// <summary> Puts everything together that the look needs to show this material. </summary>
    /// <param name="files"> The files that the look has, by their game path. </param>
    /// <param name="existsInGame"> Whether there is a file without the ones of the look. </param>
    /// <returns> The replacement, its files, and what could not be found for it. </returns>
    public (MaterialFix Fix, IReadOnlyDictionary<string, byte[]> Contents, IReadOnlyList<string> Missing) CreateFix(
        MissingMaterial missing, IReadOnlyDictionary<string, string> files, Func<string, bool> existsInGame)
    {
        var fix = new MaterialFix { Name = missing.Name, Source = Title };
        var contents = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var notFound = new List<string>();
        var material = ReadMaterial();
        var hasChanged = false;
        for (var i = 0; i < material.Textures.Length; ++i)
        {
            ref var texture = ref material.Textures[i];
            GamePaths.Tex.HandleDx11Path(texture, out var path);
            path = GamePathUtil.Normalize(path);
            if (path.Length == 0 || path.EndsWith("/dummy.tex", StringComparison.OrdinalIgnoreCase))
                continue;

            if (ReadFile(path) is not { } content)
            {
                if (!files.ContainsKey(path) && !existsInGame(path))
                    notFound.Add(Path.GetFileName(path));
                continue;
            }

            if (IsFree(path, content))
            {
                Add(path, content);
                continue;
            }

            // Other parts of the look need what is there, so this gets a place of its own.
            texture.Path = $"{OwnFolder}{PluginUtil.GetFileHash(content).ToLowerInvariant()}{Path.GetExtension(path)}";
            texture.DX11 = false;
            hasChanged = true;
            Add(texture.Path, content);
        }

        // Some mods have their own version of a shader.
        var shader = $"shader/sm5/shpk/{material.ShaderPackage.Name}";
        if (ReadFile(shader) is { } package && IsFree(shader, package))
            Add(shader, package);
        else if (!files.ContainsKey(shader) && !existsInGame(shader))
            notFound.Add(material.ShaderPackage.Name);

        var result = hasChanged ? material.Write() : Content;
        foreach (var path in missing.GamePaths)
            Add(path, result);
        return (fix, contents, notFound);

        // Also with the same content, since that can be from another replacement, which can be taken back.
        bool IsFree(string path, byte[] content)
            => files.TryGetValue(path, out var known)
                ? string.Equals(known, PluginUtil.GetFileHash(content), StringComparison.OrdinalIgnoreCase)
                : !existsInGame(path);

        void Add(string path, byte[] content)
        {
            contents[path] = content;
            fix.Files[path] = PluginUtil.GetFileHash(content);
        }
    }
}
