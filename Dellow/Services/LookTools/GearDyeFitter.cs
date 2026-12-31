using Dellow.Features.Pmp;
using Dellow.Services.ModelViewer;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <summary> A material of a piece that a look has on. </summary>
/// <param name="Key"> Where its advanced dyes are in the design, without the number of the row. </param>
/// <param name="Name"> The name in the model, without folders. </param>
/// <param name="Content"> The material file, or null if it is missing. </param>
/// <param name="CanHaveDyes"> Whether it has a table of colors. Skin has none, for example. </param>
internal sealed record WornMaterial(uint Key, GearModel Gear, string PieceName, string Name, byte[]? Content, bool CanHaveDyes);

/// <summary>
/// Advanced dyes are saved with the number of a material in a model. The gear of the user can have another model with another
/// order, and designs still have dyes of gear that was taken off before. The viewer does not show those.
/// </summary>
internal static class GearDyeFitter
{
    private const int RowBits = 8;

    /// <param name="Design"> The design with the advanced dyes that fit to the gear that the user has. </param>
    /// <param name="LeftOut"> The number of dyes for materials that the look does not have. </param>
    /// <param name="Moved"> The number of dyes whose material has another number in the gear of the user. </param>
    /// <param name="Different"> The pieces that look different, because the user has another mod for them, or none. </param>
    public sealed record Result(JObject Design, int LeftOut, int Moved, IReadOnlyList<string> Different);

    /// <param name="materials"> All materials of what the look has on. </param>
    /// <param name="ownFiles"> The files that the character of the user shows, each with the paths in the game that it is for. </param>
    /// <param name="read"> Reads one of them. </param>
    public static Result Fit(JObject design, IReadOnlyList<WornMaterial> materials, IReadOnlyDictionary<string, HashSet<string>> ownFiles,
        Func<string, byte[]?> read)
    {
        var own = new Dictionary<GearModel, string[]>();
        var ownMaterials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, gamePaths) in ownFiles)
        {
            foreach (var gamePath in gamePaths)
            {
                if (gamePath.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase))
                    ownMaterials[GetName(gamePath)] = file;
                else if (gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && GearModel.Parse(gamePath) is { } gear
                         && TryRead(file) is { } data)
                    own[gear] = [.. new MdlFile(data).Materials.Select(GetName)];
            }
        }

        var result = (JObject)design.DeepClone();
        var places = materials.ToDictionary(material => material.Key >> RowBits);
        // The number of the material is above the one of the row.
        var pieces = materials.Select(material => material.Key >> (2 * RowBits)).ToHashSet();
        var different = materials.Where(IsDifferent).Select(material => material.PieceName).Distinct().ToArray();
        var (leftOut, moved) = (0, 0);
        if (result["Materials"] is JObject dyes)
        {
            var fitting = new JObject();
            foreach (var dye in dyes.Properties())
            {
                if (!uint.TryParse(dye.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
                    || !pieces.Contains(key >> (2 * RowBits)))
                {
                    fitting[dye.Name] = dye.Value.DeepClone();
                    continue;
                }

                if (!places.TryGetValue(key >> RowBits, out var material) || !material.CanHaveDyes)
                {
                    ++leftOut;
                    continue;
                }

                var index = (int)((key >> RowBits) & byte.MaxValue);
                var ownIndex = FindOwnIndex(material, index);
                if (ownIndex < 0)
                    ownIndex = index;
                if (ownIndex != index)
                    ++moved;
                var ownKey = (key & ~((uint)byte.MaxValue << RowBits)) | ((uint)ownIndex << RowBits);
                fitting[ownKey.ToString("X8", CultureInfo.InvariantCulture)] = dye.Value.DeepClone();
            }

            result["Materials"] = fitting;
        }

        return new Result(result, leftOut, moved, different);

        int FindOwnIndex(WornMaterial material, int index)
        {
            // Without its model, there is nothing to compare with.
            if (!own.TryGetValue(material.Gear, out var names))
                return index;

            return index < names.Length && IsSame(names[index], material.Name)
                ? index
                : Array.FindIndex(names, name => IsSame(name, material.Name));
        }

        bool IsDifferent(WornMaterial material)
        {
            if (!material.CanHaveDyes || material.Content == null || !own.TryGetValue(material.Gear, out var names))
                return false;

            return !names.Contains(material.Name, StringComparer.OrdinalIgnoreCase)
                   || (ownMaterials.TryGetValue(material.Name, out var file) && TryRead(file) is { } data
                                                                             && !data.AsSpan().SequenceEqual(material.Content));
        }

        byte[]? TryRead(string file)
        {
            try
            {
                return read(file);
            }
            catch (Exception ex)
            {
                PluginLog.Debug($"'{file}' could not be read: {ex.Message}");
                return null;
            }
        }
    }

    public static string GetName(string path)
        => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static bool IsSame(string name, string other)
        => name.Equals(other, StringComparison.OrdinalIgnoreCase);
}
