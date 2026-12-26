using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using static Dellow.Services.LookTools.TextureEditor;

namespace Dellow.Services.LookTools;

/// <summary> The part that lets a picture be on one side only, where both sides have the same part of the texture. </summary>
internal static partial class SkinStamper
{
    /// <summary> Gives the sides of what is below the pictures their own textures, where that is needed. </summary>
    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    /// <returns> The look and the pictures to put on it, or null if nothing has to change. The note is for the user, or null. </returns>
    public static (SnapshotMixer.Look Look, IReadOnlyList<SkinStamp> Stamps, string? Note)? SeparateSides(SnapshotModelReader reader,
        IReadOnlyList<ViewerModel> bodies, IReadOnlyList<SkinStamp> stamps, NewFiles newFiles)
    {
        var look = reader.Files.Look;
        var shared = stamps.Select(stamp => FindSharedMaterials(bodies[0], stamp)).ToArray();
        var materials = stamps.Zip(shared).Where(item => !item.First.IsOnBothSides).SelectMany(item => item.Second)
            // Once there is such a material, it has all pictures, so that they do not depend on what is worn.
            .Concat(bodies[0].Meshes.Where(mesh => stamps.Any(stamp => TakesPicture(mesh, stamp)))
                .Select(mesh => mesh.Material.Path).Where(path => !SideTextures.IsSeparate(path) && reader.Files.HasContent(SideTextures.GetName(path))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (materials.Count == 0)
            return null;

        // What was on both sides because of the texture has to be put on each of them now.
        SkinStamp[] placed = stamps.Zip(shared).SelectMany(item => item.First.IsOnBothSides && item.Second.Any(materials.Contains)
            ? new[] { item.First, item.First.GetOtherSide() } : [item.First]).ToArray();
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        string? note = null;
        foreach (var models in bodies.SelectMany((body, i) => body.Meshes.Where(mesh => materials.Contains(mesh.Material.Path)
                         && placed.Any(stamp => (i == 0 || stamp.GearPath == null) && TakesPicture(mesh, stamp)
                                                && GetTriangles(mesh, 0).Any(triangle => IsBelow(stamp, triangle)))))
                     .GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase))
            try
            {
                var path = SideTextures.GetName(models.Key);
                if (!files.ContainsKey(path) && !swaps.ContainsKey(path))
                {
                    // Only once everything has worked, because a material without its textures would be black.
                    var textures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var material = SideTextures.CreateMaterial(
                        reader.Files.Read(models.Key) ?? throw new FileNotFoundException("A material is missing."), reader.Files.Read, (texture, content) =>
                        {
                            var hash = newFiles.Add(content, look.Files.GetValueOrDefault(texture));
                            var target = $"{OwnFolder}{hash[..16]}/{Path.GetFileName(texture)}";
                            textures[target] = hash;
                            return target;
                        });
                    foreach (var (texture, hash) in textures)
                        files[texture] = hash;
                    files[path] = newFiles.Add(material, look.Files.GetValueOrDefault(models.Key));
                }

                // The viewer can show a whole body that is not a part of the look. It gets the new material by itself.
                foreach (var meshes in models.Where(mesh => reader.Files.Exists(mesh.ModelPath)).GroupBy(mesh => mesh.ModelPath, StringComparer.OrdinalIgnoreCase))
                {
                    var model = Open(meshes.Key);
                    foreach (var index in meshes.Select(mesh => (int)model.Meshes[mesh.MeshIndex].MaterialIndex).Distinct().ToArray())
                        SideTextures.Separate(model, index, SideTextures.GetNameInModel(model.Materials[index], models.Key));
                    files[meshes.Key] = newFiles.Add(model.Write(), look.Files.GetValueOrDefault(meshes.Key));
                    swaps.Remove(meshes.Key);
                }
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] The sides of '{models.Key}' could not be separated: {ex}");
                note = $"A picture is on both sides, because they could not be separated. {ex.Message}";
            }

        return (look with { Files = files, Swaps = swaps, NewFiles = newFiles }, placed, note);

        // A model can have several materials that change.
        Penumbra.GameData.Files.MdlFile Open(string path)
            => new((files.TryGetValue(path, out var hash) ? newFiles.GetValueOrDefault(hash) : null) ?? reader.Files.Read(path)
                ?? throw new FileNotFoundException("A model is missing."));
    }

    /// <summary> The materials below a picture that have the same part of the texture on the other side. </summary>
    private static string[] FindSharedMaterials(ViewerModel model, SkinStamp stamp)
    {
        const int size = 512;
        return model.Meshes.Where(mesh => TakesPicture(mesh, stamp)).GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase)
            .Where(meshes =>
            {
                new Surface(stamp, meshes.SelectMany(mesh => GetTriangles(mesh, 0)).ToArray()).FindPoints(new Level(0, size, size), out var sharing);
                return sharing.HasFlag(TextureSharing.OtherSide);
            }).Select(meshes => meshes.Key).ToArray();
    }
}
