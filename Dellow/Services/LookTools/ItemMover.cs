using System.Text.RegularExpressions;
using Dellow.Common;
using Dellow.Features.Packaging;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.Models;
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
internal sealed record MovedPiece(Dictionary<string, string> Files, Dictionary<string, string> Swaps, MetaDictionary Manipulations,
    NewFiles NewFiles, IReadOnlyList<string> Notes);

/// <summary>
/// Puts a modded piece of gear or an accessory of a look onto another item of the same slot. The files get the paths of the
/// other item, so that the mod of the piece and another mod for its original item can be used at the same time.
/// </summary>
internal sealed partial class ItemMover
{
    private const string GmpPath = "chara/xls/equipmentparameter/gimmickparameter.gmp";

    public static readonly IReadOnlyList<EquipSlot> Slots =
    [
        EquipSlot.Head, EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet, EquipSlot.Ears, EquipSlot.Neck,
        EquipSlot.Wrists, EquipSlot.RFinger, EquipSlot.LFinger
    ];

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

    private ItemMover(GameRaceData game, Look look, MovableItem source, MovableItem target, NewFiles newFiles)
    {
        (_game, _source, _target, _newFiles) = (game, source, target, newFiles);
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

    /// <param name="newFiles"> Gets the changed files. </param>
    /// <exception cref="InvalidOperationException"> The piece cannot be moved there. </exception>
    public static MovedPiece Move(GameRaceData game, Look look, MovableItem source, MovableItem target, NewFiles? newFiles = null)
    {
        if (!Slots.Contains(source.Slot) || source.Slot != target.Slot)
            throw new InvalidOperationException("A piece can only go to another item of the same slot. Weapons cannot be moved.");
        if (source.Model.Id == 0 || target.Model.Id == 0)
            throw new InvalidOperationException("One of the two items has nothing to show.");
        if (source.Model == target.Model)
            throw new InvalidOperationException($"'{target.Name}' uses the same model as '{source.Name}', so nothing would change.");

        var mover = new ItemMover(game, look, source, target, newFiles ?? new NewFiles());
        mover.Run();
        if (!mover._hasModdedFiles)
            throw new InvalidOperationException($"No mod of this look changes the files of '{source.Name}', so there is nothing to move.");

        return new MovedPiece(mover._files, mover._swaps, mover._manipulations, mover._newFiles, [.. mover._notes]);
    }

    /// <summary> The look with the piece on the other item. The character wears that item instead. </summary>
    public static Look Wear(Look look, MovableItem target, MovedPiece moved)
    {
        var design = (JObject)look.Design.DeepClone();
        if ((design["Equipment"] as JObject)?[target.Slot.ToString()] is not JObject item)
            throw new InvalidOperationException("The Glamourer look has no entry for this slot.");

        item["ItemId"] = target.ItemId;
        item["Apply"] = true;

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
        var plan = new PmpExportPlan(new Dictionary<string, string>(), moved.Swaps, moved.Manipulations, look.Paths.FilesDirectory);
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(outputPath);
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            foreach (var (gamePath, hash) in moved.Files)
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
                    new PmpDefaultMod { FileSwaps = plan.Swaps });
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
        MoveModels(entry);
        MoveEffect(entry);
        MoveSettings(entry);
    }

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

            var model = new MdlFile(data);
            var names = Array.ConvertAll(model.Materials, name => MoveMaterial(name, entry.MaterialId));
            if (names.SequenceEqual(model.Materials))
            {
                Keep(path, target);
            }
            else
            {
                model.Materials = names;
                Change(path, target, model.Write());
            }

