using Penumbra.GameData.Data;
using Penumbra.GameData.Files;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Makes the materials of a look show the same textures after it was combined with another one. Mods and the game share
/// textures between materials, so both looks can have a different texture at the same path. The materials of this look
/// then get a path of their own, because the other look may still need its texture.
/// </summary>
/// <param name="files"> The files of the combined look, which this changes. </param>
/// <param name="swaps"> The swaps of the combined look, which this changes. </param>
/// <param name="newFiles"> Gets the changed materials by their content hash. </param>
internal sealed class LookTextures(Look look, Dictionary<string, string> files, Dictionary<string, string> swaps,
    NewFiles newFiles, Func<string, byte[]?> readGameFile, Func<string, bool> gameFileExists)
{
    /// <summary> Keeps the textures of all gear, accessories and weapons. </summary>
    public void KeepOutfit()
    {
        foreach (var isAccessory in new[] { false, true })
            foreach (var path in look.Files.Keys.Concat(look.Swaps.Keys)
                         .Where(path => SnapshotMixer.IsOutfitMaterial(path, isAccessory)))
                Keep(path, [path]);
    }

    /// <summary> Keeps the textures of these materials where the combined look still has them. </summary>
    public void Keep(IEnumerable<string> materials)
    {
        foreach (var path in materials)
            if (files.GetValueOrDefault(path) == look.Files.GetValueOrDefault(path)
                && swaps.GetValueOrDefault(path) == look.Swaps.GetValueOrDefault(path))
                Keep(path, [path]);
    }

    /// <summary> A path that no other look uses for something else. </summary>
    public static string GetPrivatePath(Look look, string path)
        => look.Files.TryGetValue(path, out var hash)
            ? $"chara/dellow/{hash[..Math.Min(hash.Length, 16)]}/{Path.GetFileName(path)}"
            : $"chara/dellow/{look.Swaps.GetValueOrDefault(path, path)}";

    /// <summary>
    /// Keeps the textures of body materials that gear brought along, such as nails and piercings. Those that the other look
    /// has as well are its own.
    /// </summary>
    public void KeepBody(Look other)
    {
        foreach (var (path, hash) in look.Files.Where(item => SnapshotMixer.IsSharedBodyMaterial(item.Key)))
            if (files.GetValueOrDefault(path) == hash && !other.Files.ContainsKey(path) && !other.Swaps.ContainsKey(path))
                Keep(path, [path]);
    }

    /// <param name="source"> The path of the material in the look. </param>
    /// <param name="targets"> The paths that show this material in the combined look. </param>
    public void Keep(string source, IReadOnlyCollection<string> targets)
    {
        MtrlFile material;
        try
        {
            if (Read(source) is not { } data)
                return;

            material = new MtrlFile(data);
        }
        catch (Exception ex)
        {
            // The game may still read it, so it stays as it is.
            PluginLog.Warning($"Could not read the textures of '{source}': {ex}");
            return;
        }

        KeepShader(material.ShaderPackage.Name);
        var isChanged = false;
        for (var i = 0; i < material.Textures.Length; ++i)
        {
            if (KeepTexture(material.Textures[i]) is not { } path)
                continue;

            material.Textures[i].Path = path;
            material.Textures[i].DX11 = false;
            isChanged = true;
        }

        if (!isChanged)
            return;

        var hash = newFiles.Add(material.Write(), look.Files.GetValueOrDefault(source));
        foreach (var target in targets)
        {
            files[target] = hash;
            swaps.Remove(target);
        }
    }

    /// <returns> The path that the material has to use instead, or null if it can keep its own. </returns>
    private string? KeepTexture(MtrlFile.Texture texture)
    {
        GamePaths.Tex.HandleDx11Path(texture, out var path);
        if (!IsAvailable(path))
            path = texture.Path;
        if (!IsAvailable(path))
            return null;

        if (look.Files.TryGetValue(path, out var hash))
        {
            if (files.GetValueOrDefault(path) == hash)
                return null;

            // Adding a mod for a texture of the game would also change other materials that use it.
            if (!files.ContainsKey(path) && !swaps.ContainsKey(path) && !gameFileExists(path))
            {
                files[path] = hash;
                return null;
            }

            path = GetPrivatePath(look, path);
            files[path] = hash;
            return path;
        }

        var original = look.Swaps.GetValueOrDefault(path, path);
        if (swaps.GetValueOrDefault(path, path) == original && !files.ContainsKey(path))
            return null;

        path = GetPrivatePath(look, path);
        swaps[path] = original;
        return path;
    }

    /// <summary> Brings a shader along that only exists in the mods of the look. </summary>
    private void KeepShader(string name)
    {
        var path = $"shader/sm5/shpk/{name}";
        if (look.Files.TryGetValue(path, out var hash) && !gameFileExists(path) && !swaps.ContainsKey(path))
            files.TryAdd(path, hash);
    }

    private bool IsAvailable(string path)
        => look.Files.ContainsKey(path) || look.Swaps.ContainsKey(path) || gameFileExists(path);

    private byte[]? Read(string path)
    {
        if (look.Files.TryGetValue(path, out var hash))
            return look.ReadFile(hash);
        return readGameFile(look.Swaps.GetValueOrDefault(path, path));
    }
}
