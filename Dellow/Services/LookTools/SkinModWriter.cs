using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.Models;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.LookTools;

[Flags]
public enum SkinModParts
{
    Body = 1,
    Face = 2
}

/// <summary> Makes a mod for Penumbra out of the skin of a look, with the pictures on it, but without gear, hair and anything else. </summary>
internal sealed partial class SkinModWriter(LookFiles files)
{
    private const string SkinShader = "skin.shpk";

    // Of the mod: files of the look by hash, files that are made for the mod, and paths of the game.
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _newFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _swaps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Whether a look has skin from mods. </summary>
    public static SkinModParts Find(IEnumerable<string> gamePaths)
    {
        var result = default(SkinModParts);
        foreach (var path in gamePaths)
            result |= BodyRegex().IsMatch(path) ? SkinModParts.Body : FaceSkinRegex().IsMatch(path) ? SkinModParts.Face : default;
        return result;
    }

    /// <returns> What the user has to know about the mod, or null. </returns>
    /// <exception cref="FileNotFoundException"> The look has no skin of its own. </exception>
    public string? Write(string outputPath, SkinModParts parts)
    {
        var notes = new List<string>();
        var paths = files.Look.Files.Keys.Concat(files.Look.Swaps.Keys).ToArray();
        if (parts.HasFlag(SkinModParts.Body))
            AddBody(paths, notes);
        if (parts.HasFlag(SkinModParts.Face))
            AddFace(paths);
        if (_files.Count + _newFiles.Count + _swaps.Count == 0)
            throw new FileNotFoundException("This look has no skin from mods, and no picture on its skin.");

        var plan = new PmpExportPlan(new Dictionary<string, string>(), _swaps, new MetaDictionary(), files.Look.Paths.FilesDirectory);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            var missing = 0;
            foreach (var (gamePath, hash) in _files)
                if (files.Look.NewFiles.TryGetValue(hash, out var content))
                    AddNew(gamePath, content);
                else if (files.Look.FindFile(hash) is { } file)
                    plan.OtherFiles[gamePath] = file;
                else
                    ++missing;
            foreach (var (gamePath, content) in _newFiles)
                AddNew(gamePath, content);
            if (missing > 0)
                notes.Add($"{missing} file(s) of the skin are missing in this look.");
            if (plan.RemoveDamagedFiles() is { } damaged)
                notes.Add(damaged);
            if (plan.OtherFiles.Count + plan.Swaps.Count == 0)
                throw new FileNotFoundException("The files of the skin are missing in this look.");

            using (var archive = new ZipWriter(temporaryPath))
            {
                plan.Write(archive, ModMetadataBuilder.BuildSnapshotMetadata(Path.GetFileNameWithoutExtension(outputPath)),
                    new PmpDefaultMod { FileSwaps = plan.Swaps });
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryPath, outputPath);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
            DeleteDirectory(temporaryDirectory);
        }

        return notes.Count > 0 ? string.Join('\n', notes) : null;

