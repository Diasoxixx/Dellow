using Dellow.Services.Bodies;
using Dellow.Services.RaceConversion;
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

        var points = ReadBodyPoints(model, material, piece.Slot, GetGearRace(piece.ModelPath), _race, _deformers);
        var parts = recognizer.Find(points, isFemale);
        return new GearBody(piece.Slot, piece.Name, _race, isFemale, GetBodyKind(material), points.Count,
            parts.Count == 0 ? points : new Dictionary<uint, Vector3>(), parts);
    }

    /// <summary> Reads a body mod to recognize it in gear. </summary>
    /// <returns> Null if there is no body in the model, or only a hidden one. </returns>
    internal static KnownBody? ReadBodyShape(MdlFile model, string name, string size, string family, EquipSlot slot, GenderRace race,
        Lazy<PbdFile> deformers)
    {
        if (model.LodCount == 0 || FindSkinMaterialName(model) is not { } material)
            return null;

        var points = ReadBodyPoints(model, material, slot, race, race, deformers);
        return points.Count < BodyRecognizer.SmallestPointCount
            ? null
            : new KnownBody(name, size, family, GetBodyKind(material), slot, race.Split().Item1 == Gender.Female, points);
    }

    /// <summary> Bodies are compared in the shape of the race that nearly all of them are made for. </summary>
    private static Dictionary<uint, Vector3> ReadBodyPoints(MdlFile model, string material, EquipSlot slot, GenderRace gearRace,
        GenderRace race, Lazy<PbdFile> deformers)
    {
        var target = race is GenderRace.LalafellMale or GenderRace.LalafellFemale ? GenderRace.LalafellMale
            : race.Split().Item1 == Gender.Female ? GenderRace.MidlanderFemale
            : GenderRace.MidlanderMale;
        if (gearRace != target)
            new RacialModelDeformer(deformers.Value, gearRace, target).Apply(model, SnapshotRaceConverter.GetDefaultBone(slot));
        return BodyPoints.Read(ReadShape(model, material));
    }
}
