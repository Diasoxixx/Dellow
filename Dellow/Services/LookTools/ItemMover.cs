using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.Models;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Files;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.LookTools;

/// <summary> An item of the game, with the model that it shows. </summary>
public sealed record MovableItem(uint ItemId, EquipSlot Slot, PrimaryId Model, Variant Variant, string Name);

/// <summary> What a modded piece needs to be on another item. Only has what belongs to that item. </summary>
/// <param name="Files"> Game paths and the hashes of their files, which are in the look or in <paramref name="NewFiles"/>. </param>
/// <param name="Notes"> What the user has to know. </param>
/// <param name="Materials"> The new number of each material that the model still has. Advanced dyes are saved with these. </param>
/// <param name="Dyed"> The materials that are dyed in the look, with their colors, for a mod without the look. </param>
internal sealed record MovedPiece(Dictionary<string, string> Files, Dictionary<string, string> Swaps, MetaDictionary Manipulations,
    NewFiles NewFiles, IReadOnlyList<string> Notes, IReadOnlyDictionary<int, int> Materials,
    IReadOnlyDictionary<string, byte[]> Dyed);

/// <summary>
/// Puts a modded piece of gear or an accessory of a look onto another item, also one of another slot. The files get the paths
/// of the other item, so that the mod of the piece and another mod for its original item can be used at the same time.
/// </summary>
internal sealed partial class ItemMover
{
    private const string GmpPath = "chara/xls/equipmentparameter/gimmickparameter.gmp";

    public static readonly IReadOnlyList<EquipSlot> Slots =
    [
        EquipSlot.Head, EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet, EquipSlot.Ears, EquipSlot.Neck,
        EquipSlot.Wrists, EquipSlot.RFinger, EquipSlot.LFinger
    ];

    /// <summary> The slots whose models have a part of the body in them, which is not there without them. </summary>
    private static readonly EquipSlot[] SkinSlots = [EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet];

    private const string SkinShader = "skin.shpk";
    private const string BodyHairShader = "hair.shpk";
    private const string HeelsAttribute = "heels_offset";
    // How much of a part of the body can be missing in the skin of a piece. The game has to fill that.
    private const float LargestHole = 0.1f;

    private readonly GameRaceData _game;
    private readonly LookFiles _look;
    private readonly MovableItem _source;
    private readonly MovableItem _target;
    private readonly string _sourceFolder;
    private readonly string _targetFolder;

    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _swaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly MetaDictionary _manipulations = new();
    private readonly NewFiles _newFiles;
    private readonly HashSet<string> _notes = [];
    // Where each moved texture went.
    private readonly Dictionary<string, string> _textures = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasModdedFiles;
    // Only needed to add the body, and then the look has to say which race it is.
    private GenderRace Race => _raceOfLook ??= SnapshotRaceConverter.GetGenderRace(_look.Look.Design);
    private GenderRace? _raceOfLook;
    private byte _materialVersion;
    private readonly byte[]? _skin;
    private readonly bool _isCovered;
    // What the materials of the piece are called now, without the ones that nothing shows anymore.
    private readonly Dictionary<string, string> _newNames = [];
    private readonly Dictionary<int, int> _materials = [];
    private readonly Dictionary<string, byte[]> _dyed = new(StringComparer.OrdinalIgnoreCase);

    private ItemMover(GameRaceData game, Look look, MovableItem source, MovableItem target, NewFiles newFiles, byte[]? skin, bool isCovered)
    {
        (_game, _source, _target, _newFiles, _skin, _isCovered) = (game, source, target, newFiles, skin, isCovered);
        _look = new LookFiles(game, look with { NewFiles = newFiles });
        _sourceFolder = GetFolder(source);
        _targetFolder = GetFolder(target);
    }

    /// <summary> Whether a mod of the look changes files or settings of a model. </summary>
    public static bool IsModded(Look look, MovableItem item)
    {
        if (!Slots.Contains(item.Slot) || item.Model.Id == 0)
            return false;

        var folder = GetFolder(item);
        var suffix = item.Slot.ToSuffix();
        var tag = $"{(item.Slot.IsAccessory() ? 'a' : 'e')}{item.Model.Id:D4}_{suffix}";
        return look.Files.Keys.Concat(look.Swaps.Keys).Any(path => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            // Textures do not always name their slot, and then they can belong to any of them.
            && (path.Contains(tag, StringComparison.OrdinalIgnoreCase) || !SlotTagRegex().IsMatch(path)));
    }

    /// <summary> Whether the new item draws a part of the body that the piece does not have, so that it has to be added. </summary>
    public static bool NeedsSkin(MovableItem source, MovableItem target)
        => source.Slot != target.Slot && SkinSlots.Contains(target.Slot);

