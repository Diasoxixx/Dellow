using System.Text.RegularExpressions;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

/// <param name="Clan"> The clan to convert to. Ignored if there is a wearer. </param>
/// <param name="Female"> The gender to convert to. Ignored if there is a wearer. </param>
/// <param name="WearerPath"> A snapshot of the character that gets the look, or null for a new face. </param>
/// <param name="Hair"> Whether a wearer gets the hairstyle instead of keeping their own. </param>
/// <param name="Outfit"> Whether a wearer gets the gear instead of keeping their own. </param>
public sealed record RaceConversionOptions(SubRace Clan, bool Female, string? WearerPath, bool Hair, bool Outfit);

/// <param name="ReshapedCount"> Models that were reshaped. </param>
/// <param name="ReusedCount"> Gear that the game can fit to the new race on its own once it is told to. </param>
/// <param name="Problems"> The models that could not be converted, and why. </param>
public sealed record RaceConversionResult(int MissingFileCount, int ReshapedCount, int ReusedCount,
    IReadOnlyList<string> Problems);

/// <summary>
/// Creates a snapshot that shows the hair and gear of another one on a different race. Mods made for one race replace
/// files that only this race uses, so the models are reshaped and put where the game looks for the new race.
/// </summary>
public sealed partial class SnapshotRaceConverter
{
    private readonly GameRaceData _game;
    private readonly Look _source;
    private readonly GenderRace _from;
    private readonly GenderRace _to;
    private readonly RacialModelDeformer _deformer;

    private readonly JObject _design;
    private Dictionary<string, string> _files;
    private Dictionary<string, string> _swaps;
    private MetaDictionary _manipulations;
    private readonly Dictionary<string, byte[]> _newFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _problems = [];
    private int _reshapedCount;
    private int _reusedCount;

    private SnapshotRaceConverter(GameRaceData game, Look source, Look? wearer, SubRace clan, bool female, bool outfit)
    {
        _game = game;
        _source = source;
        _from = GetGenderRace(source.Design);
        _to = GetGenderRace(clan, female);
        if (_from == _to)
            throw new InvalidOperationException(
                "Both looks already have the same race and gender. Use mix and match to combine them.");

        _deformer = new RacialModelDeformer(game.ReadDeformers(), _from, _to);
        if (wearer == null)
        {
            _design = (JObject)source.Design.DeepClone();
            _files = new Dictionary<string, string>(source.Files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(source.Swaps, StringComparer.OrdinalIgnoreCase);
            _manipulations = source.Manipulations.Clone();
            SetRace(clan, female);
        }
        else if (outfit)
        {
            _design = SnapshotMixer.MixDesigns(source.Design, wearer.Design);
            _files = SnapshotMixer.MixPaths(source.Files, wearer.Files, wearer.Swaps);
            _swaps = SnapshotMixer.MixPaths(source.Swaps, wearer.Swaps, wearer.Files);
            _manipulations = SnapshotMixer.MixManipulations(source.Manipulations, wearer.Manipulations);
        }
        else
        {
            _design = (JObject)wearer.Design.DeepClone();
            _files = new Dictionary<string, string>(wearer.Files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(wearer.Swaps, StringComparer.OrdinalIgnoreCase);
            _manipulations = wearer.Manipulations.Clone();
        }
    }

    public static async Task<RaceConversionResult> CreateAsync(GameRaceData game, string workingDirectory,
        string sourcePath, string name, RaceConversionOptions options, Action<float>? progress = null)
    {
        const float convertPart = 0.7f;
        var source = await SnapshotMixer.ReadLookAsync(sourcePath).ConfigureAwait(false);
        var wearer = options.WearerPath == null
            ? null
            : await SnapshotMixer.ReadLookAsync(options.WearerPath).ConfigureAwait(false);
        var (clan, female) = wearer == null ? (options.Clan, options.Female) : GetClan(wearer.Design);

        var converter = new SnapshotRaceConverter(game, source, wearer, clan, female, options.Outfit);
        if (options.Outfit || wearer == null)
        {
            converter.ConvertGear(value => progress?.Invoke(value * convertPart));
            converter.ConvertSkin();
        }

        if (options.Hair || wearer == null)
            converter.ConvertHair(clan, female, wearer != null);

        if (!GlamourerDesignUtil.TryEncodeDesignJson(converter._design, out var design))
            throw new InvalidDataException("The converted Glamourer look could not be saved.");

        var description = $"Converted from {Path.GetFileName(sourcePath)}"
                          + (wearer == null ? string.Empty : $", worn by {Path.GetFileName(options.WearerPath)}");
        var written = SnapshotMixer.WriteSnapshot(workingDirectory, name, description, design, converter._files,
            converter._swaps, converter._manipulations, wearer == null ? source.CustomizePlus : wearer.CustomizePlus,
            wearer == null ? [source.Paths] : [source.Paths, wearer.Paths], converter._newFiles,
            value => progress?.Invoke(convertPart + value * (1f - convertPart)));
        return new RaceConversionResult(written.MissingFileCount, converter._reshapedCount, converter._reusedCount,
            converter._problems);
    }

    private void ConvertGear(Action<float> progress)
    {
        var models = _source.Files.Keys.Concat(_source.Swaps.Keys)
            .Select(path => GearFileRegex().Match(path))
            .Where(match => match.Success)
            .Select(match => (Id: new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)),
                Slot: Names.SuffixToEquipSlot.GetValueOrDefault(match.Groups["slot"].Value.ToLowerInvariant())))
            .Where(model => model.Slot != EquipSlot.Unknown)
            .Distinct()
            .ToArray();

        foreach (var (id, slot) in models.WithProgress(progress))
        {
            var used = FindGearRace(_from, id, slot);
            var next = FindGearRace(_to, id, slot);
            var path = GamePaths.Mdl.Gear(id, used, slot);
            if (IsModded(path))
                ConvertGearModel(id, slot, used, next, path);
            else if (used != next && IsRetextured(path, GamePaths.Mdl.Gear(id, next, slot)))
                ShowGearModel(id, slot, used, path);
        }

        AddRaceConditions(slot => slot is not (HumanSlot.Hair or HumanSlot.Face or HumanSlot.Ear), id => id);
    }

