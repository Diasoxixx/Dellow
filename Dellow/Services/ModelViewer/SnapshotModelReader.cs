using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Lumina.Data.Parsing;
using Penumbra.Collections.Cache;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.StainMapStructs;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Files;

namespace Dellow.Services.ModelViewer;

/// <summary> Something that a look wears. </summary>
/// <param name="Slot"> Where it is worn. Unknown for weapons that the look has files for, but does not hold. </param>
/// <param name="Variant"> The version of the item, which picks its materials, or null if it is unknown. </param>
/// <param name="ModelPath"> The path of the model in the game. </param>
/// <param name="IsModded"> Whether the snapshot has its own model for it. </param>
public sealed record ViewerPiece(string Name, GearModel Gear, EquipSlot Slot, Variant? Variant, string ModelPath, bool IsModded);

/// <summary>
/// Reads the pieces of the newest look of a snapshot the way the game would show them, with the files of the snapshot, its
/// mod settings and its dyes. Can be used from any thread, but only from one at a time.
/// </summary>
public sealed partial class SnapshotModelReader
{
    private static readonly EquipSlot[] Slots =
    [
        EquipSlot.Head, EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet, EquipSlot.Ears, EquipSlot.Neck,
        EquipSlot.Wrists, EquipSlot.RFinger, EquipSlot.LFinger, EquipSlot.MainHand, EquipSlot.OffHand
    ];

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly ViewerDyes _dyes;
    private readonly Dictionary<string, ViewerTexture?> _textures = new(StringComparer.OrdinalIgnoreCase);
    private List<string> _problems = [];

    private SnapshotModelReader(LookFiles files, IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        _files = files;
        _race = SnapshotRaceConverter.GetGenderRace(files.Look.Design);
        _dyes = new ViewerDyes(files);
        Pieces = FindPieces(worn);
    }

    public IReadOnlyList<ViewerPiece> Pieces { get; }

    public static async Task<SnapshotModelReader> OpenAsync(GameRaceData game, ISnapshotChangedItemService changedItemService,
        string snapshotPath)
    {
        var look = await SnapshotMixer.ReadLookAsync(snapshotPath).ConfigureAwait(false);
        var worn = GlamourerDesignUtil.TryEncodeDesignJson(look.Design, out var design)
            ? await changedItemService.GetWornItemsAsync(design).ConfigureAwait(false)
            : new Dictionary<EquipSlot, WornItem>();
        return new SnapshotModelReader(new LookFiles(game, look), worn);
    }