    /// <param name="newFiles"> Gets the changed files. </param>
    /// <param name="skin">
    /// The body of the character without gear for the slot of the target, if <see cref="NeedsSkin"/>. Without one, the model of
    /// the look or the game is used.
    /// </param>
    /// <param name="isCovered"> Whether the look wears something in the new slot, so that it does not show which skin is there. </param>
    /// <exception cref="InvalidOperationException"> The piece cannot be moved there. </exception>
    public static MovedPiece Move(GameRaceData game, Look look, MovableItem source, MovableItem target, NewFiles? newFiles = null,
        byte[]? skin = null, bool isCovered = true)
    {
        if (!Slots.Contains(source.Slot) || !Slots.Contains(target.Slot))
            throw new InvalidOperationException("Only gear and accessories can be moved, not weapons.");
        if (source.Model.Id == 0 || target.Model.Id == 0)
            throw new InvalidOperationException("One of the two items has nothing to show.");
        // Gear and accessories number their models on their own.
        if (source.Model == target.Model && source.Slot == target.Slot)
            throw new InvalidOperationException($"'{target.Name}' uses the same model as '{source.Name}', so nothing would change.");

        var mover = new ItemMover(game, look, source, target, newFiles ?? new NewFiles(), skin, isCovered);
        mover.Run();
        if (!mover._hasModdedFiles)
            throw new InvalidOperationException($"No mod of this look changes the files of '{source.Name}', so there is nothing to move.");

        return new MovedPiece(mover._files, mover._swaps, mover._manipulations, mover._newFiles, [.. mover._notes],
            mover._materials, mover._dyed);
    }