    /// <summary> The race whose model is shown, following the rules of the game and the settings of the mods. </summary>
    private GenderRace FindGearRace(GenderRace race, PrimaryId id, EquipSlot slot)
    {
        foreach (var candidate in new[] { race, race.Fallback() })
            if (candidate != GenderRace.MidlanderMale && GetEqdp(new EqdpIdentifier(id, slot, candidate)).Model)
                return candidate;
        return GenderRace.MidlanderMale;
    }

    private void ConvertGearModel(PrimaryId id, EquipSlot slot, GenderRace used, GenderRace next, string path)
    {
        // The mod may also come with its own model for the new race, which is better than any conversion.
        if (used != next && IsModded(GamePaths.Mdl.Gear(id, next, slot)))
            return;

        if (used != next)
            ShowGearModel(id, slot, used, path);
        CopyGearSkeleton(id, slot, used);
    }

    private void ShowGearModel(PrimaryId id, EquipSlot slot, GenderRace used, string path)
    {
        if (used == GenderRace.MidlanderMale || used == _to.Fallback())
            ReuseGear(id, slot, used);
        else
            TryConvert(path, () => ReshapeGear(id, slot, used, path));
    }

    /// <summary> Whether the unmodded model shows materials that the one of the new race does not have. </summary>
    private bool IsRetextured(string path, string newPath)
    {
        try
        {
            return Read(path) is { } data && Read(newPath) is { } newData
                                          && new MdlFile(data).Materials.Except(new MdlFile(newData).Materials)
                                              .Any(name => !SkinMaterialNameRegex().IsMatch(name));
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not compare '{path}' and '{newPath}': {ex}");
            return false;
        }
    }