            ++count;
        }

        if (count == 0)
            throw new InvalidOperationException($"No model of '{_source.Name}' was found.");
    }

    /// <returns> The name that the moved model has for the material. </returns>
    private string MoveMaterial(string name, byte version)
    {
        var normalized = GamePathUtil.Normalize(name);
        if (SnapshotMixer.IsFullPath(normalized))
        {
            if (!normalized.StartsWith(_sourceFolder, StringComparison.OrdinalIgnoreCase))
            {
                if (_look.IsModded(normalized))
                    CopyMaterial(normalized, normalized);
                return name;
            }

            var moved = _targetFolder + Rename(normalized[_sourceFolder.Length..]);
            CopyMaterial(normalized, moved);
            return moved;
        }

        // The skin is the one of the character, and stays where it is.
        if (OutfitFiles.SkinMaterialNameRegex().IsMatch(normalized))
            return name;

        var newName = Rename(name);
        var path = $"{_sourceFolder}material/v{version:D4}/{normalized}";
        // Some mods only have the material for another version of the item than the one that the game asks for.
        if (!_look.Exists(path))
            path = _look.Look.Files.Keys.Concat(_look.Look.Swaps.Keys).FirstOrDefault(file
                       => file.StartsWith($"{_sourceFolder}material/", StringComparison.OrdinalIgnoreCase)
                          && file.EndsWith($"/{normalized}", StringComparison.OrdinalIgnoreCase))
                   ?? path;
        CopyMaterial(path, $"{_targetFolder}material/v{version:D4}/{GamePathUtil.Normalize(newName)}");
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

        var file = $"vfx/eff/v{(_source.Slot.IsAccessory() ? 'a' : 'e')}{entry.VfxId:D4}.avfx";
        if (_look.Exists(_sourceFolder + file))
            Keep(_sourceFolder + file, _targetFolder + file);

        // Effects name their textures themselves, so these have to stay.
        var effectFolder = $"{_sourceFolder}vfx/";
        foreach (var path in _look.Look.Files.Keys.Concat(_look.Look.Swaps.Keys)
                     .Where(path => path.StartsWith(effectFolder, StringComparison.OrdinalIgnoreCase)
                                    && !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)))
            Keep(path, path);
    }

    private void MoveSettings(ImcEntry entry)
    {
        // Items with the same model and another version of it show the piece the same way.
        var gameImc = _game.ReadFile(GetImcPath(_target));
        var count = gameImc is { Length: >= 2 } ? BitConverter.ToUInt16(gameImc) : 0;
        foreach (var variant in Enumerable.Range(1, Math.Min(count, byte.MaxValue)).Append(_target.Variant.Id).Distinct())
            _manipulations.TryAdd(new GearModel(_target.Model, _target.Slot).ToImc((Variant)variant), entry);

        if (!_source.Slot.IsAccessory())
            _manipulations.TryAdd(new EqpIdentifier(_target.Model, _target.Slot), _look.GetEqp(_source.Model, _source.Slot));

        foreach (var race in Enum.GetValues<GenderRace>())
        {
            // Penumbra refuses races that have no file of their own.
            var identifier = new EqdpIdentifier(_target.Model, _target.Slot, race);
            if (race != GenderRace.Unknown && identifier.Validate() && ReadEqdp(_source.Model, race) is { } eqdp)
                _manipulations.TryAdd(identifier, eqdp);
        }

        if (_source.Slot is EquipSlot.Head or EquipSlot.Body)
            MoveSkeletons(_source.Slot == EquipSlot.Head ? EstType.Head : EstType.Body);
        if (_source.Slot == EquipSlot.Head)
            MoveVisor();

        HumanSlot[] slots = _source.Slot == EquipSlot.Head ? [HumanSlot.Head, HumanSlot.Glasses] : [_source.Slot.ToHumanSlot()];
        foreach (var (identifier, value) in _look.Look.Manipulations.Shp)
            if (identifier.Id == _source.Model && slots.Contains(identifier.Slot))
                _manipulations.TryAdd(identifier with { Id = _target.Model }, value);
        foreach (var (identifier, value) in _look.Look.Manipulations.Atr)
            if (identifier.Id == _source.Model && slots.Contains(identifier.Slot))
                _manipulations.TryAdd(identifier with { Id = _target.Model }, value);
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
        var letter = _source.Slot.IsAccessory() ? 'a' : 'e';
        var suffix = _source.Slot.ToSuffix();
        return name.Replace($"{letter}{_source.Model.Id:D4}_{suffix}", $"{letter}{_target.Model.Id:D4}_{suffix}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string GetFolder(MovableItem item)
        => item.Slot.IsAccessory() ? $"chara/accessory/a{item.Model.Id:D4}/" : $"chara/equipment/e{item.Model.Id:D4}/";

    private static string GetImcPath(MovableItem item)
        => item.Slot.IsAccessory() ? GamePaths.Imc.Accessory(item.Model) : GamePaths.Imc.Equipment(item.Model);

    [GeneratedRegex(@"[ea]\d{4}_(met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)[_.]", RegexOptions.IgnoreCase)]
    private static partial Regex SlotTagRegex();
}