    /// <summary>
    /// The look with the piece on the other item. The character wears that item instead, with the dyes of the piece, and
    /// nothing in its old slot.
    /// </summary>
    public static Look Wear(Look look, MovableItem source, MovableItem target, MovedPiece moved)
    {
        var design = MoveDesign(look.Design, source.Slot, target, moved.Materials);

        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, hash) in moved.Files)
        {
            swaps.Remove(path);
            files[path] = hash;
        }

        foreach (var (path, swap) in moved.Swaps)
        {
            files.Remove(path);
            swaps[path] = swap;
        }

        // The settings of the piece replace whatever the look had for the other item in this slot.
        var old = new MetaDictionary();
        old.UnionWith(look.Manipulations);
        foreach (var identifier in old.Est.Keys.Where(key => key.SetId == target.Model
                     && key.Slot == (target.Slot == EquipSlot.Head ? EstType.Head : EstType.Body)
                     && target.Slot is EquipSlot.Head or EquipSlot.Body).ToArray())
            old.Remove(identifier);
        if (target.Slot == EquipSlot.Head)
            old.Remove(new GmpIdentifier(target.Model));
        var manipulations = new MetaDictionary();
        manipulations.UnionWith(moved.Manipulations);
        manipulations.UnionWith(old);

        return look with
        {
            Design = design,
            Files = files,
            Swaps = swaps,
            Manipulations = manipulations,
            NewFiles = moved.NewFiles
        };
    }

    /// <summary> Writes a mod for Penumbra that only has the moved piece. </summary>
    public static void WriteMod(string outputPath, Look look, MovedPiece moved)
    {
        var plan = new PmpExportPlan(new Dictionary<string, string>(),
            moved.Swaps.Where(swap => !moved.Dyed.ContainsKey(swap.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase), moved.Manipulations, look.Paths.FilesDirectory);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            // The other item is not dyed, and some cannot be, so the mod itself has the colors.
            foreach (var ((gamePath, content), index) in moved.Dyed.Select((file, index) => (file, index)))
            {
                var path = Path.Combine(temporaryDirectory, $"dyed{index}.mtrl");
                File.WriteAllBytes(path, content);
                plan.OtherFiles[gamePath] = path;
            }

            foreach (var (gamePath, hash) in moved.Files.Where(file => !moved.Dyed.ContainsKey(file.Key)))
                if (moved.NewFiles.TryGetValue(hash, out var content))
                {
                    var path = Path.Combine(temporaryDirectory, hash);
                    File.WriteAllBytes(path, content);
                    plan.OtherFiles[gamePath] = path;
                }
                else
                {
                    plan.OtherFiles[gamePath] = look.FindFile(hash)
                                                ?? throw new FileNotFoundException($"A file of the piece is missing: {Path.GetFileName(gamePath)}");
                }

            using (var archive = new ZipWriter(temporaryPath))
            {
                plan.Write(archive, ModMetadataBuilder.BuildSnapshotMetadata(Path.GetFileNameWithoutExtension(outputPath)),
                    new PmpDefaultMod
                    {
                        // Without these, the game does not know that the other item has these models and materials.
                        Manipulations = PenumbraMetaCodec.ConvertToJObjects(moved.Manipulations),
                        FileSwaps = plan.Swaps
                    });
                archive.Complete();
            }

            AtomicFileUtil.Complete(temporaryPath, outputPath);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
            try
            {
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, true);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Item mover] Could not delete the temporary folder '{temporaryDirectory}': {ex.Message}");
            }
        }
    }

    private void Run()
    {
        var entry = ReadImc(_source, _source.Variant)
                    ?? throw new InvalidOperationException($"The game has no settings for '{_source.Name}'.");
        _materialVersion = entry.MaterialId;
        MoveModels(entry);
        MoveEffect(entry);
        MoveSettings(entry);
        ShowAccessories();
        // Without a mod of the piece, this fails anyway.
        if (NeedsSkin(_source, _target) && _hasModdedFiles)
            AddSkin(entry);
        // Without a race, nothing says which of the models is worn.
        if (_hasModdedFiles && _look.Look.Design["Customize"]?["Race"] != null)
            MoveDyes();
    }

    /// <summary> Finds the materials of the worn model again, and gives them the colors that they have in the look. </summary>
    private void MoveDyes()
    {
        var ownRace = GetOwnRace();
        if (_look.Read(GamePaths.Mdl.Gear(_source.Model, ownRace, _source.Slot)) is not { } data)
            return;

        var path = GamePaths.Mdl.Gear(_target.Model, Race, _target.Slot);
        if (!_files.ContainsKey(path))
            path = GamePaths.Mdl.Gear(_target.Model, ownRace, _target.Slot);
        if (ReadMoved(path) is not { } moved)
            return;

        var names = new MdlFile(moved).Materials;
        var dyes = new ViewerDyes(_look);
        foreach (var (index, name) in new MdlFile(data).Materials.Index())
        {
            if (!_newNames.TryGetValue(name, out var newName) || Array.IndexOf(names, newName) is not (>= 0 and var number))
                continue;

            _materials[index] = number;
            var normalized = GamePathUtil.Normalize(newName);
            var material = SnapshotMixer.IsFullPath(normalized) ? normalized : $"{_targetFolder}material/v{_materialVersion:D4}/{normalized}";
            if (ReadMoved(material) is { } content && dyes.WriteAll(new MtrlFile(content), _source.Slot, index) is { } dyed)
                _dyed[material] = dyed;
        }
    }

    private byte[]? ReadMoved(string path)
        => _files.TryGetValue(path, out var hash) ? _newFiles.GetValueOrDefault(hash) ?? _look.Look.ReadFile(hash)
            : _swaps.TryGetValue(path, out var swap) ? _game.ReadFile(swap)
            : null;

    /// <summary> The race whose model of the piece the character wears. </summary>
    private GenderRace GetOwnRace()
        => new[] { Race, Race.Fallback() }.FirstOrDefault(race => race == GenderRace.MidlanderMale
                || _look.IsModded(GamePaths.Mdl.Gear(_source.Model, race, _source.Slot))
                || ReadEqdp(_source.Model, race)?.Model == true,
            GenderRace.MidlanderMale);

    private void MoveModels(ImcEntry entry)
    {
        var count = 0;
        foreach (var race in Enum.GetValues<GenderRace>())
        {
            if (race == GenderRace.Unknown)
                continue;

            var path = GamePaths.Mdl.Gear(_source.Model, race, _source.Slot);
            var usesGameModel = _game.FileExists(path)
                                && (race == GenderRace.MidlanderMale || ReadEqdp(_source.Model, race)?.Model == true);
            if (!_look.IsModded(path) && !usesGameModel)
                continue;

            var target = GamePaths.Mdl.Gear(_target.Model, race, _target.Slot);
            var data = _look.Read(path);
            if (data == null)
            {
                _notes.Add("A model of the piece is missing in this look.");
                continue;
            }

            if (IsMissing(path))
                _notes.Add("A model of the piece is missing in this look, so the one of the game is there instead.");
            Change(path, target, PrepareModel(new MdlFile(data), race, entry.MaterialId).Write());
            ++count;
        }

        if (count == 0)
            throw new InvalidOperationException($"No model of '{_source.Name}' was found.");
    }

    /// <summary> Changes a model of the piece for its new item. </summary>
    private MdlFile PrepareModel(MdlFile model, GenderRace race, byte version)
    {
        if (_source.Slot != _target.Slot)
        {
            // The old slot is empty then, so the body is there anyway, and a second one would come through other gear.
            if (SkinSlots.Contains(_source.Slot) || _target.Slot.IsAccessory() && !_source.Slot.IsAccessory())
                RemoveSkin(model, race);
            MoveExtraBones(model, race);
            RenameParts(model);
        }

        model.Materials = Array.ConvertAll(model.Materials, name => _newNames[name] = MoveMaterial(name, _source, version));
        return model;
    }

    /// <summary> The options of a mod that show and hide parts are named after the slot. </summary>
    private void RenameParts(MdlFile model)
    {
        var prefixes = PmpToggleBuilder.GetVariantPrefixes(_source.Slot);
        var prefix = PmpToggleBuilder.GetVariantPrefixes(_target.Slot)[0];
        model.Attributes = Array.ConvertAll(model.Attributes, attribute => prefixes.FirstOrDefault(old
            => attribute.Length == old.Length + 1 && attribute.StartsWith(old, StringComparison.Ordinal)) is { } found
            ? prefix + attribute[found.Length..]
            : attribute);
    }

    /// <summary>
    /// Takes out the meshes of the body. The game loads every material that a model names, and shows nothing of the model if
    /// one is missing. Accessories do not find the skin, so it must not even be named anymore.
    /// </summary>
    private void RemoveSkin(MdlFile model, GenderRace race)
    {
        var drawn = Enumerable.Range(0, model.Meshes.Length).Where(mesh => model.Meshes[mesh].IndexCount > 0).ToArray();
        var kept = drawn.Where(mesh => !IsSkin(model.Materials[model.Meshes[mesh].MaterialIndex], race)).ToArray();
        // Some pieces are only drawn onto the skin, and nothing of them would be left.
        MeshRemover.Keep(model, kept.Length == 0 ? drawn : kept);
    }

    /// <summary> The game takes the skin of the race that is shown, also when a model names the one of another race. </summary>
    private string FindBodyMaterial(string name, GenderRace race)
    {
        var files = _look.Look.Files.Keys.Where(SnapshotMixer.IsSharedBodyMaterial).ToArray();
        return files.FirstOrDefault(file => file.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase))
               // After the race and the number of the body.
               ?? files.FirstOrDefault(file => file.EndsWith(name[13..], StringComparison.OrdinalIgnoreCase)
                                               && Path.GetFileName(file).Length == name.Length)
               ?? $"chara/human/c{race.ToRaceCode()}/obj/body/b{name.Substring(9, 4)}/material/v0001/{name}";
    }

    private bool IsSkin(string material, GenderRace race)
    {
        var name = GamePathUtil.Normalize(material);
        if (!OutfitFiles.SkinMaterialNameRegex().IsMatch(name))
            return false;

        var path = FindBodyMaterial(name, race);
        // Body mods bring materials that other mods do not have. Those are nearly always skin.
        if (_look.Read(path) is not { } data)
            return true;

        // Body hair belongs to the body as much as its skin does.
        var shader = new MtrlFile(data).ShaderPackage.Name;
        return shader.Equals(SkinShader, StringComparison.OrdinalIgnoreCase)
               || shader.Equals(BodyHairShader, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Only head and body gear can bring bones of their own, each in another place. Without them, their parts move with the
    /// bones that they hang on.
    /// </summary>
    private void MoveExtraBones(MdlFile model, GenderRace race)
    {
        if (_source.Slot is not (EquipSlot.Head or EquipSlot.Body))
            return;

        var identifier = new EstIdentifier(_source.Model, _source.Slot == EquipSlot.Head ? EstType.Head : EstType.Body, race);
        var skeleton = _look.Look.Manipulations.TryGetValue(identifier, out var modded) ? modded : _game.GetEst(identifier);
        var letter = _source.Slot == EquipSlot.Head ? 'm' : 't';
        var folder = _source.Slot == EquipSlot.Head ? "met" : "top";
        if (skeleton.Value == 0
            || _look.Read($"chara/human/c{race.ToRaceCode()}/skeleton/{folder}/{letter}{skeleton.Value:D4}/"
                          + $"skl_c{race.ToRaceCode()}{letter}{skeleton.Value:D4}.sklb") is not { } data
            || _look.Read(GamePaths.Sklb.Customization(race, "base", new PrimaryId(1))) is not { } baseData)
            return;

        var (extra, body) = (SkeletonFile.Read(data), SkeletonFile.Read(baseData));
        for (var i = 0; i < model.Bones.Length; ++i)
            if (!body.Has(model.Bones[i]) && extra.GetParents(model.Bones[i]).FirstOrDefault(body.Has) is { } parent)
            {
                model.Bones[i] = parent;
                _notes.Add("Cloth or hair that moves on its own does not move in this slot.");
            }
    }

    /// <summary> Gives the race of the character the piece together with the part of the body that the new item draws. </summary>
    private void AddSkin(ImcEntry entry)
    {
        var ownRace = GetOwnRace();
        var piecePath = GamePaths.Mdl.Gear(_source.Model, ownRace, _source.Slot);
        if (_look.Read(piecePath) is not { } pieceData)
        {
            _notes.Add("The body of this part could not be added, so it is missing below the piece.");
            return;
        }

        var piece = new MdlFile(pieceData);
        Reshape(piece, ownRace, _source.Slot);
        piece = PrepareModel(piece, Race, entry.MaterialId);

        var body = _skin == null ? ReadSkin() : new MdlFile(_skin);
        if (body == null)
        {
            _notes.Add("The body of this part could not be added, so it is missing below the piece.");
            return;
        }

        if (body.Materials.All(IsGameSkin))
        {
            var whole = new MdlFile(pieceData);
            Reshape(whole, ownRace, _source.Slot);
            body = TakeSkin(body, whole) ?? body;
        }

        // Without gear in the new slot, the look shows the skin of the game there already.
        if (body.Materials.Any(IsGameSkin) && _look.Look.Files.Keys.Any(SnapshotMixer.IsSharedBodyMaterial)
                                           && _isCovered)
            _notes.Add("No modded body was found for all of this part, so it shows skin of the game.");
        var naked = new MovableItem(0, _target.Slot, default, new Variant(1), "Body");
        body.Materials = Array.ConvertAll(body.Materials, name => IsSkin(name, Race) ? name : MoveMaterial(name, naked, 1));
        var content = BodyModelWriter.Write(body, new[] { body, piece }.Select(model => (model,
            (Func<int, bool[]>)(mesh => Enumerable.Repeat(true, model.Meshes[mesh].VertexCount).ToArray()))));
        if (content == null)
        {
            _notes.Add("The body of this part could not be added, so it is missing below the piece.");
            return;
        }

        // The height of heels is a setting of the model that no part of it has to use, so it is not taken over with the parts.
        var merged = new MdlFile(content);
        var heels = piece.Attributes.Where(attribute => attribute.StartsWith(HeelsAttribute, StringComparison.Ordinal))
            .Except(merged.Attributes).ToArray();
        if (heels.Length > 0)
        {
            merged.Attributes = [.. merged.Attributes, .. heels];
            content = merged.Write();
        }

        if (piece.Shapes.Length > 0)
            _notes.Add("Options of the piece that change its shape do not work in this slot.");

        _files[GamePaths.Mdl.Gear(_target.Model, Race, _target.Slot)] = _newFiles.Add(content, _look.Look.Files.GetValueOrDefault(piecePath));
        _swaps.Remove(GamePaths.Mdl.Gear(_target.Model, Race, _target.Slot));
        var own = new EqdpIdentifier(_target.Model, _target.Slot, Race);
        if (Race != GenderRace.MidlanderMale && own.Validate())
        {
            _manipulations.Remove(own);
            _manipulations.TryAdd(own, new EqdpEntryInternal(true, true));
        }

        _notes.Add($"The model has your body in it, so it is made for your character's race. Small gaps are possible.");
    }

    /// <summary>
    /// Uses the skin in the piece itself instead of the one of the game, such as the legs in a dress. Only if it has all of that
    /// part, since two kinds of skin have a seam between them.
    /// </summary>
    /// <param name="body"> The body of the game. </param>
    /// <param name="piece"> The piece with its skin, in the shape of the character. </param>
    /// <returns> The body with the skin of the piece, or null if that has too little of it. </returns>
    private MdlFile? TakeSkin(MdlFile body, MdlFile piece)
    {
        var bodySkin = ReadSkins(body);
        var area = BodyCover.GetArea(bodySkin);
        var bodyCover = new BodyCover(bodySkin);
        var taken = ReadSkins(piece).Select(bodyCover.Take).OfType<ViewerMesh>().ToList();
        if (taken.Count == 0 || area <= 0f)
            return null;

        var skinCover = new BodyCover(taken);
        var rest = bodySkin.Select(skinCover.Fill).OfType<ViewerMesh>().ToList();
        if (BodyCover.GetArea(rest) > area * LargestHole)
            return null;

        return BodyModelWriter.Write(body, taken.Select(mesh => (piece, mesh)).Concat(rest.Select(mesh => (body, mesh)))) is { } content
            ? new MdlFile(content)
            : null;

        List<ViewerMesh> ReadSkins(MdlFile model)
            => model.Materials.Distinct().Where(name => IsSkin(name, Race))
                .SelectMany(name => SnapshotModelReader.ReadShape(model, name)).ToList();
    }

    private static bool IsGameSkin(string material)
        => SnapshotMixer.VanillaBodyFileRegex().IsMatch($"/{GamePathUtil.Normalize(material)}");

    /// <summary> The body without gear as the look or the game has it, in the shape of the character. </summary>
    private MdlFile? ReadSkin()
    {
        foreach (var race in new[] { Race, Race.Fallback(), GenderRace.MidlanderMale })
        {
            if (_look.Read(GamePaths.Mdl.Gear(default, race, _target.Slot)) is not { } data)
                continue;

            var model = new MdlFile(data);
            Reshape(model, race, _target.Slot);
            return model;
        }

        return null;
    }

    private void Reshape(MdlFile model, GenderRace from, EquipSlot slot)
    {
        if (from != Race)
            new RacialModelDeformer(_look.ReadDeformers(), from, Race).Apply(model, SnapshotRaceConverter.GetDefaultBone(slot));
    }

    /// <returns> The name that the moved model has for the material. </returns>
    private string MoveMaterial(string name, MovableItem item, byte version)
    {
        var sourceFolder = GetFolder(item);
        var normalized = GamePathUtil.Normalize(name);
        if (SnapshotMixer.IsFullPath(normalized))
        {
            if (!normalized.StartsWith(sourceFolder, StringComparison.OrdinalIgnoreCase))
            {
                if (_look.IsModded(normalized))
                    CopyMaterial(normalized, normalized);
                return name;
            }

            var moved = _targetFolder + Rename(normalized[sourceFolder.Length..]);
            CopyMaterial(normalized, moved);
            return moved;
        }

        var newName = Rename(name);
        if (OutfitFiles.SkinMaterialNameRegex().IsMatch(normalized))
        {
            // Gear uses the material of the character, but accessories look for all of theirs in their own folder.
            if (!item.Slot.IsAccessory() && !_target.Slot.IsAccessory())
                return name;

            if (!_target.Slot.IsAccessory())
                newName = $"/mt_{normalized[3..8]}{GetLetter(_target)}{_target.Model.Id:D4}_{_target.Slot.ToSuffix()}{normalized[13..]}";
            if (!item.Slot.IsAccessory())
            {
                var race = Names.GenderRaceFromCode(normalized[4..8]);
                CopyMaterial(FindBodyMaterial(normalized, race),
                    $"{_targetFolder}material/v{_materialVersion:D4}/{GamePathUtil.Normalize(newName)}");
                return newName;
            }
        }

        var path = $"{sourceFolder}material/v{version:D4}/{normalized}";
        // Some mods only have the material for another version of the item than the one that the game asks for.
        if (!_look.Exists(path))
            path = _look.Look.Files.Keys.Concat(_look.Look.Swaps.Keys).FirstOrDefault(file
                       => file.StartsWith($"{sourceFolder}material/", StringComparison.OrdinalIgnoreCase)
                          && file.EndsWith($"/{normalized}", StringComparison.OrdinalIgnoreCase))
                   ?? path;
        CopyMaterial(path, $"{_targetFolder}material/v{_materialVersion:D4}/{GamePathUtil.Normalize(newName)}");
        return newName;
    }

    private void CopyMaterial(string path, string target)
    {
        if (_files.ContainsKey(target) || _swaps.ContainsKey(target))
            return;

        if (_look.Read(path) is not { } data)
        {
            _notes.Add($"A material of the piece is missing: {Path.GetFileName(path)}");
            return;
        }

        if (IsMissing(path))
            _notes.Add($"A material of the piece is missing in this look, so the one of the game is there instead: {Path.GetFileName(path)}");
        var material = new MtrlFile(data);
        var isChanged = false;
        for (var i = 0; i < material.Textures.Length; ++i)
        {
            GamePaths.Tex.HandleDx11Path(material.Textures[i], out var texture);
            if (!_look.Exists(texture))
                texture = material.Textures[i].Path;
            // Textures of the game, and ones that have paths of their own, can stay where they are.
            if (!_look.IsModded(texture))
                continue;

            // With the name of a file that is not there, the game would show nothing of the piece.
            if (IsMissing(texture))
            {
                _notes.Add($"A texture of the piece is missing in this look: {Path.GetFileName(texture)}");
                continue;
            }

            if (!texture.StartsWith(_sourceFolder, StringComparison.OrdinalIgnoreCase))
            {
                Keep(texture, texture);
                continue;
            }

            material.Textures[i].Path = MoveTexture(texture);
            material.Textures[i].DX11 = false;
            isChanged = true;
        }

        if (isChanged)
            Change(path, target, material.Write());
        else
            Keep(path, target);
    }

    private string MoveTexture(string path)
    {
        if (_textures.TryGetValue(path, out var known))
            return known;

        var folder = $"{_targetFolder}texture/";
        var name = Rename(Path.GetFileName(path));
        var target = folder + name;
        // Textures of different folders can have the same name.
        for (var i = 2; _textures.Values.Contains(target, StringComparer.OrdinalIgnoreCase); ++i)
            target = $"{folder}{i}_{name}";

        Keep(path, target);
        return _textures[path] = target;
    }

    private void MoveEffect(ImcEntry entry)
    {
        if (entry.VfxId == 0)
            return;

        var file = $"vfx/eff/v{GetLetter(_source)}{entry.VfxId:D4}.avfx";
        if (_look.Read(_sourceFolder + file) is not { } data)
            return;

        var target = $"{_targetFolder}vfx/eff/v{GetLetter(_target)}{entry.VfxId:D4}.avfx";
        // Effects name their textures and sounds themselves. With the old names, the mod would still change the old item.
        var effectFolder = $"{_sourceFolder}vfx/";
        var used = PmpFileDependencyGraph.FindNamedFiles(data).Where(_look.IsModded).ToArray();
        var changed = data;
        foreach (var path in used)
        {
            var moved = _targetFolder + path[Math.Min(_sourceFolder.Length, path.Length)..].ToLowerInvariant();
            if (path.StartsWith(effectFolder, StringComparison.OrdinalIgnoreCase) && !IsMissing(path)
                                                                                  && ReplaceName(changed, path, moved) is { } renamed)
            {
                changed = renamed;
                Keep(path, moved);
            }
            else
            {
                Keep(path, path);
            }
        }

        if (changed == data)
            Keep(_sourceFolder + file, target);
        else
            Change(_sourceFolder + file, target, changed);
    }

    /// <summary> Changes a name in a file. The folders of all items have names of the same length, so nothing else moves. </summary>
    /// <returns> Null if the name is not in there like that. </returns>
    private static byte[]? ReplaceName(byte[] data, string name, string other)
    {
        if (name.Length != other.Length)
            return null;

        var isFound = false;
        var result = (byte[])data.Clone();
        var (old, next) = (Encoding.ASCII.GetBytes(name.ToLowerInvariant()), Encoding.ASCII.GetBytes(other));
        for (var i = 0; i <= result.Length - old.Length; ++i)
            if (Ascii.EqualsIgnoreCase(result.AsSpan(i, old.Length), old))
            {
                next.CopyTo(result, i);
                isFound = true;
            }

        return isFound ? result : null;
    }

    private void MoveSettings(ImcEntry entry)
    {
        // Items with the same model and another version of it show the piece the same way.
        var gameImc = _game.ReadFile(GetImcPath(_target));
        var count = gameImc is { Length: >= 2 } ? BitConverter.ToUInt16(gameImc) : 0;
        foreach (var variant in Enumerable.Range(1, Math.Min(count, byte.MaxValue)).Append(_target.Variant.Id).Distinct())
            _manipulations.TryAdd(new GearModel(_target.Model, _target.Slot).ToImc((Variant)variant), entry);

        // What gear hides is different for each slot, so in another one, it hides nothing.
        if (!_target.Slot.IsAccessory())
            _manipulations.TryAdd(new EqpIdentifier(_target.Model, _target.Slot), _source.Slot == _target.Slot
                ? _look.GetEqp(_source.Model, _source.Slot)
                : Eqp.DefaultEntry & Eqp.Mask(_target.Slot));

        // A suit that covers other slots has settings of its own for these, such as whether the feet are shown.
        if (_source.Slot == _target.Slot)
            foreach (var covered in GearSettings.FindUsed(_source.Model, _source.Slot, _look.Look.Manipulations, GearSettings.ReadFrom(_game)).Skip(1))
                if (_look.GetEqp(_source.Model, covered.Slot) is var covers && covers != (_game.GetEqp(_target.Model) & Eqp.Mask(covered.Slot)))
                    _manipulations.TryAdd(new EqpIdentifier(_target.Model, covered.Slot), covers);

        foreach (var race in Enum.GetValues<GenderRace>())
        {
            // Penumbra refuses races that have no file of their own.
            var identifier = new EqdpIdentifier(_target.Model, _target.Slot, race);
            if (race != GenderRace.Unknown && identifier.Validate() && ReadEqdp(_source.Model, race) is { } eqdp)
                _manipulations.TryAdd(identifier, eqdp);
        }

        if (_source.Slot == _target.Slot && _source.Slot is EquipSlot.Head or EquipSlot.Body)
            MoveSkeletons(_source.Slot == EquipSlot.Head ? EstType.Head : EstType.Body);
        if (_source.Slot == EquipSlot.Head && _target.Slot == EquipSlot.Head)
            MoveVisor();

        var slots = GetModelSlots(_source.Slot);
        foreach (var slot in GetModelSlots(_target.Slot))
        {
            foreach (var (identifier, value) in _look.Look.Manipulations.Shp)
                if (identifier.Id == _source.Model && slots.Contains(identifier.Slot))
                    _manipulations.TryAdd(identifier with { Id = _target.Model, Slot = slot }, value);
            foreach (var (identifier, value) in _look.Look.Manipulations.Atr)
                if (identifier.Id == _source.Model && slots.Contains(identifier.Slot))
                    _manipulations.TryAdd(identifier with { Id = _target.Model, Slot = slot }, value);
        }
    }

    /// <summary>
    /// Most gloves hide rings and bracelets, and some gear hides necklaces and earrings. With a piece on an accessory, all of
    /// these have to be seen, so what is worn is changed to show them.
    /// </summary>
    private void ShowAccessories()
    {
        if (!_target.Slot.IsAccessory())
            return;

        (EquipSlot Slot, EqpEntry Flags)[] covers =
        [
            (EquipSlot.Hands, EqpEntry.HandShowRingR | EqpEntry.HandShowRingL | EqpEntry.HandShowBracelet),
            (EquipSlot.Body, EqpEntry.BodyShowBracelet | EqpEntry.BodyShowNecklace),
            (EquipSlot.Head, EqpEntry.HeadShowNecklace | EqpEntry.HeadShowEarringsHyurRoe | EqpEntry.HeadShowEarringsLalaElezen
                             | EqpEntry.HeadShowEarringsMiqoHrothViera | EqpEntry.HeadShowEarringsAura)
        ];

        foreach (var (slot, flags) in covers)
        {
            // The old slot of the piece is empty then, which hides nothing.
            if (slot == _source.Slot
                || _look.Look.Design["Equipment"]?[slot.ToString()]?["ItemId"] is not JValue { Type: JTokenType.Integer } value
                || !ulong.TryParse(value.ToString(CultureInfo.InvariantCulture), out var item)
                || _game.GetGearModel(new CustomItemId(item)) is not { Id: > 0 } model)
                continue;

            var settings = _look.GetEqp(model, slot);
            if ((settings & flags) == flags)
                continue;

            _manipulations.TryAdd(new EqpIdentifier(model, slot), settings | flags);
            _notes.Add($"The {(slot == EquipSlot.Body ? "body" : slot == EquipSlot.Head ? "head" : "hands")} gear that you wear "
                       + "hides accessories, so it is changed to show them.");
        }
    }

    /// <summary> Extra bones, for example for cloth that moves. </summary>
    private void MoveSkeletons(EstType type)
    {
        var skeletons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folder = type == EstType.Head ? "met/m" : "top/t";
        foreach (var race in Enum.GetValues<GenderRace>())
        {
            if (race == GenderRace.Unknown)
                continue;

            var source = new EstIdentifier(_source.Model, type, race);
            var target = new EstIdentifier(_target.Model, type, race);
            var value = _look.Look.Manipulations.TryGetValue(source, out var modded) ? modded : _game.GetEst(source);
            if (value.Value != 0)
                skeletons.Add($"/skeleton/{folder}{value.Value:D4}/");
            if (value != _game.GetEst(target))
                _manipulations.TryAdd(target, value);
        }

        // Their paths are named after the skeleton, not after the item.
        foreach (var path in _look.Look.Files.Keys.Concat(_look.Look.Swaps.Keys)
                     .Where(path => path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)
                                    && skeletons.Any(skeleton => path.Contains(skeleton, StringComparison.OrdinalIgnoreCase))))
            Keep(path, path);
    }

    private void MoveVisor()
    {
        var identifier = new GmpIdentifier(_source.Model);
        var value = _look.Look.Manipulations.TryGetValue(identifier, out var modded) ? modded : ReadGameVisor(_source.Model);
        if (value != ReadGameVisor(_target.Model))
            _manipulations.TryAdd(new GmpIdentifier(_target.Model), value);
    }

    /// <summary> Laid out like the file for the effects of gear on other pieces. </summary>
    private GmpEntry ReadGameVisor(PrimaryId id)
    {
        const int blockSize = 160, blockCount = 64, entrySize = sizeof(ulong);
        if (_game.ReadFile(GmpPath) is not { Length: >= entrySize } data)
            return GmpEntry.Default;

        var number = Math.Max((int)id.Id, 1);
        var block = number / blockSize;
        var usedBlocks = BitConverter.ToUInt64(data);
        if (block >= blockCount || (usedBlocks & (1ul << block)) == 0)
            return GmpEntry.Default;

        var offset = (BitOperations.PopCount(usedBlocks & ((1ul << block) - 1)) * blockSize + number % blockSize) * entrySize;
        return offset + entrySize <= data.Length ? GmpEntry.FromTexToolsMeta(data.AsSpan(offset, entrySize)) : GmpEntry.Default;
    }

    private ImcEntry? ReadImc(MovableItem item, Variant variant)
    {
        if (_look.Look.Manipulations.TryGetValue(new GearModel(item.Model, item.Slot).ToImc(variant), out var modded))
            return modded;
        if (_game.ReadFile(GetImcPath(item)) is not { } file)
            return null;

        var value = ImcFile.GetEntry(file, item.Slot, variant, out var exists);
        return exists ? value : null;
    }

    private EqdpEntryInternal? ReadEqdp(PrimaryId id, GenderRace race)
    {
        var identifier = new EqdpIdentifier(id, _source.Slot, race);
        if (_look.Look.Manipulations.TryGetValue(identifier, out var modded))
            return modded;

        var folder = _source.Slot.IsAccessory() ? "accessorydeformerparameter" : "equipmentdeformerparameter";
        // Not all races have a file.
        return _game.FileExists($"chara/xls/charadb/{folder}/c{race.ToRaceCode()}.eqdp") ? _game.GetEqdp(identifier) : null;
    }

    /// <summary> Whether the look only knows the name of a file. That happens with looks of friends that were not downloaded completely. </summary>
    private bool IsMissing(string path)
        => _look.Look.Files.TryGetValue(path, out var hash) && !_look.Look.HasFile(hash);

    /// <summary> Gives a file to another path without changing it. </summary>
    private void Keep(string path, string target)
    {
        if (_look.Look.Files.TryGetValue(path, out var hash))
        {
            if (!_look.Look.HasFile(hash))
            {
                _notes.Add($"A file of the piece is missing in this look: {Path.GetFileName(path)}");
                return;
            }

            _files[target] = hash;
            _hasModdedFiles = true;
        }
        else if (_look.Look.Swaps.TryGetValue(path, out var swap))
        {
            _swaps[target] = swap;
            _hasModdedFiles = true;
        }
        else if (!path.Equals(target, StringComparison.OrdinalIgnoreCase) && _game.FileExists(path))
        {
            _swaps[target] = path;
        }
    }

    /// <summary> Puts a changed file of a path to another one. </summary>
    private void Change(string path, string target, byte[] content)
    {
        _hasModdedFiles |= _look.IsModded(path);
        _files[target] = _newFiles.Add(content, _look.Look.Files.GetValueOrDefault(path));
    }

    private string Rename(string name)
    {
        return name.Replace($"{GetLetter(_source)}{_source.Model.Id:D4}_{_source.Slot.ToSuffix()}",
            $"{GetLetter(_target)}{_target.Model.Id:D4}_{_target.Slot.ToSuffix()}", StringComparison.OrdinalIgnoreCase);
    }

    private static char GetLetter(MovableItem item)
        => item.Slot.IsAccessory() ? 'a' : 'e';

    private static HumanSlot[] GetModelSlots(EquipSlot slot)
        => slot == EquipSlot.Head ? [HumanSlot.Head, HumanSlot.Glasses] : [slot.ToHumanSlot()];

    /// <summary> Puts the item into its slot with the dyes of the old one, and takes the old one off. </summary>
    private static JObject MoveDesign(JObject look, EquipSlot from, MovableItem target, IReadOnlyDictionary<int, int> materials)
    {
        var design = (JObject)look.DeepClone();
        if (design["Equipment"] is not JObject equipment || equipment[from.ToString()] is not JObject source
                                                         || equipment[target.Slot.ToString()] is not JObject item)
            throw new InvalidOperationException("The Glamourer look has no entry for this slot.");

        var dyes = new[] { "Stain", "Stain2" }.Select(key => (Key: key, Value: source[key]?.DeepClone())).ToArray();
        if (from != target.Slot)
        {
            source["ItemId"] = OutfitLabComposer.GetNothingId(from);
            source["Apply"] = true;
            foreach (var (key, value) in dyes)
            {
                if (value == null)
                    continue;

                source[key] = 0;
                item[key] = value;
            }

            item["ApplyStain"] = true;
            MoveAdvancedDyes(design, from, target.Slot, materials);
        }

        item["ItemId"] = target.ItemId;
        item["Apply"] = true;
        return design;
    }

    /// <summary> The keys of single colors have the number of the slot, then the one of the material and the one of the row. </summary>
    private static void MoveAdvancedDyes(JObject design, EquipSlot from, EquipSlot to, IReadOnlyDictionary<int, int> numbers)
    {
        if (design["Materials"] is not JObject materials)
            return;

        var (old, next) = (0x100u | from.ToIndex(), 0x100u | to.ToIndex());
        var moved = new List<(string Key, JToken Value)>();
        foreach (var property in materials.Properties().ToArray())
        {
            if (!uint.TryParse(property.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key))
                continue;

            if (key >> 16 == old && numbers.TryGetValue((int)(key >> 8 & 0xFF), out var number))
                moved.Add(((next << 16 | (uint)number << 8 | key & 0xFF).ToString($"X{property.Name.Length}", CultureInfo.InvariantCulture), property.Value));
            if (key >> 16 == old || key >> 16 == next)
                property.Remove();
        }

        foreach (var (key, value) in moved)
            materials[key] = value;
    }

    private static string GetFolder(MovableItem item)
        => item.Slot.IsAccessory() ? $"chara/accessory/a{item.Model.Id:D4}/" : $"chara/equipment/e{item.Model.Id:D4}/";

    private static string GetImcPath(MovableItem item)
        => item.Slot.IsAccessory() ? GamePaths.Imc.Accessory(item.Model) : GamePaths.Imc.Equipment(item.Model);

    [GeneratedRegex(@"[ea]\d{4}_(met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)[_.]", RegexOptions.IgnoreCase)]
    private static partial Regex SlotTagRegex();
}