    /// <summary>
    /// Gear made for a race that the new one is derived from only needs the game to stop using the unmodded model of the
    /// new race. The game then reshapes it by itself, as it does with gear that has no model for a race.
    /// </summary>
    private void ReuseGear(PrimaryId id, EquipSlot slot, GenderRace used)
    {
        foreach (var race in new[] { _to, _to.Fallback() }.Where(race => race != used && race != GenderRace.MidlanderMale))
        {
            var identifier = new EqdpIdentifier(id, slot, race);
            Set(identifier, GetEqdp(identifier) with { Model = false });
        }

        ++_reusedCount;
    }

    private void ReshapeGear(PrimaryId id, EquipSlot slot, GenderRace used, string path)
    {
        // Gear that the old race shares with others has the shape of the race it was made for.
        var model = ReadModel(path);
        var deformer = used == _from
            ? _deformer
            : new RacialModelDeformer(_game.ReadDeformers(), used, _to);
        deformer.Apply(model, slot switch
        {
            EquipSlot.Head or EquipSlot.Ears => "j_kao",
            EquipSlot.Neck => "j_kubi",
            EquipSlot.Body => "j_sebo_b",
            _ => "j_kosi"
        });
        AddModel(GamePaths.Mdl.Gear(id, _to, slot), model);
        if (_to != GenderRace.MidlanderMale)
            Set(new EqdpIdentifier(id, slot, _to), new EqdpEntryInternal(true, true));

        if (GetSkeletonType(slot) is not { } type)
            return;

        // The unmodded skeleton of the same gear already has the right proportions, if the new race has it.
        var skeleton = GetEst(new EstIdentifier(id, type, used));
        Set(new EstIdentifier(id, type, _to), skeleton);
        if (skeleton != EstEntry.Zero && !_game.FileExists(GamePaths.Sklb.Customization(_to, type.ToSuffix(), skeleton.AsId)))
            CopySkeleton(type, used, skeleton);
    }

    /// <summary> Brings the modded bones and physics of gear along. </summary>
    private void CopyGearSkeleton(PrimaryId id, EquipSlot slot, GenderRace used)
    {
        if (GetSkeletonType(slot) is not { } type)
            return;

        foreach (var race in new[] { used, _from }.Distinct())
        {
            // Snapshots may lack the setting for shared models. The skeleton normally has the number of the gear.
            var skeleton = GetEst(new EstIdentifier(id, type, race));
            if (skeleton == EstEntry.Zero && HasModdedSkeleton(type, race, new EstEntry(id.Id)))
                skeleton = new EstEntry(id.Id);
            if (skeleton == EstEntry.Zero || !HasModdedSkeleton(type, race, skeleton))
                continue;

            Set(new EstIdentifier(id, type, race), skeleton);
            Set(new EstIdentifier(id, type, _to), skeleton);
            CopySkeleton(type, race, skeleton);
            return;
        }
    }

    private bool HasModdedSkeleton(EstType type, GenderRace race, EstEntry skeleton)
        => IsModded(GamePaths.Sklb.Customization(race, type.ToSuffix(), skeleton.AsId))
           || IsModded(GamePaths.Phyb.Customization(race, type.ToSuffix(), skeleton.AsId));

    private static EstType? GetSkeletonType(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head => EstType.Head,
            EquipSlot.Body => EstType.Body,
            _ => null
        };

    private void ConvertHair(SubRace clan, bool female, bool hasWearer)
    {
        var sourceCustomize = (JObject)_source.Design["Customize"]!;
        var sourceId = new PrimaryId(ReadCustomize(sourceCustomize, CustomizeIndex.Hairstyle));
        var id = FindHairstyle(clan, female, sourceId);
        var path = GetHairModelPath(_from, sourceId);
        var (files, swaps, manipulations) = (_files, _swaps, _manipulations);
        _files = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
        _swaps = new Dictionary<string, string>(swaps, StringComparer.OrdinalIgnoreCase);
        _manipulations = manipulations.Clone();
        if (!TryConvert(path, () => ReshapeHair(sourceId, id, path, hasWearer)))
        {
            (_files, _swaps, _manipulations) = (files, swaps, manipulations);
            // The wearer keeps their own hair, but a new face needs one that exists.
            if (hasWearer)
                return;
        }

        var customize = (JObject)_design["Customize"]!;
        WriteCustomize(customize, CustomizeIndex.Hairstyle, (byte)id.Id);
        foreach (var index in new[] { CustomizeIndex.Highlights, CustomizeIndex.HairColor, CustomizeIndex.HighlightsColor })
            if (sourceCustomize[index.ToString()] is { } value)
                customize[index.ToString()] = value.DeepClone();
        foreach (var key in new[] { "HairDiffuse", "HairSpecular", "HairHighlight" })
            if (_design["Parameters"] is JObject parameters && _source.Design["Parameters"]?[key] is { } value)
                parameters[key] = value.DeepClone();
    }

