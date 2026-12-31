using Dellow.Common;
using Dellow.Services.LookTools;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

/// <summary> A material that already has the colors of its advanced dyes, for the game. </summary>
internal sealed record DyedMaterial(string GamePath, byte[] Content);

public sealed partial class SnapshotModelReader
{
    private IReadOnlyList<DyedMaterial>? _dyedMaterials;

    /// <summary> Where the advanced dyes of a material of the gear are in the design, as two pieces can share it. </summary>
    internal HashSet<uint> GetDyeKeys(string materialPath)
    {
        var problems = _problems;
        _problems = [];
        var result = new HashSet<uint>();
        try
        {
            foreach (var piece in _worn.Values.SelectMany(pieces => pieces))
            {
                try
                {
                    var source = CreateSource(piece, _ => false);
                    for (var index = 0; index < source.Model.Materials.Length; ++index)
                        if (materialPath.Equals(source.FindMaterial(source.Model.Materials[index]), StringComparison.OrdinalIgnoreCase))
                            result.Add(ViewerDyes.GetKey(piece, index));
                }
                catch (Exception ex)
                {
                    PluginLog.Debug($"[Viewer] The materials of '{piece.Name}' could not be read: {ex.Message}");
                }
            }
        }
        finally
        {
            _problems = problems;
        }

        return result;
    }

    /// <summary> All materials of what the look has on, with the places of their advanced dyes. </summary>
    internal IReadOnlyList<WornMaterial> GetWornMaterials()
    {
        var problems = _problems;
        _problems = [];
        var result = new List<WornMaterial>();
        try
        {
            foreach (var piece in _worn.Values.SelectMany(pieces => pieces))
            {
                try
                {
                    var source = CreateSource(piece, _ => false);
                    var materials = source.Model.Materials.Select((name, index) =>
                    {
                        var content = source.FindMaterial(name) is { } path ? _files.Read(path) : null;
                        // A missing one is not known to have none.
                        var canHaveDyes = content == null
                            ? !SkinMaterialNameRegex().IsMatch(GamePathUtil.Normalize(name))
                            : new MtrlFile(content).Table != null;
                        return new WornMaterial(ViewerDyes.GetKey(piece, index), piece.Gear, piece.Name, GearDyeFitter.GetName(name), content,
                            canHaveDyes);
                    }).ToArray();
                    result.AddRange(materials);
                }
                catch (Exception ex)
                {
                    PluginLog.Debug($"[Viewer] The materials of '{piece.Name}' could not be read: {ex.Message}");
                }
            }
        }
        finally
        {
            _problems = problems;
        }

        return [.. result.DistinctBy(material => material.Key)];
    }

    /// <summary>
    /// Everything that the look has on with advanced dyes, also what is hidden. Glamourer only puts them on where that is turned
    /// on in its settings, and not always on characters in windows.
    /// </summary>
    internal IReadOnlyList<DyedMaterial> GetDyedMaterials()
    {
        if (_dyedMaterials != null)
            return _dyedMaterials;

        // Missing files are problems of the look, which are shown for it anyway.
        var problems = _problems;
        _problems = [];
        var result = new Dictionary<string, DyedMaterial>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        try
        {
            if (_dyes.MaterialCount > 0)
            {
                foreach (var piece in _worn.Values.SelectMany(pieces => pieces))
                    TryAdd(piece.Name, () => CreateSource(piece, _ => false), (material, index) => _dyes.Write(material, piece, index));
                var rules = new OutfitRules(_files, _race, new Dictionary<HumanSlot, PrimaryId>());
                foreach (var model in _appearance.Models)
                    TryAdd(model.ModelPath, () => CreateSource(model, rules), (material, index) => _dyes.Write(material, model, index));
                PluginLog.Information($"[Viewer] {count} of {_dyes.MaterialCount} materials with advanced dyes were found.");
            }
        }
        finally
        {
            _problems = problems;
        }

        return _dyedMaterials = [.. result.Values];

        void TryAdd(string name, Func<Source> create, Func<MtrlFile, int, byte[]?> write)
        {
            try
            {
                var source = create();
                for (var index = 0; index < source.Model.Materials.Length; ++index)
                    if (source.FindMaterial(source.Model.Materials[index]) is { } path && _files.Read(path) is { } data
                        && write(new MtrlFile(data), index) is { } content)
                    {
                        ++count;
                        // Two rings can share a material. Only Glamourer can then give them different colors.
                        result.TryAdd(path, new DyedMaterial(path, content));
                    }
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Viewer] The advanced dyes of '{name}' could not be read: {ex.Message}");
            }
        }
    }
}
