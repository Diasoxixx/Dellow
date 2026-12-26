using Dellow.Common.Utilities;
using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Files;

namespace Dellow.Services.SnapshotManager;

public static partial class SnapshotMixer
{
    /// <summary>
    /// A character with a picture on one side has a skin with its own texture for each side. All gear that shows skin needs the
    /// layout for that, and must not have it on another character.
    /// </summary>
    /// <returns> The outfit for the skin of the character. </returns>
    private static Look FitSkinSides(GameRaceData game, Look outfit, Look character, RaceConversionParts parts, NewFiles newFiles)
    {
        var separate = GetSeparateSkins(character);
        if (separate.Count == 0 && GetSeparateSkins(outfit).Count == 0)
            return outfit;

        var files = outfit.Files.Where(file => !IsSeparateSkin(file.Key) || separate.Contains(GetSkinName(file.Key)))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(outfit.Swaps, StringComparer.OrdinalIgnoreCase);
        var outfitFiles = new OutfitFiles(game, outfit, character, parts);
        foreach (var (path, _, materials) in outfitFiles.Models.Where(model => parts.HasFlag(model.Part)))
            try
            {
                MdlFile? model = null;
                for (var i = 0; i < materials.Length; ++i)
                {
                    if (GetSkinName(materials[i]) is not { Length: > 0 } name)
                        continue;

                    if (SideTextures.IsSeparate(materials[i]) && !separate.Contains(name))
                        SideTextures.Combine(model ??= new MdlFile(outfitFiles.Read(path)!), i, SideTextures.GetOriginalName(materials[i]));
                    else if (!SideTextures.IsSeparate(materials[i]) && separate.Contains(name + SideTextures.Ending))
                        SideTextures.Separate(model ??= new MdlFile(outfitFiles.Read(path)!), i, SideTextures.GetName(materials[i]));
                }

                if (model == null)
                    continue;

                files[path] = newFiles.Add(model.Write(), outfit.Files.GetValueOrDefault(path));
                swaps.Remove(path);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"The skin in '{path}' could not get its own sides: {ex}");
            }

        return outfit with { Files = files, Swaps = swaps, NewFiles = newFiles };

        static HashSet<string> GetSeparateSkins(Look look)
            => look.Files.Keys.Concat(look.Swaps.Keys).Where(IsSeparateSkin).Select(GetSkinName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        static bool IsSeparateSkin(string path)
            => SideTextures.IsSeparate(path) && IsSharedBodyMaterial(path);

        // The part after the numbers of the race and the body, or nothing for other materials.
        static string GetSkinName(string path)
            => OutfitFiles.SkinMaterialNameRegex().Match(Path.GetFileName(GamePathUtil.Normalize(path))).Groups["suffix"].Value;
    }
}