        void AddNew(string gamePath, byte[] content)
        {
            var path = Path.Combine(temporaryDirectory, $"{plan.OtherFiles.Count}");
            File.WriteAllBytes(path, content);
            plan.OtherFiles[gamePath] = path;
        }
    }

    /// <summary> All gear shows the skin of the body, so the mod has to work with models that it does not have. </summary>
    private void AddBody(IEnumerable<string> paths, List<string> notes)
    {
        var hasJoined = false;
        foreach (var path in paths.Where(path => BodyRegex().IsMatch(path)))
            if (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                Add(path);
            else if (!SideTextures.IsSeparate(path))
                AddMaterial(path, true);

        // Only the models of this look know the halves for each side.
        foreach (var path in paths.Where(path => BodyRegex().IsMatch(path) && SideTextures.IsSeparate(path)))
            hasJoined |= JoinSides(path);
        if (hasJoined)
            notes.Add("Left and right share one texture on this body, so a picture is on both sides in this mod. It has to work with all gear. "
                      + "Bodies such as Bibo+ and TBSE do not have this problem.");
    }

    private bool JoinSides(string path)
    {
        var target = SideTextures.GetOriginalName(path);
        var changed = new MtrlFile(files.Read(path) ?? throw new FileNotFoundException("A material of the skin is missing."));
        var material = new MtrlFile(files.Read(target) ?? throw new FileNotFoundException("The skin from before the picture is missing."));
        if (changed.Textures.Length != material.Textures.Length)
            throw new InvalidDataException("The skin does not fit the one from before the picture.");

        AddMaterial(target, true);
        var hasChanged = false;
        for (var i = 0; i < material.Textures.Length; ++i)
        {
            if (Read(changed.Textures[i]) is not { } data || Read(material.Textures[i]) is not { } original
                                                         || SideTextures.Join(data, original) is not { } joined)
                continue;

            var texture = $"{SkinStamper.OwnFolder}{PluginUtil.GetFileHash(joined)[..16]}/{Path.GetFileName(material.Textures[i].Path)}";
            _newFiles[texture] = joined;
            material.Textures[i].Path = texture;
            material.Textures[i].DX11 = false;
            hasChanged = true;
        }

        if (!hasChanged)
            return false;

        _files.Remove(target);
        _swaps.Remove(target);
        _newFiles[target] = material.Write();
        return true;

        byte[]? Read(MtrlFile.Texture texture)
        {
            GamePaths.Tex.HandleDx11Path(texture, out var name);
            return files.Read(name) ?? files.Read(texture.Path);
        }
    }

    private void AddFace(IReadOnlyCollection<string> paths)
    {
        // A face with a picture on one side needs its own model, and that one needs all of its materials.
        var folders = paths.Where(path => FaceSkinRegex().IsMatch(path) && SideTextures.IsSeparate(path))
            .Select(path => path[..(path.LastIndexOf("/material/", StringComparison.OrdinalIgnoreCase) + 1)]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            if (folders.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
            {
                if (path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
                    AddMaterial(path, false);
                else
                    Add(path);
                if (path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && files.Read(path) is { } model)
                    foreach (var material in new MdlFile(model).Materials.Select(name => name.TrimStart('/')).Where(SnapshotMixer.IsFullPath))
                        AddMaterial(material, false);
            }
            else if (FaceSkinRegex().IsMatch(path))
            {
                AddMaterial(path, true);
            }
            else if (FaceTextureRegex().IsMatch(path))
            {
                Add(path);
            }
    }

    /// <param name="onlySkin"> Whether nails, piercings and the like stay out of the mod. </param>
    private void AddMaterial(string path, bool onlySkin)
    {
        try
        {
            if (files.Read(path) is not { } data)
            {
                Add(path);
                return;
            }

            var material = new MtrlFile(data);
            if (onlySkin && !material.ShaderPackage.Name.Equals(SkinShader, StringComparison.OrdinalIgnoreCase))
                return;

            Add(path);
            foreach (var texture in material.Textures)
            {
                GamePaths.Tex.HandleDx11Path(texture, out var name);
                Add(name);
                Add(texture.Path);
            }
        }
        catch (Exception ex)
        {
            // The game may still be able to read it.
            PluginLog.Warning($"[Skin mod] '{path}' could not be read: {ex.Message}");
            Add(path);
        }
    }

    /// <summary> Files of the game do not have to be in the mod. </summary>
    private void Add(string path)
    {
        if (files.Look.Files.TryGetValue(path, out var hash))
            _files[path] = hash;
        else if (files.Look.Swaps.TryGetValue(path, out var swap))
            _swaps[path] = swap;
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Skin mod] Could not delete the temporary folder '{path}': {ex.Message}");
        }
    }

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/body/b\d{4}/(material|texture)/.+\.(mtrl|tex)$", RegexOptions.IgnoreCase)]
    private static partial Regex BodyRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/face/f\d{4}/material/(v\d{4}/)?[^/]+_fac_[^/]+\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex FaceSkinRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/obj/face/f\d{4}/texture/[^/]+_fac_[^/]+\.tex$", RegexOptions.IgnoreCase)]
    private static partial Regex FaceTextureRegex();
}
