using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Services.Bodies;
using Dellow.Services.MaterialFixes;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <summary>
/// Stands in for materials and textures that are nowhere, so that nothing is invisible without them. What the game has itself
/// needs nothing, since it is used without the file of the mod.
/// </summary>
/// <param name="files"> The files of the look by game path, which get the new ones. </param>
/// <param name="present"> Where the files are that the look has, by game path. </param>
/// <param name="swaps"> The game paths that show another file of the game. </param>
internal sealed partial class SubstituteFiles(GameRaceData game, IDictionary<string, string> files, IDictionary<string, string> present,
    IReadOnlyCollection<string> swaps)
{
    private const int MaximumKept = 20_000;
    private const int TextureSize = 4, HeaderSize = 80;
    private const string MaterialFolder = "/material/";

    // Files are called after their content, so this never changes.
    private static readonly ConcurrentDictionary<string, (string Path, uint SamplerId)[]> KnownTextures = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _swaps = new(swaps, StringComparer.OrdinalIgnoreCase);

    /// <summary> Uses a material that is there for the same item or skin. </summary>
    /// <param name="missing"> The game paths that the look has no files for. Loses the ones that were replaced. </param>
    public void AddMaterials(ICollection<string> missing)
    {
        foreach (var path in missing.Where(path => HasExtension(path, ".mtrl") && !game.FileExists(path)).ToArray())
        {
            if (FindPresentMaterial(path) is { } other)
            {
                files[path] = files[other];
                present[path] = present[other];
            }
            else if (FindGameMaterial(path) is { } original && game.ReadFile(original) is { } content)
            {
                Add(path, content);
            }
            else
            {
                continue;
            }

            missing.Remove(path);
            PluginLog.Debug($"[Complete] '{path}' has another material.");
        }
    }

    /// <summary> The materials of models that neither the look nor the game has. </summary>
    public List<string> FindNeededMaterials(IEnumerable<string> models)
    {
        var result = new List<string>();
        foreach (var path in models.Where(path => HasExtension(path, ".mdl") && present.ContainsKey(path)))
        {
            string[] names;
            try
            {
                names = new MdlFile(File.ReadAllBytes(present[path])).Materials;
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"[Complete] The materials of '{path}' could not be read: {ex.Message}");
                continue;
            }

            foreach (var name in names.Select(name => name.TrimStart('/')).Where(name => name.Length > 0 && !name.Contains('/')))
            {
                var skin = SkinRegex().Match(name);
                // The game uses the skin of the character for any race in the name.
                if (present.Keys.Concat(_swaps).Select(other => Path.GetFileName(other)).Any(other => other.Equals(name, StringComparison.OrdinalIgnoreCase)
                        || (skin.Success && SkinRegex().Match(other) is { Success: true } match
                            && match.Groups["kind"].Value.Equals(skin.Groups["kind"].Value, StringComparison.OrdinalIgnoreCase))))
                    continue;

                if (skin.Success)
                {
                    result.Add($"chara/human/c{skin.Groups["race"].Value}/obj/body/b{skin.Groups["body"].Value}/material/v0001/{name}");
                    continue;
                }

                // The version is in the settings of the item, and the other materials of it are in the right folder already.
                var root = LookCompleter.GetRoot(path);
                result.AddRange(present.Keys.Where(other => HasExtension(other, ".mtrl") && other.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    .Select(other => other[..(other.LastIndexOf('/') + 1)]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    .Select(folder => folder + name));
            }
        }

        return [.. result.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary> Adds plain textures. </summary>
    /// <param name="missing"> The game paths that the look has no files for. Loses the ones that were replaced. </param>
    /// <param name="isWhole"> Whether these are all files of the look, so that textures it does not even know about are missing, too. </param>
    public void AddTextures(ICollection<string> missing, bool isWhole)
    {
        if (!isWhole && !missing.Any(path => HasExtension(path, ".tex")))
            return;

        foreach (var (material, location) in present.Where(file => HasExtension(file.Key, ".mtrl")).ToArray())
            foreach (var (path, samplerId) in GetTextures(files[material], location))
            {
                if (present.ContainsKey(path) || _swaps.Contains(path) || game.FileExists(path))
                    continue;

                var name = missing.FirstOrDefault(other => other.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (name == null && !isWhole)
                    continue;

                Add(name ?? path, CreateTexture(samplerId, material));
                if (name != null)
                    missing.Remove(name);
                PluginLog.Debug($"[Complete] '{path}' is a plain texture.");
            }
    }

    private void Add(string gamePath, byte[] content)
    {
        var hash = FoundFiles.Add(content, Path.GetExtension(gamePath).ToLowerInvariant());
        if (FoundFiles.Find(hash) is not { } location)
            return;

        files[gamePath] = hash;
        present[gamePath] = location;
    }

    private string? FindPresentMaterial(string path)
    {
        var name = Path.GetFileName(path);
        var others = present.Keys.Where(other => HasExtension(other, ".mtrl") && !other.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (SkinRegex().Match(name) is { Success: true } skin)
            return others.FirstOrDefault(other => SkinRegex().Match(Path.GetFileName(other)) is { Success: true } match
                                                  && match.Groups["kind"].Value.Equals(skin.Groups["kind"].Value, StringComparison.OrdinalIgnoreCase));

        var index = path.LastIndexOf(MaterialFolder, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return null;

        // Other versions of the item have the same names. The parts of a face are too different to stand in for each other.
        var folder = path[..(index + MaterialFolder.Length)];
        var isHuman = path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase);
        return others.Where(other => other.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                                     && (!isHuman || GetPart(other).Equals(GetPart(path), StringComparison.OrdinalIgnoreCase)))
            .MinBy(other => MaterialSearch.GetDifference(Path.GetFileName(other), name));

        static string GetPart(string material)
            => PartRegex().Match(Path.GetFileName(material)).Groups["part"].Value;
    }

    private string? FindGameMaterial(string path)
    {
        if (SkinRegex().Match(Path.GetFileName(path)) is { Success: true } skin)
        {
            // What body mods add to the skin would be all over it.
            if (BodyKinds.IsAddition(skin.Groups["kind"].Value))
                return null;

            var race = skin.Groups["race"].Value;
            return new[] { race, int.Parse(race, CultureInfo.InvariantCulture) / 100 % 2 == 0 ? "0201" : "0101", "0101" }
                .Select(code => $"chara/human/c{code}/obj/body/b0001/material/v0001/mt_c{code}b0001_a.mtrl").FirstOrDefault(game.FileExists);
        }

        return new[] { path, VersionRegex().Replace(path, "/v0001/") }.SelectMany(SnapshotModelReader.GetOriginalPaths)
            .FirstOrDefault(game.FileExists);
    }

    private static (string Path, uint SamplerId)[] GetTextures(string hash, string location)
    {
        if (KnownTextures.TryGetValue(hash, out var known))
            return known;

        var result = new List<(string, uint)>();
        try
        {
            var material = new MtrlFile(File.ReadAllBytes(location));
            foreach (var sampler in material.ShaderPackage.Samplers)
            {
                if (sampler.TextureIndex >= material.Textures.Length)
                    continue;

                var texture = material.Textures[sampler.TextureIndex];
                GamePaths.Tex.HandleDx11Path(texture, out var path);
                path = GamePathUtil.Normalize(path);
                // Tools put a dummy where a material has no texture.
                if (path.StartsWith("chara/", StringComparison.OrdinalIgnoreCase) && HasExtension(path, ".tex")
                    && !path.EndsWith("/dummy.tex", StringComparison.OrdinalIgnoreCase))
                    result.Add((path, sampler.SamplerId));
            }
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"[Complete] The textures of a material could not be read: {ex.Message}");
            // The file can be fine, and only in use by something else at the moment.
            if (ex is IOException or UnauthorizedAccessException)
                return [];
        }

        if (KnownTextures.Count >= MaximumKept)
            KnownTextures.Clear();
        return KnownTextures[hash] = [.. result];
    }

    /// <summary> A small picture with one color, which changes as little as possible. </summary>
    private static byte[] CreateTexture(uint samplerId, string material)
    {
        // Blue, green, red and alpha.
        var color = samplerId switch
        {
            // Flat, and not transparent.
            ShpkFile.NormalSamplerId => 0xFF_80_80_FFu,
            // The first row of the table of colors.
            ShpkFile.IndexSamplerId => 0xFF_00_FF_00u,
            ShpkFile.MaskSamplerId or ShpkFile.SpecularSamplerId => 0xFF_80_80_80u,
            // The color of the skin is on top of this.
            _ when material.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase) || material.Contains("/obj/face/", StringComparison.OrdinalIgnoreCase)
                => 0xFF_D8_B8_A8u,
            _ => 0xFF_B0_B0_B0u
        };
        var data = new byte[HeaderSize + TextureSize * TextureSize * sizeof(uint)];
        const uint isPlainPicture = 0x00800000, blueGreenRedAlpha = 0x1450;
        BinaryPrimitives.WriteUInt32LittleEndian(data, isPlainPicture);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), blueGreenRedAlpha);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), TextureSize);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), TextureSize);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 1);
        data[14] = data[15] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), HeaderSize);
        for (var i = HeaderSize; i < data.Length; i += sizeof(uint))
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i), color);
        return data;
    }

    private static bool HasExtension(string path, string extension)
        => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^mt_c(?<race>\d{4})b(?<body>\d{4})_(?<kind>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinRegex();

    [GeneratedRegex(@"^mt_c\d{4}[a-z]\d{4}_(?<part>[a-z]{3})_", RegexOptions.IgnoreCase)]
    private static partial Regex PartRegex();

    [GeneratedRegex(@"/v\d{4}/", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();
}