    private List<ViewerPiece> FindPieces(IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        var modded = _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys)
            .Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path: path, Gear: GearModel.Parse(path)))
            .Where(item => item.Gear != null)
            .ToLookup(item => item.Gear!.Value, item => item.Path);

        var result = new List<ViewerPiece>();
        foreach (var slot in Slots)
        {
            if (!worn.TryGetValue(slot, out var item))
                continue;

            var isWeapon = slot is EquipSlot.MainHand or EquipSlot.OffHand;
            var gear = new GearModel(item.Id, isWeapon ? EquipSlot.Unknown : slot, item.Body);
            var path = isWeapon
                ? GamePaths.Mdl.Weapon(item.Id, item.Body)
                : GamePaths.Mdl.Gear(item.Id, _files.FindGearRace(_race, item.Id, slot), slot);
            // Snapshots may lack the setting that says which race the model of a mod is for.
            if (!_files.IsModded(path))
                path = modded[gear].FirstOrDefault() ?? path;
            // The first set is what characters wear when they wear nothing.
            if ((item.Id.Id == 0 && !_files.IsModded(path)) || !_files.Exists(path))
                continue;

            result.Add(new ViewerPiece(gear.GetName(worn), gear, slot, item.Variant, path, _files.IsModded(path)));
        }

        foreach (var group in modded.Where(group => result.All(piece => piece.Gear != group.Key)))
            result.Add(new ViewerPiece(group.Key.GetName(worn), group.Key, group.Key.Slot, null, group.First(), true));
        return result;
    }

    public ViewerModel Read(ViewerPiece piece)
    {
        _problems = [];
        var model = new MdlFile(_files.Read(piece.ModelPath)
                                ?? throw new FileNotFoundException("The model is missing from the snapshot and the game."));
        if (model.LodCount == 0)
            throw new InvalidDataException("The model is empty.");

        var imc = FindImc(piece);
        var hiddenAttributes = FindHiddenAttributes(model, piece, imc);
        var materials = new Dictionary<int, ViewerMaterial>();
        var meshes = new List<ViewerMesh>();
        var hiddenPartCount = 0;
        foreach (var meshIndex in GetMeshIndices(model))
        {
            var mesh = model.Meshes[meshIndex];
            var indices = ReadIndices(model, meshIndex, hiddenAttributes, ref hiddenPartCount);
            if (indices.Length == 0 || mesh.VertexCount == 0)
                continue;

            if (!materials.TryGetValue(mesh.MaterialIndex, out var material))
                materials[mesh.MaterialIndex] = material = ReadMaterial(model, mesh.MaterialIndex, piece, imc?.MaterialId);
            var vertices = ReadVertices(model, meshIndex);
            if (indices.Any(index => index >= vertices.Length))
                throw new InvalidDataException("The model refers to points that it does not have.");

            TurnForward(vertices, indices);
            meshes.Add(new ViewerMesh(vertices, indices, material));
        }

        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        foreach (var mesh in meshes)
            foreach (var index in mesh.Indices)
            {
                minimum = Vector3.Min(minimum, mesh.Vertices[index].Position);
                maximum = Vector3.Max(maximum, mesh.Vertices[index].Position);
            }

        if (meshes.Count == 0)
            (minimum, maximum) = (Vector3.Zero, Vector3.Zero);
        _textures.Clear();
        return new ViewerModel(meshes, minimum, maximum, hiddenPartCount, _problems);
    }

    /// <summary> The visible meshes of the most detailed version. The others are for shadows, water and fog. </summary>
    private static IEnumerable<int> GetMeshIndices(MdlFile model)
    {
        var lod = model.Lods[0];
        var result = Enumerable.Range(lod.MeshIndex, lod.MeshCount);
        if (model.ExtraLods.Length > 0)
        {
            var extra = model.ExtraLods[0];
            result = result.Concat(Enumerable.Range(extra.GlassMeshIndex, extra.GlassMeshCount))
                .Concat(Enumerable.Range(extra.MaterialChangeMeshIndex, extra.MaterialChangeMeshCount))
                .Concat(Enumerable.Range(extra.CrestChangeMeshIndex, extra.CrestChangeMeshCount));
        }

        return result.Where(index => index < model.Meshes.Length).Distinct();
    }

    private static ViewerVertex[] ReadVertices(MdlFile model, int meshIndex)
    {
        var mesh = model.Meshes[meshIndex];
        var elements = model.VertexDeclarations[meshIndex].VertexElements;
        var position = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Position)
                       ?? throw new InvalidDataException("The model has a mesh without positions.");
        var normal = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Normal);
        var uvs = RacialModelDeformer.ReadUvs(model, mesh, elements, 0);
        var result = new ViewerVertex[mesh.VertexCount];
        for (var i = 0; i < result.Length; ++i)
        {
            var direction = Vector3.Zero;
            if (normal is { } element && RacialModelDeformer.TryReadDirection(
                    RacialModelDeformer.LocateElement(model, mesh, 0, element, i), element.Type, out var value))
                direction = value.AsVector3();
            result[i] = new ViewerVertex(
                RacialModelDeformer.ReadVector(RacialModelDeformer.LocateElement(model, mesh, 0, position, i), position.Type)
                    .AsVector3(), direction, uvs[i]);
        }

        return result;
    }

    private static ushort[] ReadIndices(MdlFile model, int meshIndex, uint hiddenAttributes, ref int hiddenPartCount)
    {
        var mesh = model.Meshes[meshIndex];
        var result = new List<ushort>((int)mesh.IndexCount);
        if (mesh.SubMeshCount == 0)
            AddRange(mesh.StartIndex, mesh.IndexCount);

        foreach (var part in model.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount))
        {
            if (part.IndexCount == 0)
                continue;

            if ((part.AttributeIndexMask & hiddenAttributes) != 0)
                ++hiddenPartCount;
            else
                AddRange(part.IndexOffset, part.IndexCount);
        }

        return result.ToArray();

        void AddRange(uint start, uint count)
        {
            // Incomplete triangles would shift all the ones after them.
            count -= count % 3;
            var data = model.RemainingData.AsSpan(checked((int)(model.IndexOffset[0] + start * sizeof(ushort))),
                checked((int)count * sizeof(ushort)));
            for (var i = 0; i < data.Length; i += sizeof(ushort))
                result.Add(BinaryPrimitives.ReadUInt16LittleEndian(data[i..]));
        }
    }

    /// <summary> Makes all triangles counterclockwise when seen from the side that the normals point to. </summary>
    private static void TurnForward(ViewerVertex[] vertices, ushort[] indices)
    {
        var balance = 0;
        for (var i = 0; i < indices.Length; i += 3)
        {
            var (a, b, c) = (vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]);
            var facing = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            balance += Math.Sign(Vector3.Dot(facing, a.Normal + b.Normal + c.Normal));
        }

        if (balance >= 0)
            return;

        for (var i = 0; i < indices.Length; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
    }

    /// <summary> The materials and parts of the version of the item that is worn. </summary>
    private ImcEntry? FindImc(ViewerPiece piece)
    {
        if (piece.Variant is not { } variant)
            return null;

        var identifier = piece.Gear.GetPartOwner().ToImc(variant);
        if (_files.Look.Manipulations.TryGetValue(identifier, out var changed))
            return changed;
        if (_files.Game.ReadFile(identifier.GamePathString()) is not { } data)
            return null;

        var entry = ImcFile.GetEntry(data, identifier.EquipSlot, variant, out var exists);
        return exists ? entry : null;
    }

    /// <summary> The attributes of the parts that the version of the item, or a mod, turns off. </summary>
    private uint FindHiddenAttributes(MdlFile model, ViewerPiece piece, ImcEntry? imc)
    {
        var result = 0u;
        var prefixes = PmpToggleBuilder.GetVariantPrefixes(piece.Gear.Slot);
        for (var i = 0; i < Math.Min(model.Attributes.Length, 32); ++i)
        {
            var attribute = model.Attributes[i];
            var isVariantPart = prefixes.Any(prefix => attribute.Length == prefix.Length + 1
                                                       && attribute.StartsWith(prefix, StringComparison.Ordinal));
            var part = attribute.Length == 0 ? -1 : attribute[^1] - 'a';
            if (isVariantPart && part is >= 0 and < ImcEntry.NumAttributes
                    ? imc is { } entry && (entry.AttributeMask & (1 << part)) == 0
                    : IsTurnedOff(attribute, piece))
                result |= 1u << i;
        }

        return result;
    }

    private bool IsTurnedOff(string attribute, ViewerPiece piece)
    {
        if (piece.Gear.IsWeapon)
            return false;

        var entries = new ShapeAttributeHashSet();
        foreach (var (identifier, entry) in _files.Look.Manipulations.Atr)
            if (identifier.Attribute.ToString() == attribute)
                entries.TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);
        return entries.CheckEntry(piece.Gear.Slot.ToHumanSlot(), piece.Gear.Id, _race) == false;
    }

    private ViewerMaterial ReadMaterial(MdlFile model, int index, ViewerPiece piece, byte? materialId)
    {
        var name = index < model.Materials.Length ? model.Materials[index] : string.Empty;
        try
        {
            var path = FindMaterial(name, piece, materialId)
                       ?? throw new FileNotFoundException("The material is missing.");
            return ReadMaterial(new MtrlFile(_files.Read(path) ?? throw new FileNotFoundException("The material is missing.")),
                index, piece);
        }
        catch (Exception ex)
        {
            // The shape is still worth showing.
            AddProblem(name, ex);
            return ViewerMaterial.Unknown;
        }
    }

    private string? FindMaterial(string name, ViewerPiece piece, byte? materialId)
    {
        name = GamePathUtil.Normalize(name);
        if (name.StartsWith("chara/", StringComparison.OrdinalIgnoreCase))
            return _files.Exists(name) ? name : null;
        if (SkinMaterialNameRegex().Match(name) is { Success: true } skin)
            return FindSkinMaterial(name, skin.Groups["suffix"].Value);

        var gear = piece.Gear;
        if (gear.IsWeapon)
        {
            // All machinists share one of the materials of their weapons.
            if (gear.Id.Id / 100 == 20 && name.EndsWith("_c.mtrl", StringComparison.OrdinalIgnoreCase))
                return GamePaths.Mtrl.Weapon(2001, 1, 1, "c");

            // The second weapon of some pairs uses the materials of the first one.
            var owner = gear.GetPartOwner();
            if (owner != gear)
                name = name.Replace($"mt_w{gear.Id.Id:D4}", $"mt_w{owner.Id.Id:D4}", StringComparison.OrdinalIgnoreCase);
            gear = owner;
        }

        var folder = gear.IsWeapon
            ? $"chara/weapon/w{gear.Id.Id:D4}/obj/body/b{gear.Body.Id:D4}/material/"
            : $"{(gear.Slot.IsAccessory() ? "chara/accessory/a" : "chara/equipment/e")}{gear.Id.Id:D4}/material/";
        if (materialId is { } id && $"{folder}v{id:D4}/{name}" is var path && _files.Exists(path))
            return path;

        // Without the version, or with one that has no such material, what the snapshot has is the best guess.
        return FindModded(modded => modded.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                                    && modded.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase))
               ?? (_files.Exists($"{folder}v0001/{name}") ? $"{folder}v0001/{name}" : null);
    }

    /// <summary> Skin that is part of gear is the one of the character, no matter which race the gear was made for. </summary>
    private string? FindSkinMaterial(string name, string suffix)
    {
        var races = new List<GenderRace> { _race };
        // Female Roegadyn share the skin of Highlanders.
        if (_race == GenderRace.RoegadynFemale)
            races.Add(GenderRace.HighlanderFemale);
        races.AddRange(_race.Dependencies());
        races.Add(GenderRace.MidlanderMale);

        // Some clans, such as Xaela, use the second body for their own skin.
        var clan = SnapshotRaceConverter.GetClan(_files.Look.Design).Clan;
        string[] bodies = clan == SubRace.Xaela ? ["0101", "0001"] : ["0001", "0101"];
        var paths = races.Distinct().Select(race => race.ToRaceCode())
            .SelectMany(race => bodies.Select(body
                => $"chara/human/c{race}/obj/body/b{body}/material/v0001/mt_c{race}b{body}_{suffix}.mtrl"))
            .ToArray();
        return paths.FirstOrDefault(_files.IsModded)
               ?? FindModded(path => SnapshotRaceConverter.SkinMaterialRegex().Match(path) is { Success: true } match
                                     && string.Equals(match.Groups["suffix"].Value, suffix, StringComparison.OrdinalIgnoreCase))
               ?? paths.FirstOrDefault(_files.Exists)
               // Mods for a body that is not in the snapshot still have the usual skin.
               ?? (suffix != "a" ? FindSkinMaterial(name, "a") : null);
    }

    private string? FindModded(Func<string, bool> isMatch)
        => _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys).FirstOrDefault(isMatch);

    private ViewerMaterial ReadMaterial(MtrlFile material, int index, ViewerPiece piece)
    {
        var surface = material.ShaderPackage.Name switch
        {
            "skin.shpk" => ViewerSurface.Skin,
            "hair.shpk" => ViewerSurface.Hair,
            _ => ViewerSurface.Gear
        };
        var flags = new Penumbra.GameData.Files.MaterialStructs.ShaderFlags(material.ShaderPackage.Flags);
        var indexMap = ReadTexture(material, ShpkFile.IndexSamplerId);
        return new ViewerMaterial(surface,
            flags.EnableTransparency || material.ShaderPackage.Name == "characterglass.shpk",
            flags.HideBackfaces,
            ReadTexture(material, ShpkFile.NormalSamplerId),
            indexMap,
            ReadTexture(material, ShpkFile.MaskSamplerId),
            ReadTexture(material, ShpkFile.DiffuseSamplerId),
            ReadTexture(material, ShpkFile.SpecularSamplerId),
            _dyes.GetRows(material, piece, index),
            indexMap != null,
            GetTint(surface));
    }

    private Vector3 GetTint(ViewerSurface surface)
    {
        if (surface == ViewerSurface.Gear)
            return Vector3.One;

        try
        {
            var isHair = surface == ViewerSurface.Hair;
            var (clan, female) = SnapshotRaceConverter.GetClan(_files.Look.Design);
            var number = SnapshotRaceConverter.ReadCustomize((Newtonsoft.Json.Linq.JObject)_files.Look.Design["Customize"]!,
                isHair ? CustomizeIndex.HairColor : CustomizeIndex.SkinColor);
            var colors = _files.Game.GetColors(clan, female, isHair);
            return number < colors.Length ? colors[number] : Vector3.One;
        }
        catch (Exception ex)
        {
            AddProblem("color of the character", ex);
            return Vector3.One;
        }
    }

    private ViewerTexture? ReadTexture(MtrlFile material, uint samplerId)
    {
        foreach (var sampler in material.ShaderPackage.Samplers)
        {
            if (sampler.SamplerId != samplerId || sampler.TextureIndex >= material.Textures.Length)
                continue;

            var texture = material.Textures[sampler.TextureIndex];
            GamePaths.Tex.HandleDx11Path(texture, out var path);
            path = GamePathUtil.Normalize(path);
            if (!_files.Exists(path))
                path = GamePathUtil.Normalize(texture.Path);
            if (_textures.TryGetValue(path, out var known))
                return known;

            try
            {
                return _textures[path] = ViewerTexture.Parse(_files.Read(path)
                                                             ?? throw new FileNotFoundException("The texture is missing."));
            }
            catch (Exception ex)
            {
                AddProblem(path, ex);
                return _textures[path] = null;
            }
        }

        return null;
    }

    private void AddProblem(string name, Exception exception)
    {
        _problems.Add($"{Path.GetFileName(name)}: {exception.Message}");
        PluginLog.Verbose($"[Viewer] Could not read '{name}': {exception}");
    }

    [GeneratedRegex(@"^mt_c\d{4}b\d{4}_(?<suffix>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinMaterialNameRegex();
}
