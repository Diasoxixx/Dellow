using System.Collections.ObjectModel;
using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace Dellow.Services.ModelViewer;

public sealed partial class SnapshotModelReader
{
    /// <summary> Finds out for which body each piece of the outfit is made. </summary>
    internal LookBody ReadBody(BodyRecognizer recognizer)
    {
        var result = new Dictionary<EquipSlot, GearBody>();
        foreach (var slot in SkinSlots)
            if (_worn.GetValueOrDefault(GetPart(slot))?.FirstOrDefault(piece => piece.Slot == slot) is { } piece
                && TryRead(() => ReadBody(piece, recognizer)) is { } body)
                result[slot] = body;
        return new LookBody(result);
    }

    private GearBody ReadBody(ViewerPiece piece, BodyRecognizer recognizer)
    {
        var isFemale = _race.Split().Item1 == Gender.Female;
        var model = new MdlFile(_files.Read(piece.ModelPath) ?? throw new FileNotFoundException("The model is missing."));
        if (model.LodCount == 0 || FindSkinMaterialName(model) is not { } material)
            return new GearBody(piece.Slot, piece.Name, _race, isFemale, string.Empty, 0, new Dictionary<uint, Vector3>(), []);

        var gearRace = GetGearRace(piece.ModelPath);
        var target = GetBodyRace(_race);
        IReadOnlyList<BodyPart> parts = gearRace != target && recognizer.HasBodiesFor(gearRace)
            ? recognizer.Find(BodyPoints.Read(ReadShape(model, material)), gearRace)
            : [];
        var points = ReadBodyPoints(model, material, piece.Slot, gearRace, target, _deformers);
        parts = parts.Concat(recognizer.Find(points, target)).GroupBy(part => part.Slot)
            .Select(group => group.MinBy(part => part.Distance)!).ToArray();
        var kind = GetBodyKind(material);
        if (FindReshapedBodies(piece.ModelPath) is { } reshaped)
            parts = UseReshapedBodies(parts, reshaped, recognizer.Shapes.Where(shape => shape.Kind == kind && (shape.Race == target || shape.Race == gearRace)).ToArray());
        return new GearBody(piece.Slot, piece.Name, _race, isFemale, kind, points.Count,
            parts.Count == 0 ? points : new Dictionary<uint, Vector3>(), parts);
    }

    /// <summary> The bodies that Dellow has reshaped a model for, or null if it did not. </summary>
    private IReadOnlyList<BodyTarget>? FindReshapedBodies(string modelPath)
        => !_files.Look.Files.TryGetValue(modelPath, out var hash) ? null
            : _files.Look.NewFiles is NewFiles files ? files.FindBodies(hash)
            : ReshapedGear.Find(hash);

    /// <summary> The skin of reshaped gear still looks like the body that it had before, so what Dellow did counts more. </summary>
    /// <param name="shapes"> Those that the piece can have. A body mod can be gone, and then there is only the skin to go by. </param>
    private static IReadOnlyList<BodyPart> UseReshapedBodies(IReadOnlyList<BodyPart> found, IReadOnlyList<BodyTarget> reshaped,
        IReadOnlyList<KnownBody> shapes)
    {
        var known = reshaped.Select(target => shapes.FirstOrDefault(target.Matches)).OfType<KnownBody>()
            .Select(shape => new BodyPart(shape.Slot, [shape], 0f, 1f)).ToArray();
        return [.. known, .. found.Where(part => known.All(own => own.Slot != part.Slot))];
    }

    /// <summary> Reads a body mod to recognize it in gear. </summary>
    /// <returns> Null if there is no body in the model, or only a hidden one. </returns>
    internal static KnownBody? ReadBodyShape(MdlFile model, string name, string size, string family, EquipSlot slot, GenderRace race,
        Lazy<PbdFile> deformers)
    {
        if (model.LodCount == 0 || FindSkinMaterialName(model) is not { } material)
            return null;

        var target = GetBodyRace(race);
        var points = ReadBodyPoints(model, material, slot, race, target, deformers);
        return points.Count < BodyRecognizer.SmallestPointCount
            ? null
            : new KnownBody(name, size, family, GetBodyKind(material), slot, target, points);
    }

    /// <summary> Bodies are compared in the shape of the race that nearly all of them are made for. </summary>
    private static GenderRace GetBodyRace(GenderRace race)
        => race is GenderRace.LalafellMale or GenderRace.LalafellFemale ? race
            : race.Split().Item1 == Gender.Female ? GenderRace.MidlanderFemale
            : GenderRace.MidlanderMale;

    private static Dictionary<uint, Vector3> ReadBodyPoints(MdlFile model, string material, EquipSlot slot, GenderRace gearRace,
        GenderRace target, Lazy<PbdFile> deformers)
    {
        if (gearRace != target)
            new RacialModelDeformer(deformers.Value, gearRace, target).Apply(model, SnapshotRaceConverter.GetDefaultBone(slot));
        return BodyPoints.Read(ReadShape(model, material));
    }

    /// <summary> The pieces that are worn in a slot. </summary>
    internal IReadOnlyList<ViewerPiece> GetWorn(EquipSlot slot)
        => _worn.GetValueOrDefault(GetPart(slot)) ?? [];

    /// <summary> Reads a piece of gear to change it for another body. </summary>
    /// <param name="bodyRace"> The race that the bodies are for. </param>
    internal BodyGear ReadGear(ViewerPiece piece, GenderRace bodyRace)
    {
        var (model, toCharacter) = ReadOriginalModel(piece.ModelPath);
        var race = GetGearRace(piece.ModelPath);
        var toBody = race == bodyRace
            ? ReadOnlyDictionary<int, TransformMatrix[]>.Empty
            : new RacialModelDeformer(_deformers.Value, race, bodyRace).GetMatrices(model, SnapshotRaceConverter.GetDefaultBone(piece.Slot));
        return new BodyGear(model, toBody, toCharacter);
    }

    /// <summary> The meshes of the most detailed version of a model, with everything that can be turned off. </summary>
    internal static IReadOnlyList<GearMesh> ReadGearMeshes(MdlFile model)
        => GetMeshIndices(model).Where(index => model.Meshes[index].VertexCount > 0).Select(index =>
        {
            var hiddenPartCount = 0;
            var mesh = model.Meshes[index];
            var elements = model.VertexDeclarations[index].VertexElements;
            var kind = mesh.MaterialIndex < model.Materials.Length ? GetBodyKind(model.Materials[mesh.MaterialIndex]) : string.Empty;
            var uvs = RacialModelDeformer.ReadUvs(model, mesh, elements, 0);
            if (mesh.MaterialIndex < model.Materials.Length && SideTextures.IsSeparate(model.Materials[mesh.MaterialIndex]))
                uvs = Array.ConvertAll(uvs, SideTextures.GetOriginalUv);
            return new GearMesh(index, RacialModelDeformer.ReadPositions(model, index, 0).Positions, uvs, ReadIndices(model, index, 0, [], ref hiddenPartCount),
                kind.Length > 0 && !BodyKinds.IsAddition(kind) ? kind : null,
                Array.ConvertAll(RacialModelDeformer.ReadWeights(model, mesh, elements, 0), weights => weights.Count == 1 ? weights[0].Bone : null));
        }).ToArray();
}
