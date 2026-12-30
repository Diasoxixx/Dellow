using Dellow.Features.Pmp;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.ModelViewer;

/// <summary> A model of the body without gear, for the game. </summary>
/// <param name="GamePath"> The path that the game loads for the character without gear. </param>
internal sealed record BodyWithoutGear(EquipSlot Slot, string GamePath, byte[] Content);

public sealed partial class SnapshotModelReader
{
    private IReadOnlyList<BodyWithoutGear>? _bodies;

    /// <summary>
    /// Makes the body that the character has under its gear, for the parts where the snapshot does not have it. It is in the
    /// shape of the race, so the settings of the race have to say that it has its own models, see <see cref="AddBodySettings"/>.
    /// </summary>
    /// <param name="problem"> Why there is only the body of the game, or null. </param>
    internal IReadOnlyList<BodyWithoutGear> GetBodiesWithoutGear(out string? problem)
    {
        problem = null;
        if (_bodies != null)
            return _bodies;

        // Missing textures and the like are problems of the look, which are shown for it anyway.
        var problems = _problems;
        _problems = [];
        try
        {
            return _bodies = MakeBodies().ToArray();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] The body under the gear could not be made: {ex}");
            problem = "The modded body could not be made, so hidden gear shows the one of the game.";
            return [];
        }
        finally
        {
            _problems = problems;
        }
    }

    /// <summary> Whether the look or the game has the skin of a body. Without it, nothing would be visible there. </summary>
    /// <param name="isExcluded"> Whether a file of the look cannot be used, or null if all can. </param>
    internal bool HasSkinMaterials(BodyWithoutGear body, Func<string, bool>? isExcluded = null)
        => new MdlFile(body.Content).Materials.Select(GetSkinName)
            .All(kind => kind.Length == 0 || (FindBodyMaterial(kind) is { } path && isExcluded?.Invoke(path) != true));

    /// <summary>
    /// Puts a body where the game looks for it without any settings, which most races share. Body mods and other mods for bare
    /// parts change that model, so they still work together with this one.
    /// </summary>
    internal BodyWithoutGear Share(BodyWithoutGear body)
    {
        // The setting for a model of its own can be from a mod whose body was hidden by gear, so the look does not have the model.
        var race = Array.Find([_race, _race.Fallback()], candidate => candidate != GenderRace.MidlanderMale
            && _files.GetEqdp(new EqdpIdentifier(default, body.Slot, candidate)).Model
            && _files.HasContent(GamePaths.Mdl.Gear(default, candidate, body.Slot)));
        if (race == GenderRace.Unknown)
            race = GenderRace.MidlanderMale;
        var path = GamePaths.Mdl.Gear(default, race, body.Slot);
        if (race == _race || race.Split().Item1 != _race.Split().Item1 || _files.IsModded(path))
            return body;

        try
        {
            var model = new MdlFile(body.Content);
            new RacialModelDeformer(_deformers.Value, _race, race).Apply(model, SnapshotRaceConverter.GetDefaultBone(body.Slot));
            return body with { GamePath = path, Content = model.Write() };
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] The body stays only for its own race: {ex.Message}");
            return body;
        }
    }

    /// <summary> Makes the game use the bodies, or the ones that the snapshot has itself. </summary>
    /// <param name="isExcluded"> Whether a model of the look is not used, or null if all are. </param>
    internal void AddBodySettings(MetaDictionary settings, IEnumerable<BodyWithoutGear> bodies, Func<string, bool>? isExcluded = null)
    {
        var made = new HashSet<EquipSlot>();
        foreach (var body in bodies)
        {
            made.Add(body.Slot);
            if (body.GamePath == GamePaths.Mdl.Gear(default, _race, body.Slot))
                UseOwnModel(body.Slot, _race);
            // The look can say that a race has no model of its own, although it has one in the game.
            else
                foreach (var race in _race.Dependencies().Prepend(_race))
                    if (new EqdpIdentifier(default, body.Slot, race) is var identifier
                        && _files.Look.Manipulations.TryGetValue(identifier, out var entry) && !entry.Model)
                        Set(identifier, entry);
        }

        // Snapshots may lack the setting that says which race the body of a mod is for.
        foreach (var piece in Pieces)
            if (piece.IsModded && isExcluded?.Invoke(piece.ModelPath) != true && !piece.IsGlasses && SkinSlots.Contains(piece.Slot) && !made.Contains(piece.Slot)
                && piece.Gear == new GearModel(default, piece.Slot) && !_files.IsModded(FindGearModel(default, piece.Slot)))
                UseOwnModel(piece.Slot, GetGearRace(piece.ModelPath));

        // The extra bones of a modded body belong to the gear that has it.
        if (made.Contains(EquipSlot.Body) && _worn.TryGetValue(ViewerPart.Body, out var worn)
                                          && worn.FirstOrDefault(piece => piece.IsModded) is { } top
                                          && _files.Look.Manipulations.TryGetValue(
                                              new EstIdentifier(top.Gear.Id, EstType.Body, _race), out var skeleton))
            Set(new EstIdentifier(default, EstType.Body, _race), skeleton);
        return;

        void UseOwnModel(EquipSlot slot, GenderRace race)
        {
            var identifier = new EqdpIdentifier(default, slot, race);
            // Everyone can use the models of Midlander men, so there is no setting for them.
            if (race != GenderRace.MidlanderMale && identifier.Validate())
                Set(identifier, _files.GetEqdp(identifier) with { Model = true });
        }

        void Set(IMetaIdentifier identifier, object entry)
        {
            switch (identifier, entry)
            {
                case (EqdpIdentifier eqdp, EqdpEntryInternal value):
                    settings.Remove(eqdp);
                    settings.TryAdd(eqdp, value);
                    break;
                case (EstIdentifier est, EstEntry value):
                    settings.TryAdd(est, value);
                    break;
            }
        }
    }

    private IEnumerable<BodyWithoutGear> MakeBodies()
    {
        var nothing = new HashSet<ViewerPart>();
        var bodies = GetWholeBodies(_ => true);
        var pieces = SkinSlots.Select(slot => bodies.GetValueOrDefault(slot.ToHumanSlot())?.Piece ?? FindBodyWithoutGear(slot))
            .OfType<ViewerPiece>().ToList();
        var rules = new OutfitRules(_files, _race, pieces.ToDictionary(GetHumanSlot, piece => piece.Gear.Id));
        var skins = new Dictionary<HumanSlot, List<ViewerMesh>>();
        foreach (var piece in pieces.Where(piece => !piece.IsModded))
            if (ReadHiddenSkin(piece.Slot, nothing, rules) is { Count: > 0 } skin)
                skins[GetHumanSlot(piece)] = skin;
        // A mix can have the body of a race whose models this character never shows.
        var foreign = pieces.Where(piece => piece.IsModded && !bodies.ContainsKey(GetHumanSlot(piece))
                                                           && GetGearRace(piece.ModelPath) is var race && race != _race && race != _race.Fallback()
                                                           && race != GenderRace.MidlanderMale).Select(GetHumanSlot).ToHashSet();
        if (skins.Count == 0 && bodies.Count == 0 && foreign.Count == 0)
            yield break;

        var hiddenPartCount = 0;
        var parts = pieces.Select(piece => (Slot: GetHumanSlot(piece), Meshes: bodies.TryGetValue(GetHumanSlot(piece), out var body)
            ? ReadMeshes(body, CreateSource(body, rules), _ => false)
            : ReadMeshes(CreateSource(piece, attribute => rules.IsHidden(GetHumanSlot(piece), attribute)), _ => false,
                ref hiddenPartCount))).ToList();
        AddHiddenSkins(parts, skins);

        foreach (var piece in pieces)
        {
            var slot = GetHumanSlot(piece);
            var skin = bodies.ContainsKey(slot) || foreign.Contains(slot) ? parts.First(part => part.Slot == slot).Meshes : skins.GetValueOrDefault(slot);
            if (skin is not { Count: > 0 })
                continue;

            var meshes = parts.First(part => part.Slot == slot).Meshes
                .Select(mesh => (Model: _models.GetValueOrDefault((mesh.ModelPath, true)) ?? _models[(mesh.ModelPath, false)], mesh));
            var template = _models.GetValueOrDefault((skin[0].ModelPath, true)) ?? _models[(skin[0].ModelPath, false)];
            if (BodyModelWriter.Write(template, meshes) is { } content)
                yield return new BodyWithoutGear(piece.Slot, GamePaths.Mdl.Gear(default, _race, piece.Slot), content);
        }
    }
}