    private void ReshapeHair(PrimaryId sourceId, PrimaryId id, string path, bool hasWearer)
    {
        var target = GetHairModelPath(_to, id);
        var hasOwnVersion = id == sourceId && _game.FileExists(target)
                                           && (IsModded(target) || (!IsModded(path) && IsSharedHairstyle(id)));
        var model = ReadModel(hasOwnVersion ? target : path);
        if (hasWearer)
            RemoveHair(id);

        var race = hasOwnVersion ? _to : _from;
        var materials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < model.Materials.Length; ++i)
            model.Materials[i] = CopyHairMaterial(model.Materials[i], race, sourceId, id, materials);

        if (hasOwnVersion)
        {
            CopyPath(target, target);
        }
        else
        {
            _deformer.Apply(model, "j_kao");
            AddModel(target, model);
        }

        var skeleton = GetEst(new EstIdentifier(sourceId, EstType.Hair, race));
        Set(new EstIdentifier(id, EstType.Hair, _to), skeleton);
        if (skeleton != EstEntry.Zero)
            CopySkeleton(EstType.Hair, race, skeleton);
        AddRaceConditions(slot => slot is HumanSlot.Hair, original => original == sourceId ? id : original);
    }

    /// <summary> Removes what the wearer's mods do to a hairstyle. </summary>
    private void RemoveHair(PrimaryId id)
    {
        var folder = $"chara/human/c{_to.ToRaceCode()}/obj/hair/h{id.Id:D4}/";
        foreach (var paths in new[] { _files, _swaps })
            foreach (var path in paths.Keys.Where(path => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                         .ToArray())
                paths.Remove(path);

        foreach (var shape in _manipulations.Shp.Keys
                     .Where(item => item.Slot == HumanSlot.Hair && (item.Id is not { } value || value == id)).ToArray())
            _manipulations.Remove(shape);
        foreach (var attribute in _manipulations.Atr.Keys
                     .Where(item => item.Slot == HumanSlot.Hair && (item.Id is not { } value || value == id)).ToArray())
            _manipulations.Remove(attribute);
    }

    /// <summary> Hairstyles that every race except for Hrothgar has under the same number. </summary>
    private bool IsSharedHairstyle(PrimaryId id)
        => id.Id is > 100 and <= 200 && MaterialHandling.GetGameGenderRace(_from, id)
            == MaterialHandling.GetGameGenderRace(_to, id);

    /// <summary> Glamourer replaces hairstyles that the race cannot pick, so the converted one has to take the place of one that it can. </summary>
    private PrimaryId FindHairstyle(SubRace clan, bool female, PrimaryId sourceId)
    {
        var options = _game.GetHairstyles(clan, female)
            .Where(id => _game.FileExists(GetHairModelPath(_to, new PrimaryId(id)))).ToArray();
        if (options.Contains(sourceId.Id)
            || (options.Length == 0 && _game.FileExists(GetHairModelPath(_to, sourceId))))
            return sourceId;
        return new PrimaryId(options.Length == 0 ? (ushort)1 : options.Min());
    }

    /// <param name="materials"> The new names that are already in use, and the files that they show. </param>
    private string CopyHairMaterial(string fileName, GenderRace race, PrimaryId sourceId, PrimaryId id,
        Dictionary<string, string> materials)
    {
        // The game replaces the start of the name for hairstyles that races share.
        const int minimumLength = 9;
        if (fileName.Length < minimumLength || fileName[0] != '/')
            return fileName;

        var source = GamePaths.Mtrl.Hair(race, sourceId, fileName, out _);
        var materialRace = MaterialHandling.GetGameGenderRace(_to, id);
        var newName = HairMaterialRegex().Replace(fileName, $"/mt_c{materialRace.ToRaceCode()}h{id.Id:D4}_");
        // Merged hairstyles can have materials that only differ in the part that was replaced.
        for (var i = 2; materials.TryGetValue(newName, out var other) && other != source; ++i)
            newName = Path.ChangeExtension(newName, null).Split("_dellow")[0] + $"_dellow{i}.mtrl";
        materials[newName] = source;
        CopyPath(GamePaths.Mtrl.Hair(_to, id, newName, out _), source);
        if (Read(source) is not { } data)
            return newName;

        foreach (var texture in new MtrlFile(data).Textures)
        {
            GamePaths.Tex.HandleDx11Path(texture, out var texturePath);
            CopyPath(texturePath, texturePath);
            CopyPath(texture.Path, texture.Path);
        }

        return newName;
    }

    /// <summary>
    /// Gear shows skin with the materials of the wearer's race. Body mods bring their own materials, which a snapshot only
    /// has for the race that was saved.
    /// </summary>
    private void ConvertSkin()
    {
        var races = new List<GenderRace> { _to };
        // Female Roegadyn share the skin of Highlanders.
        if (_to == GenderRace.RoegadynFemale)
            races.Add(GenderRace.HighlanderFemale);
        if (_to.Fallback() != _to)
            races.Add(_to.Fallback());

        var preferred = races.Append(_from).Append(_from.Fallback()).Select(race => race.ToRaceCode()).ToList();
        var materials = _files.Keys.Concat(_swaps.Keys)
            .Where(path => !SnapshotMixer.VanillaBodyFileRegex().IsMatch(path))
            .Select(path => (Path: path, Match: SkinMaterialRegex().Match(path)))
            .Where(item => item.Match.Success)
            .GroupBy(item => (Folder: item.Match.Groups["folder"].Value, Suffix: item.Match.Groups["suffix"].Value))
            .ToArray();
        foreach (var group in materials)
        {
            var source = group.MinBy(item =>
            {
                var rank = preferred.IndexOf(item.Match.Groups["race"].Value);
                return rank < 0 ? int.MaxValue : rank;
            }).Path;
            foreach (var race in races)
                // Some clans, such as Xaela, use the second body for their own skin.
                foreach (var body in new[] { "0001", "0101" })
                {
                    var code = race.ToRaceCode();
                    var target =
                        $"chara/human/c{code}/obj/body/b{body}/material/{group.Key.Folder}mt_c{code}b{body}_{group.Key.Suffix}.mtrl";
                    if (_files.ContainsKey(target) || _swaps.ContainsKey(target))
                        continue;

                    if (_files.TryGetValue(source, out var hash))
                        _files[target] = hash;
                    else
                        _swaps[target] = _swaps[source];
                }
        }
    }

    /// <summary> Shapes and attributes can be limited to a race, so those of the old one have to apply to the new one. </summary>
    private void AddRaceConditions(Func<HumanSlot, bool> isIncluded, Func<PrimaryId, PrimaryId> getId)
    {
        foreach (var (id, entry) in _source.Manipulations.Shp)
            if (isIncluded(id.Slot) && (id.GenderRaceCondition == _from || id.GenderRaceCondition == GenderRace.Unknown))
                _manipulations.TryAdd(id with
                {
                    Id = id.Id is { } value ? getId(value) : null,
                    GenderRaceCondition = id.GenderRaceCondition == _from ? _to : id.GenderRaceCondition
                }, entry);
        foreach (var (id, entry) in _source.Manipulations.Atr)
            if (isIncluded(id.Slot) && (id.GenderRaceCondition == _from || id.GenderRaceCondition == GenderRace.Unknown))
                _manipulations.TryAdd(id with
                {
                    Id = id.Id is { } value ? getId(value) : null,
                    GenderRaceCondition = id.GenderRaceCondition == _from ? _to : id.GenderRaceCondition
                }, entry);
    }

    private bool TryConvert(string path, Action convert)
    {
        try
        {
            convert();
            return true;
        }
        catch (Exception ex)
        {
            // One broken model should not cost the rest of the look.
            _problems.Add($"{Path.GetFileName(path)}: {ex.Message}");
            PluginLog.Warning($"Could not convert '{path}' from {_from} to {_to}: {ex}");
            return false;
        }
    }

    private MdlFile ReadModel(string gamePath)
    {
        var data = Read(gamePath) ?? throw new FileNotFoundException("The model is missing.");
        return new MdlFile(data);
    }

    private void AddModel(string gamePath, MdlFile model)
    {
        var data = model.Write();
        var hash = PluginUtil.GetFileHash(data);
        _newFiles[hash] = data;
        _files[gamePath] = hash;
        _swaps.Remove(gamePath);
        ++_reshapedCount;
    }

    /// <summary> The bones and physics that a hairstyle or a piece of gear adds to the character. </summary>
    private void CopySkeleton(EstType type, GenderRace race, EstEntry skeleton)
    {
        var slot = type.ToSuffix();
        var id = skeleton.AsId;
        CopyPath(GamePaths.Sklb.Customization(_to, slot, id), GamePaths.Sklb.Customization(race, slot, id));
        CopyPath(GamePaths.Skp.Customization(_to, slot, id), GamePaths.Skp.Customization(race, slot, id));
        CopyPath(GamePaths.Phyb.Customization(_to, slot, id), GamePaths.Phyb.Customization(race, slot, id));
        CopyPath(GamePaths.Kdb.Customization(_to, slot, id), GamePaths.Kdb.Customization(race, slot, id));
    }

    /// <summary> Shows the file that the source uses for one path at another one. </summary>
    private void CopyPath(string target, string source)
    {
        if (_source.Files.TryGetValue(source, out var hash))
        {
            _files[target] = hash;
            _swaps.Remove(target);
        }
        else if (_source.Swaps.TryGetValue(source, out var swap))
        {
            _swaps[target] = swap;
            _files.Remove(target);
        }
        else if (string.Equals(target, source, StringComparison.OrdinalIgnoreCase))
        {
            // The source shows the unmodded file here, so a mod of the wearer must not change it.
            _files.Remove(target);
            _swaps.Remove(target);
        }
        else if (_game.FileExists(source))
        {
            _swaps[target] = source;
            _files.Remove(target);
        }
        else
        {
            _files.Remove(target);
            _swaps.Remove(target);
        }
    }

    private bool IsModded(string gamePath)
        => _source.Files.ContainsKey(gamePath) || _source.Swaps.ContainsKey(gamePath);

    private byte[]? Read(string gamePath)
    {
        if (_source.Files.TryGetValue(gamePath, out var hash))
            return _source.Paths.FindAnyExistingHashedFilePath(hash) is { } path ? File.ReadAllBytes(path) : null;
        return _game.ReadFile(_source.Swaps.GetValueOrDefault(gamePath, gamePath));
    }

    private EqdpEntryInternal GetEqdp(EqdpIdentifier identifier)
        => _source.Manipulations.TryGetValue(identifier, out var entry) ? entry : _game.GetEqdp(identifier);

    private EstEntry GetEst(EstIdentifier identifier)
        => _source.Manipulations.TryGetValue(identifier, out var entry) ? entry : _game.GetEst(identifier);

    private void Set(EqdpIdentifier identifier, EqdpEntryInternal entry)
    {
        if (!_manipulations.TryAdd(identifier, entry))
            _manipulations.Update(identifier, entry);
    }

    private void Set(EstIdentifier identifier, EstEntry entry)
    {
        if (!_manipulations.TryAdd(identifier, entry))
            _manipulations.Update(identifier, entry);
    }

    private void SetRace(SubRace clan, bool female)
    {
        var customize = (JObject)_design["Customize"]!;
        WriteCustomize(customize, CustomizeIndex.Race, (byte)clan.ToRace());
        WriteCustomize(customize, CustomizeIndex.Clan, (byte)clan);
        WriteCustomize(customize, CustomizeIndex.Gender, (byte)(female ? 1 : 0));
        WriteCustomize(customize, CustomizeIndex.BodyType, 1);

        // Every race has at least four faces and four tails or ears, but some have more.
        foreach (var index in new[] { CustomizeIndex.Face, CustomizeIndex.TailShape })
            WriteCustomize(customize, index, (byte)((Math.Max((byte)1, ReadCustomize(customize, index)) - 1) % 4 + 1));
    }

    private static byte ReadCustomize(JObject customize, CustomizeIndex index)
        => customize[index.ToString()]?["Value"]?.Value<byte>() ?? 0;

    private static void WriteCustomize(JObject customize, CustomizeIndex index, byte value)
    {
        if (customize[index.ToString()] is JObject entry)
            entry["Value"] = value;
        else
            customize[index.ToString()] = new JObject { ["Value"] = value, ["Apply"] = true };
    }

    public static bool TryGetRace(string glamourerString, out SubRace clan, out bool female)
    {
        (clan, female) = (SubRace.Unknown, false);
        if (!GlamourerDesignUtil.TryDecodeDesignJson(glamourerString, out var design)
            || design?["Customize"] is not JObject)
            return false;

        (clan, female) = GetClan(design);
        return GetGenderRace(clan, female) != GenderRace.Unknown;
    }

    private static (SubRace Clan, bool Female) GetClan(JObject design)
    {
        var customize = (JObject)design["Customize"]!;
        return ((SubRace)ReadCustomize(customize, CustomizeIndex.Clan), ReadCustomize(customize, CustomizeIndex.Gender) == 1);
    }

    private static GenderRace GetGenderRace(JObject design)
    {
        var (clan, female) = GetClan(design);
        var result = GetGenderRace(clan, female);
        return result == GenderRace.Unknown
            ? throw new InvalidDataException("The snapshot does not say which race it is.")
            : result;
    }

    public static GenderRace GetGenderRace(SubRace clan, bool female)
        => Names.CombinedRace(female ? Gender.Female : Gender.Male, clan switch
        {
            SubRace.Midlander => ModelRace.Midlander,
            SubRace.Highlander => ModelRace.Highlander,
            SubRace.Wildwood or SubRace.Duskwight => ModelRace.Elezen,
            SubRace.Plainsfolk or SubRace.Dunesfolk => ModelRace.Lalafell,
            SubRace.SeekerOfTheSun or SubRace.KeeperOfTheMoon => ModelRace.Miqote,
            SubRace.Seawolf or SubRace.Hellsguard => ModelRace.Roegadyn,
            SubRace.Raen or SubRace.Xaela => ModelRace.AuRa,
            SubRace.Helion or SubRace.Lost => ModelRace.Hrothgar,
            SubRace.Rava or SubRace.Veena => ModelRace.Viera,
            _ => ModelRace.Unknown
        });

    private static string GetHairModelPath(GenderRace race, PrimaryId id)
        => GamePaths.Mdl.Customization(race, BodySlot.Hair, id, CustomizationType.Hair);

    // Models, but also materials and textures, since a mod may only change how an unmodded model looks.
    [GeneratedRegex(
        @"^chara/(equipment/e|accessory/a)(?<id>\d{4})/(model|material|texture)/(.*/)?[^/]*c\d{4}[ea]\k<id>_(?<slot>[a-z]{3})[_.][^/]*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearFileRegex();

    [GeneratedRegex(@"^/mt_c\d{4}b\d{4}_", RegexOptions.IgnoreCase)]
    private static partial Regex SkinMaterialNameRegex();

    [GeneratedRegex(@"^/mt_c\d{4}h\d{4}_", RegexOptions.IgnoreCase)]
    private static partial Regex HairMaterialRegex();

    [GeneratedRegex(
        @"^chara/human/c(?<race>\d{4})/obj/body/b(?<body>\d{4})/material/(?<folder>(v\d{4}/)?)mt_c\k<race>b\k<body>_(?<suffix>.+)\.mtrl$",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkinMaterialRegex();
}
