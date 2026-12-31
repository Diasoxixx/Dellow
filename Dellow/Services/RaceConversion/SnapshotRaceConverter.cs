using Dellow.Features.Pmp;
using Dellow.Services.Bodies;
using Dellow.Services.ModelViewer;
using System.Buffers.Binary;
using System.Text.RegularExpressions;
using Dellow.Services.LookTools;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.Collections.Cache;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

/// <param name="Clan"> The clan to convert to. Ignored if there is a wearer. </param>
/// <param name="Female"> The gender to convert to. Ignored if there is a wearer. </param>
/// <param name="WearerPath"> A snapshot of the character that gets the look, or null for a new face. </param>
/// <param name="Parts"> What to convert. The rest stays as the wearer has it, or as the game shows it on a new face. </param>
/// <param name="HairSlot"> The hairstyle of the new race that the hair replaces, or null to pick one automatically. </param>
/// <param name="Refine"> Whether to fit hair, and gear between genders, with unmodded models as examples. </param>
/// <param name="TailSlot"> The tail of the new race that the tail replaces, or null to pick one automatically. </param>
/// <param name="Hair"> Changes to the reshaped hair, or null for none. </param>
/// <param name="Tail"> Changes to the reshaped tail, or null for none. </param>
/// <param name="KeepEars"> Whether the hair and tail of a Miqo'te keep their cat ears on other races. </param>
/// <param name="OwnGear"> Whether to reshape gear of another race even if the game can fit it to the new one on its own. </param>
public sealed record RaceConversionOptions(SubRace Clan, bool Female, string? WearerPath, RaceConversionParts Parts,
    ushort? HairSlot = null, ushort? TailSlot = null, bool Refine = true, PartAdjustment? Hair = null,
    PartAdjustment? Tail = null, bool KeepEars = true, bool OwnGear = false);

/// <summary> The parts of a look that can be put on another character. </summary>
[Flags]
public enum RaceConversionParts
{
    None = 0,
    Hair = 1,
    Tail = 2,
    Head = 4,
    Body = 8,
    Hands = 16,
    Legs = 32,
    Feet = 64,
    Weapons = 128,
    Accessories = 256,

    /// <summary> Emotes, poses and the like. The character keeps its own ones, if it has some. </summary>
    Animations = 512,

    /// <summary> The color and shape of the eyes. The converter does not know these three, only the outfit lab does. </summary>
    Eyes = 1024,

    /// <summary> Lipstick, face paint and what a mod paints on the face. </summary>
    Makeup = 2048,

    /// <summary> What a mod paints on the body. </summary>
    Tattoos = 4096,
    Paint = Eyes | Makeup | Tattoos,
    Gear = Head | Body | Hands | Legs | Feet | Weapons,
    Outfit = Gear | Accessories
}

/// <param name="ReshapedCount"> Models that were reshaped. </param>
/// <param name="ReusedCount"> Gear that the game can fit to the new race on its own once it is told to. </param>
/// <param name="RefinedCount"> Reshaped models that were also fitted with unmodded models as examples. </param>
/// <param name="Problems"> The models that could not be converted, and why. </param>
public sealed record RaceConversionResult(int MissingFileCount, int ReshapedCount, int ReusedCount, int RefinedCount,
    IReadOnlyList<string> Problems);

/// <summary>
/// Creates a snapshot that shows the hair, tail and gear of another one on a different race. Mods made for one race replace
/// files that only this race uses, so the models are reshaped and put where the game looks for the new race.
/// </summary>
public sealed partial class SnapshotRaceConverter
{
    private const int MaximumTailCount = 8;
    private const ushort SecondClanOffset = 100;
    private const int FurPatternCount = 5;

    private readonly GameRaceData _game;
    private readonly Look _source;
    private readonly LookFiles _sourceFiles;
    private readonly LookFiles _originalFiles;
    private readonly GenderRace _from;
    private readonly GenderRace _to;
    private readonly PbdFile _deformers;
    private const RaceConversionParts BodyParts = RaceConversionParts.Body | RaceConversionParts.Hands | RaceConversionParts.Legs | RaceConversionParts.Feet;

    private readonly RacialModelDeformer _deformer;

    private readonly Look? _wearer;
    private readonly JObject _design;
    private Dictionary<string, string> _files;
    private Dictionary<string, string> _swaps;
    private MetaDictionary _manipulations;
    private readonly NewFiles _newFiles;
    private readonly List<string> _problems = [];
    private int _reshapedCount;
    private int _reusedCount;
    private int _refinedCount;
    private bool _refine;
    // Whether the cat ears of a Miqo'te are taken out for another race.
    private bool _removesEars;
    private bool _ownGear;
    private PartAdjustment _hairAdjustment = PartAdjustment.None;
    private PartAdjustment _tailAdjustment = PartAdjustment.None;
    // The Customize+ profile of the look if the result does not have it, or an empty text.
    private string _lostProfile = string.Empty;
    // Who will wear the tail, if that is not in the result.
    private TailSize.Owner? _tailOwner;
    private readonly Dictionary<EquipSlot, ExampleFitter?> _gearFitters = [];

    private SnapshotRaceConverter(GameRaceData game, Look source, Look? wearer, SubRace clan, bool female,
        RaceConversionParts parts, NewFiles newFiles)
    {
        _game = game;
        _newFiles = newFiles;
        _source = source;
        _wearer = wearer;
        _sourceFiles = _originalFiles = new LookFiles(game, source);
        _from = GetGenderRace(source.Design);
        _to = GetGenderRace(clan, female);
        _deformers = _originalFiles.ReadDeformers();
        _deformer = new RacialModelDeformer(_deformers, _from, _to);
        if (wearer == null)
        {
            _design = (JObject)source.Design.DeepClone();
            _files = new Dictionary<string, string>(source.Files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(source.Swaps, StringComparer.OrdinalIgnoreCase);
            _manipulations = source.Manipulations.Clone();
            SetRace(clan, female);
        }
        else if ((parts & RaceConversionParts.Outfit) != 0)
        {
            (var look, _source) = SnapshotMixer.PutOn(game, source, wearer, parts, _newFiles, true);
            _sourceFiles = new LookFiles(game, _source);
            _design = look.Design;
            _files = look.Files;
            _swaps = look.Swaps;
            _manipulations = look.Manipulations;
        }
        else
        {
            _design = (JObject)wearer.Design.DeepClone();
            _files = new Dictionary<string, string>(wearer.Files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(wearer.Swaps, StringComparer.OrdinalIgnoreCase);
            _manipulations = wearer.Manipulations.Clone();
        }
    }

    /// <param name="version"> One of the looks that the source has saved, or null for the newest one. </param>
    public static async Task<RaceConversionResult> CreateAsync(GameRaceData game, string workingDirectory,
        string sourcePath, string name, RaceConversionOptions options, SkeletonLibrary? skeletons = null,
        Action<float>? progress = null, GlamourerHistoryEntry? version = null)
    {
        const float convertPart = 0.7f;
        var read = await SnapshotMixer.ReadCompleteLookAsync(sourcePath, version).ConfigureAwait(false);
        // Looks only have the skin that their gear shows. Without the rest, the new race would have the body of the game where gear
        // is taken off, and mods for the old race are often no help for the new one.
        if (options.WearerPath == null && (options.Parts & BodyParts) != 0 && LookCompleter.Shared is { } completer)
        {
                await completer.AddBodyAsync(sourcePath, version, read.Files, read.Manipulations, isShared: true).ConfigureAwait(false);
            // Otherwise, the settings can lead to a model that is not there instead of the body.
            GearSettings.RemoveMissingModels(read.Manipulations, new LookFiles(game, read).HasContent);
        }

        var source = AddModelSettings(game, read);
        var wearer = options.WearerPath == null
            ? null
            : AddModelSettings(game, await SnapshotMixer.ReadCompleteLookAsync(options.WearerPath).ConfigureAwait(false));
        var (clan, female) = wearer == null ? (options.Clan, options.Female) : GetClan(wearer.Design);
        if (GetGenderRace(source.Design) == GetGenderRace(clan, female))
            throw new InvalidOperationException(
                "Both looks already have the same race and gender. Use mix and match to combine them.");

        var newFiles = new NewFiles();
        var converter = Convert(game, source, wearer, options, newFiles, skeletons,
            value => progress?.Invoke(value * convertPart), lostProfile: GetLostProfile(source, wearer));
        if (!GlamourerDesignUtil.TryEncodeDesignJson(converter._design, out var design))
            throw new InvalidDataException("The converted Glamourer look could not be saved.");

        var description = $"Converted from {Path.GetFileName(sourcePath)}"
                          + (wearer == null ? string.Empty : $", worn by {Path.GetFileName(options.WearerPath)}");
        var written = SnapshotMixer.WriteSnapshot(workingDirectory, name, description, design, converter._files,
            converter._swaps, converter._manipulations, wearer == null ? source.CustomizePlus : wearer.CustomizePlus,
            wearer == null ? [source.Paths] : [source.Paths, wearer.Paths], newFiles,
            value => progress?.Invoke(convertPart + value * (1f - convertPart)));
        return new RaceConversionResult(written.MissingFileCount, converter._reshapedCount, converter._reusedCount,
            converter._refinedCount, converter._problems);
    }

    /// <summary>
    /// Puts parts of a look on another character without saving the result. Also works if both have the same race, which
    /// leaves the shape as it is.
    /// </summary>
    /// <param name="newFiles"> Gets the changed files by their content hash. </param>
    /// <param name="skeletons"> Where to find the bones that mods add. </param>
    /// <returns> The combined look, and the parts that could not be converted. </returns>
    internal static (Look Result, IReadOnlyList<string> Problems) PutOn(GameRaceData game, Look source, Look wearer,
        RaceConversionParts parts, NewFiles newFiles, SkeletonLibrary? skeletons = null)
    {
        (source, wearer) = (AddModelSettings(game, source), AddModelSettings(game, wearer));
        var isSameRace = GetGenderRace(source.Design) == GetGenderRace(wearer.Design);
        var converter = Convert(game, source, wearer,
            new RaceConversionOptions(default, default, null, parts, Refine: !isSameRace), newFiles, skeletons, null);
        return (wearer with
        {
            Design = converter._design,
            Files = converter._files,
            Swaps = converter._swaps,
            Manipulations = converter._manipulations
        }, converter._problems);
    }

    private static Look AddModelSettings(GameRaceData game, Look look)
        => LookFiles.AddModelSettings(game, look, GetGenderRace(look.Design));

    /// <summary> What Customize+ does in a look that someone else will wear, or nothing if they have their own changes for tails. </summary>
    private static string GetLostProfile(Look source, Look? wearer)
        => wearer == null || TailSize.ChangesTail(CustomizePlusUtil.GetProfileJson(wearer.CustomizePlus))
            ? string.Empty
            : CustomizePlusUtil.GetProfileJson(source.CustomizePlus);

    /// <param name="character"> The look of the character that will wear the parts, if the result is not about them. </param>
    /// <param name="lostProfile"> The Customize+ profile of the look if the result does not have it. </param>
    /// <param name="tailOwner"> Who will wear the tail, if that is not in the result. </param>
    private static SnapshotRaceConverter Convert(GameRaceData game, Look source, Look? wearer,
        RaceConversionOptions options, NewFiles newFiles, SkeletonLibrary? skeletons, Action<float>? progress, Look? character = null,
        string lostProfile = "", TailSize.Owner? tailOwner = null)
    {
        var (clan, female) = wearer == null ? (options.Clan, options.Female) : GetClan(wearer.Design);
        var converter = new SnapshotRaceConverter(game, source, wearer, clan, female, options.Parts, newFiles)
        {
            _refine = options.Refine,
            _removesEars = !options.KeepEars && IsMiqote(GetGenderRace(source.Design)) && !IsMiqote(GetGenderRace(clan, female)),
            _ownGear = options.OwnGear,
            _lostProfile = lostProfile,
            _tailOwner = tailOwner,
            _hairAdjustment = options.Hair ?? PartAdjustment.None,
            _tailAdjustment = options.Tail ?? PartAdjustment.None
        };
        converter.ConvertGear(options.Parts, value => progress?.Invoke(value));
        if (wearer == null || (options.Parts & RaceConversionParts.Outfit) != 0)
            converter.ConvertSkin(wearer != null);
        if (wearer == null)
            converter.ConvertBodyModels();
        if (options.Parts.HasFlag(RaceConversionParts.Hair))
            converter.ConvertHair(clan, female, wearer != null, options.HairSlot);
        else if (wearer == null)
            converter.PickHairstyle(clan, female);
        if (options.Parts.HasFlag(RaceConversionParts.Tail))
            converter.ConvertTail(clan, female, wearer != null, options.TailSlot);
        if ((options.Parts & (RaceConversionParts.Hair | RaceConversionParts.Tail)) != 0)
            converter.RemoveDoubleEars(source, wearer, options.Parts);
        converter.AddMissingEars(source, wearer, options.Parts, clan, female, character);

        var result = converter.CreateResult(wearer);
        if (ExtraBones.Keep(game, skeletons, source, wearer, result, newFiles,
                options.Parts.HasFlag(RaceConversionParts.Animations)) is { } problem)
            converter._problems.Add(problem);
        if (options.Parts.HasFlag(RaceConversionParts.Animations))
            converter.ConvertAnimations(source, new LookFiles(game, result), wearer != null);
        if (wearer == null)
            converter.RemoveLeftovers(clan, female, new LookFiles(game, result));
        // Mods can say that every race has a model of its own, but the look only had the one of the old race.
        GearSettings.RemoveMissingModels(converter._manipulations, new LookFiles(game, result).HasContent);
        return converter;
    }

    /// <summary> The face, the old hair and the like would only make the new look and mods made from it larger. </summary>
    private void RemoveLeftovers(SubRace clan, bool female, LookFiles result)
    {
        // The second clan of some races has faces and tails with numbers of their own.
        const int maximumFaceCount = 8;
        try
        {
            var models = GetHairSlots(_game, clan, female).Select(id => GetHairModelPath(_to, new PrimaryId(id)))
                .Concat(Enumerable.Range(1, maximumFaceCount).SelectMany(id => GetTailIds((byte)id))
                    .SelectMany(id => new[]
                    {
                        GamePaths.Mdl.Customization(_to, BodySlot.Face, id, CustomizationType.Face), GetTailModelPath(_to, id)
                    }));
            var removed = RaceLeftovers.Remove(_files, _swaps, _manipulations, _to, result.Read, result.ReadModelNames,
                (id, slot) => result.FindGearRace(_to, id, slot), models);
            PluginLog.Debug($"Removed {removed.Count} files that only {_from} uses.");
        }
        catch (Exception ex)
        {
            // They do no harm, so the look is still fine with them.
            PluginLog.Warning($"Could not remove what only {_from} uses: {ex}");
        }
    }

    /// <summary> The look as it is so far. Changes to its files are changes to this one. </summary>
    private Look CreateResult(Look? wearer)
        => _source with
        {
            Design = _design,
            Files = _files,
            Swaps = _swaps,
            Manipulations = _manipulations,
            NewFiles = _newFiles,
            OtherPaths = wearer == null ? _source.OtherPaths : [.. _source.OtherPaths, wearer.Paths, .. wearer.OtherPaths]
        };

    /// <summary> Whether a race has a tail. The bones of the tail are part of its skeleton, so others cannot get one. </summary>
    public static bool HasTail(SubRace clan)
        => GetGenderRace(clan, false) is GenderRace.MiqoteMale or GenderRace.AuRaMale or GenderRace.HrothgarMale;

    private void ConvertGear(RaceConversionParts parts, Action<float> progress)
    {
        var models = _source.Files.Keys.Concat(_source.Swaps.Keys)
            .Select(path => GearFileRegex().Match(path))
            .Where(match => match.Success)
            .Select(match => (Id: new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture)),
                Slot: Names.SuffixToEquipSlot.GetValueOrDefault(match.Groups["slot"].Value.ToLowerInvariant())))
            .Where(model => model.Slot != EquipSlot.Unknown && parts.HasFlag(SnapshotMixer.GetPart(model.Slot)))
            .Distinct()
            .ToArray();

        foreach (var (id, slot) in models.WithProgress(progress))
        {
            var used = FindGearRace(_from, id, slot);
            var next = FindGearRace(_to, id, slot);
            var path = GamePaths.Mdl.Gear(id, used, slot);
            if (slot == EquipSlot.Head && IsModded(path))
                KeepHat(id);
            // Models that only got other materials for the wearer are still the ones of the game.
            if (_originalFiles.IsModded(path))
                ConvertGearModel(id, slot, used, next, path);
            else if (used != next && IsRetextured(path, GamePaths.Mdl.Gear(id, next, slot)))
                ShowGearModel(id, slot, used, path);
        }

        foreach (var slot in Names.SuffixToEquipSlot.Values.Where(slot => parts.HasFlag(SnapshotMixer.GetPart(slot))))
            if (GetWornGear(slot) is { Id: > 0 } id && !models.Contains((id, slot)))
                KeepWornGear(id, slot);
        if (parts.HasFlag(RaceConversionParts.Head))
            KeepWornHat();

        // Unknown means that it applies to all slots.
        AddRaceConditions(slot => slot is not (HumanSlot.Hair or HumanSlot.Face or HumanSlot.Ear)
                                  && (parts & (slot == HumanSlot.Unknown
                                      ? RaceConversionParts.Outfit
                                      : SnapshotMixer.GetPart(slot))) != 0, id => id);
        KeepGearParts(parts);
    }

    /// <summary>
    /// Settings can be for all pieces at once, or only for one race. So neither those of the other look nor the ones for the
    /// new race must show or hide other parts of the gear than before.
    /// </summary>
    private void KeepGearParts(RaceConversionParts parts)
    {
        var files = new LookFiles(_game, CreateResult(_wearer));
        foreach (var path in _files.Keys.Concat(_swaps.Keys).ToArray())
        {
            if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || GearModel.Parse(path) is not { IsWeapon: false } gear)
                continue;

            var shown = files.FindGearRace(_to, gear.Id, gear.Slot);
            var isConverted = parts.HasFlag(SnapshotMixer.GetPart(gear.Slot))
                              && (_wearer == null || gear.Id.Id != 0 || !SnapshotMixer.KeepsOwnBody(_game, _source, _wearer, gear.Slot, true));
            if (!string.Equals(path, GamePaths.Mdl.Gear(gear.Id, shown, gear.Slot), StringComparison.OrdinalIgnoreCase)
                || (!isConverted && _wearer == null))
                continue;

            var look = isConverted ? _source : _wearer!;
            // A mod can have a model for the new race, and settings that go with it.
            var race = isConverted && (shown == FindGearRace(_from, gear.Id, gear.Slot) || !_originalFiles.IsModded(path)) ? _from : _to;
            try
            {
                if (files.ReadModelNames(path) is { } model)
                    KeepParts(model, look.Manipulations, gear.Slot.ToHumanSlot(), race, gear.Id, gear.Id);
            }
            catch (Exception ex)
            {
                // Damaged models have no parts to show.
                PluginLog.Verbose($"The parts of '{path}' could not be read: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Body mods can also change the models of the body itself, which close the gaps between the pieces of the gear. The game
    /// looks for these in the folder of the race.
    /// </summary>
    private void ConvertBodyModels()
    {
        foreach (var path in _source.Files.Keys.Concat(_source.Swaps.Keys).ToArray())
        {
            if (BodyModelRegex().Match(path) is not { Success: true } match || !match.Groups["race"].Value.Equals(_from.ToRaceCode(), StringComparison.Ordinal))
                continue;

            var target = BodyRaceRegex().Replace(path, $"c{_to.ToRaceCode()}$1");
            // Nothing would show it if the new race has no such model.
            if (IsModded(target) || (_game.FileExists(path) && !_game.FileExists(target)))
                continue;

            var slot = Names.SuffixToEquipSlot.GetValueOrDefault(match.Groups["slot"].Value.ToLowerInvariant());
            TryConvert("Body", path, () =>
            {
                var model = ReadModel(path);
                _deformer.Apply(model, GetDefaultBone(slot), smooth: IsFemale(_from) != IsFemale(_to) || IsLalafell(_from) != IsLalafell(_to));
                for (var i = 0; i < model.Materials.Length; ++i)
                    if (SkinMaterialNameRegex().IsMatch(model.Materials[i]))
                        model.Materials[i] = BodyRaceRegex().Replace(model.Materials[i], $"c{_to.ToRaceCode()}$1");
                AddModel(target, model, path);
            });
        }
    }

    /// <summary> The model of the gear that the look wears, or zero if there is nothing to see. </summary>
    private PrimaryId GetWornGear(EquipSlot slot)
        => GetWornGear(_game, _source, slot);

    internal static PrimaryId GetWornGear(GameRaceData game, Look look, EquipSlot slot)
        => look.Design["Equipment"]?[slot.ToString()]?["ItemId"] is JValue { Type: JTokenType.Integer } value
           && ulong.TryParse(value.ToString(CultureInfo.InvariantCulture), out var item)
            ? game.GetGearModel(new CustomItemId(item))
            : default;

    /// <summary>
    /// Some unmodded gear only has models for one gender or race, such as dresses for women. The game shows nothing on
    /// all others.
    /// </summary>
    private void KeepWornGear(PrimaryId id, EquipSlot slot)
    {
        var used = FindGearRace(_from, id, slot);
        var path = GamePaths.Mdl.Gear(id, used, slot);
        if (_sourceFiles.HasContent(path) && !_sourceFiles.HasContent(GamePaths.Mdl.Gear(id, FindGearRace(_to, id, slot), slot)))
            ShowGearModel(id, slot, used, path);
    }

    /// <summary> The one that is worn does not have to be modded. </summary>
    private void KeepWornHat()
    {
        if (GetWornGear(EquipSlot.Head) is { Id: > 0 } id)
            KeepHat(id, true);
    }

    /// <summary> The game does not show most hats on Viera and Hrothgar, but the result should look like the original. </summary>
    private void KeepHat(PrimaryId id, bool isWorn = false)
    {
        var isShown = IsHatShown(_from, id);
        if (isShown == IsHatShown(_to, id))
            return;

        if (!isShown)
        {
            if (isWorn && _design["Equipment"] is JObject equipment)
                equipment["Hat"] = new JObject { ["Show"] = false, ["Apply"] = true };
            return;
        }

        var identifier = new EqpIdentifier(id, EquipSlot.Head);
        var next = new EqpEntryInternal(_sourceFiles.GetEqp(id, EquipSlot.Head) | GetHatRule(_to).Flag, EquipSlot.Head);
        if (!_manipulations.TryAdd(identifier, next))
            _manipulations.Update(identifier, next);
    }

    private bool IsHatShown(GenderRace race, PrimaryId id)
    {
        var (flag, exception) = GetHatRule(race);
        return flag == default || _sourceFiles.GetEqp(id, EquipSlot.Head).HasFlag(flag)
                               || _source.Manipulations.GlobalEqp.Any(item => item.Type == exception);
    }

    /// <summary> What has to be set for a hat to be shown on a race, and what mods can set to show all of them. </summary>
    internal static (EqpEntry Flag, GlobalEqpType Exception) GetHatRule(GenderRace race)
        => race switch
        {
            GenderRace.VieraMale or GenderRace.VieraFemale => (EqpEntry.HeadShowVieraHat, GlobalEqpType.DoNotHideVieraHats),
            GenderRace.HrothgarMale or GenderRace.HrothgarFemale => (EqpEntry.HeadShowHrothgarHat, GlobalEqpType.DoNotHideHrothgarHats),
            _ => default
        };

    /// <summary> The race whose model is shown, following the rules of the game and the settings of the mods. </summary>
    private GenderRace FindGearRace(GenderRace race, PrimaryId id, EquipSlot slot)
        => _sourceFiles.FindGearRace(race, id, slot);

    private void ConvertGearModel(PrimaryId id, EquipSlot slot, GenderRace used, GenderRace next, string path)
    {
        // The mod may also come with its own model for the new race, which is better than any conversion. The outfit can have
        // more models by now, which only are the ones of the game with other materials.
        if (used != next && _originalFiles.HasModdedContent(GamePaths.Mdl.Gear(id, next, slot)))
            return;

        if (used != next || (_ownGear && used != _to))
            ShowGearModel(id, slot, used, path);
        CopyGearSkeleton(id, slot, used);
    }

    private void ShowGearModel(PrimaryId id, EquipSlot slot, GenderRace used, string path)
    {
        // The game can fit gear of male characters to female ones, but only with the bones.
        var canRefine = IsFemale(used) == IsFemale(_from) && GetGearFitter(slot) != null;
        var canReuse = used == GenderRace.MidlanderMale || used == _to.Fallback();
        // The game may still be able to show a model that could not be reshaped here.
        if ((!canRefine && canReuse && !_ownGear)
            || (!TryConvert(slot.ToName(), path, () => ReshapeGear(id, slot, used, path)) && canReuse && _sourceFiles.HasContent(path)))
            ReuseGear(id, slot, used);
    }

    /// <summary> Whether the unmodded model shows materials that the one of the new race does not have, if there is one. </summary>
    private bool IsRetextured(string path, string newPath)
    {
        try
        {
            if (Read(path) is not { } data)
                return false;
            // Gear for one gender or race has no other models, so the game would show nothing.
            return Read(newPath) is not { } newData
                   || new MdlFile(data).Materials.Except(new MdlFile(newData).Materials)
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
        var bone = GetDefaultBone(slot);
        if (IsFemale(used) == IsFemale(_from) && GetGearFitter(slot) is { } fitter)
        {
            // Both genders meet at the Midlanders, who have the most gear to learn from.
            var (from, to) = (GetMidlander(used), GetMidlander(_to));
            new RacialModelDeformer(_deformers, used, from).Apply(model, bone, smooth: true);
            new RacialModelDeformer(_deformers, from, to).Apply(model, bone, null, fitter, true);
            new RacialModelDeformer(_deformers, to, _to).Apply(model, bone, smooth: true);
            ++_refinedCount;
        }
        else
        {
            var deformer = used == _from
                ? _deformer
                : new RacialModelDeformer(_deformers, used, _to);
            // The bones of a Lalafell are about as far from those of all others as the ones of the other gender.
            deformer.Apply(model, bone, smooth: IsFemale(used) != IsFemale(_to) || IsLalafell(used) != IsLalafell(_to));
        }

        AddModel(GamePaths.Mdl.Gear(id, _to, slot), model, path);
        if (_to != GenderRace.MidlanderMale)
            Set(new EqdpIdentifier(id, slot, _to), new EqdpEntryInternal(true, true));

        if (GetSkeletonType(slot) is not { } type)
            return;

        // The unmodded skeleton of the same gear already has the right proportions, if the new race has it.
        var skeleton = GetEst(new EstIdentifier(id, type, used));
        if (skeleton == EstEntry.Zero && (used == GenderRace.MidlanderMale || used == _to.Fallback()))
            return;

        Set(new EstIdentifier(id, type, _to), skeleton);
        if (skeleton != EstEntry.Zero && !_game.FileExists(GamePaths.Sklb.Customization(_to, type.ToSuffix(), skeleton.AsId)))
            CopySkeleton(type, used, skeleton);
    }

    internal static string GetDefaultBone(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head or EquipSlot.Ears => "j_kao",
            EquipSlot.Neck => "j_kubi",
            EquipSlot.Body => "j_sebo_b",
            _ => "j_kosi"
        };

    /// <summary> Learns how gear changes between male and female characters. Null if the gender stays the same. </summary>
    private ExampleFitter? GetGearFitter(EquipSlot slot)
    {
        const int lastExampleId = 600;
        const int maximumExampleCount = 12;
        // The examples are for adults, so they say nothing about Lalafell.
        if (!_refine || IsFemale(_from) == IsFemale(_to) || IsLalafell(_from) || IsLalafell(_to)
                     || slot is not (EquipSlot.Body or EquipSlot.Hands or EquipSlot.Legs or EquipSlot.Feet))
            return null;

        if (!_gearFitters.TryGetValue(slot, out var fitter))
        {
            var (from, to) = (GetMidlander(_from), GetMidlander(_to));
            _gearFitters[slot] = fitter = CreateFitter(Enumerable.Range(1, lastExampleId)
                    .Select(id => new PrimaryId((ushort)id))
                    .Select(id => (GamePaths.Mdl.Gear(id, from, slot), GamePaths.Mdl.Gear(id, to, slot))),
                new RacialModelDeformer(_deformers, from, to), GetDefaultBone(slot), maximumExampleCount);
        }

        return fitter;
    }

    private static bool IsFemale(GenderRace race)
        => race.Split().Item1 is Gender.Female or Gender.FemaleNpc;

    private static bool IsLalafell(GenderRace race)
        => race is GenderRace.LalafellMale or GenderRace.LalafellFemale;

    private static bool IsHrothgar(GenderRace race)
        => race is GenderRace.HrothgarMale or GenderRace.HrothgarFemale;

    private static bool IsMiqote(GenderRace race)
        => race is GenderRace.MiqoteMale or GenderRace.MiqoteFemale;

    private static bool HasOwnBody(GenderRace race)
        => IsLalafell(race) || race == GenderRace.HrothgarMale;

    private static GenderRace GetMidlander(GenderRace race)
        => IsFemale(race) ? GenderRace.MidlanderFemale : GenderRace.MidlanderMale;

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

    internal static EstType? GetSkeletonType(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head => EstType.Head,
            EquipSlot.Body => EstType.Body,
            _ => null
        };

    /// <summary> Every race can pick other hairstyles, so a new face needs one that exists. </summary>
    private void PickHairstyle(SubRace clan, bool female)
    {
        var customize = (JObject)_design["Customize"]!;
        var id = FindHairstyle(clan, female, new PrimaryId(ReadCustomize(customize, CustomizeIndex.Hairstyle)));
        WriteCustomize(customize, CustomizeIndex.Hairstyle, (byte)id.Id);
    }

    private void ConvertHair(SubRace clan, bool female, bool hasWearer, ushort? slot)
    {
        var sourceCustomize = (JObject)_source.Design["Customize"]!;
        var sourceId = new PrimaryId(ReadCustomize(sourceCustomize, CustomizeIndex.Hairstyle));
        var id = slot is { } value && GetHairSlots(_game, clan, female).Contains(value)
            ? new PrimaryId(value)
            : FindHairstyle(clan, female, sourceId);
        var path = GetHairModelPath(_from, sourceId);
        // The wearer keeps their own hair if this fails, but a new face needs one that exists.
        if (!TryConvertOrRestore("Hair", path, () => ReshapeHair(sourceId, id, path, hasWearer)) && hasWearer)
            return;

        var customize = (JObject)_design["Customize"]!;
        WriteCustomize(customize, CustomizeIndex.Hairstyle, (byte)id.Id);
        foreach (var index in new[] { CustomizeIndex.Highlights, CustomizeIndex.HairColor, CustomizeIndex.HighlightsColor })
            if (sourceCustomize[index.ToString()] is { } color)
                customize[index.ToString()] = color.DeepClone();
        // The advanced colors replace the normal ones, so those of the wearer must not stay.
        if (_design["Parameters"] is not JObject parameters)
            _design["Parameters"] = parameters = [];
        foreach (var key in new[] { "HairDiffuse", "HairSpecular", "HairHighlight" })
        {
            parameters.Remove(key);
            if (_source.Design["Parameters"]?[key] is { } color)
                parameters[key] = color.DeepClone();
        }

        KeepColor(clan, female, CustomizeIndex.HairColor, "HairDiffuse");
    }

    /// <summary>
    /// The number of a color stands for another color on each clan, so this finds the one that looks like the original.
    /// </summary>
    /// <param name="parameterKey"> The advanced color that shows the original one if the clan has nothing like it. </param>
    private void KeepColor(SubRace clan, bool female, CustomizeIndex index, string? parameterKey)
    {
        const float visibleDifference = 0.02f;
        var sourceCustomize = (JObject)_source.Design["Customize"]!;
        var number = ReadCustomize(sourceCustomize, index);
        try
        {
            var (sourceClan, sourceFemale) = GetClan(_source.Design);
            var isHair = index == CustomizeIndex.HairColor;
            var sourceColors = _game.GetColors(sourceClan, sourceFemale, isHair);
            if (number >= sourceColors.Length)
                return;

            var original = sourceColors[number];
            var colors = _game.GetColors(clan, female, isHair);
            var closest = Enumerable.Range(0, colors.Length)
                .MinBy(i => (Vector3.Distance(colors[i], original), Math.Abs(i - number)));
            WriteCustomize((JObject)_design["Customize"]!, index, (byte)closest);
            if (parameterKey == null || Vector3.Distance(colors[closest], original) <= visibleDifference)
                return;

            // Looks also store the exact color, but only use it if it was changed. Not all of them have a valid one.
            if (_design["Parameters"]?[parameterKey] is JObject exact && exact["Apply"]?.Value<bool>() == false
                && IsColor(exact, original))
                exact["Apply"] = true;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not compare the colors of {_from} and {_to}: {ex}");
        }

        return;

        // The game works with squared colors, and it depends on the version which of the two is stored.
        static bool IsColor(JObject value, Vector3 color)
        {
            if (value["Red"] is not { } red || value["Green"] is not { } green || value["Blue"] is not { } blue)
                return false;

            var stored = new Vector3(red.Value<float>(), green.Value<float>(), blue.Value<float>());
            return Vector3.Distance(stored, color) < visibleDifference
                   || Vector3.Distance(stored, color * color) < visibleDifference
                   || Vector3.Distance(stored * stored, color) < visibleDifference;
        }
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

        var isChanged = _removesEars && TailEars.RemoveFrom(model);
        if (hasOwnVersion && !isChanged && _hairAdjustment == PartAdjustment.None)
        {
            CopyPath(target, target);
        }
        else
        {
            var fitter = _refine && !hasOwnVersion ? CreateHairFitter() : null;
            if (!hasOwnVersion)
                _deformer.Apply(model, "j_kao", null, fitter);
            if (fitter != null)
                ++_refinedCount;
            _hairAdjustment.Apply(model, "j_kao");
            AddModel(target, model, hasOwnVersion ? target : path);
        }

        var skeleton = GetEst(new EstIdentifier(sourceId, EstType.Hair, race));
        Set(new EstIdentifier(id, EstType.Hair, _to), skeleton);
        if (skeleton != EstEntry.Zero)
            CopySkeleton(EstType.Hair, race, skeleton);
        AddRaceConditions(slot => slot is HumanSlot.Hair, original => original == sourceId ? id : original);
        KeepParts(model, _source.Manipulations, HumanSlot.Hair, race, sourceId, id);
        if (!hasOwnVersion)
            _reshapedHair = (id, materials);
    }

    /// <summary>
    /// Mods use the same names for the parts of different hairstyles and tails, and settings can be for all slots at once. So
    /// what is left of the wearer, or meant for the replaced one, must not show or hide other parts than in the original.
    /// </summary>
    /// <param name="source"> The settings that show the model as it should be. </param>
    private void KeepParts(MdlFile model, MetaDictionary source, HumanSlot slot, GenderRace race, PrimaryId sourceId, PrimaryId id)
        => KeepParts(model, source, slot, race, sourceId, _manipulations, _to, id);

    /// <param name="target"> The settings to change, for someone of the race <paramref name="targetRace"/> who has the model at the number <paramref name="id"/>. </param>
    internal static void KeepParts(MdlFile model, MetaDictionary source, HumanSlot slot, GenderRace race, PrimaryId sourceId,
        MetaDictionary target, GenderRace targetRace, PrimaryId id)
    {
        foreach (var name in model.Attributes)
        {
            if (!ShapeAttributeString.TryRead(name, out var attribute) || !attribute.ValidateCustomAttributeString())
                continue;

            var isShown = IsShown(source, attribute, slot, sourceId, race);
            var identifier = new AtrIdentifier(slot, id, attribute, targetRace);
            if (isShown != IsShown(target, attribute, slot, id, targetRace) && !target.TryAdd(identifier, new AtrEntry(isShown)))
                target.Update(identifier, new AtrEntry(isShown));
        }

        foreach (var name in model.Shapes.Select(shape => shape.ShapeName))
        {
            if (!ShapeAttributeString.TryRead(name, out var shape) || !shape.ValidateCustomShapeString())
                continue;

            // Shapes that connect two pieces are also on by themselves if both have them, unless something turns them off.
            var isConnector = shape.IsWrist() || shape.IsWaist() || shape.IsAnkle();
            foreach (var condition in Enum.GetValues<ShapeConnectorCondition>())
            {
                var identifier = new ShpIdentifier(slot, id, shape, condition, targetRace);
                if (!identifier.Validate())
                    continue;

                var isOn = IsOn(source, sourceId, race, condition);
                if (isConnector && condition == ShapeConnectorCondition.None && isOn == null)
                    foreach (var key in target.Shp.Keys.Where(key => key.Shape == shape && key.ConnectorCondition == condition && key.Slot == slot
                                 && key.Id == id && key.GenderRaceCondition is var other && (other == targetRace || other == GenderRace.Unknown)).ToArray())
                        target.Remove(key);

                var current = IsOn(target, id, targetRace, condition);
                var isSame = isConnector && condition == ShapeConnectorCondition.None && isOn != null
                    ? isOn == current
                    : (isOn ?? false) == (current ?? false);
                if (!isSame && !target.TryAdd(identifier, new ShpEntry(isOn ?? false)))
                    target.Update(identifier, new ShpEntry(isOn ?? false));
            }

            continue;

            bool? IsOn(MetaDictionary manipulations, PrimaryId part, GenderRace partRace, ShapeConnectorCondition condition)
            {
                var entries = new ShapeAttributeHashSet();
                foreach (var (item, entry) in manipulations.Shp)
                    if (item.Shape == shape && item.ConnectorCondition == condition)
                        entries.TrySet(item.Slot, item.Id, item.GenderRaceCondition, entry.Value, out _);
                return entries.CheckEntry(slot, part, partRace);
            }
        }
    }

    /// <summary> Whether a look shows the parts of its hair, face or tail that have an attribute. </summary>
    private static bool IsShown(Look look, string name, HumanSlot slot, PrimaryId id, GenderRace race)
    {
        if (slot == HumanSlot.Face && CharacterAppearance.IsFeatureHidden(name,
                index => ReadCustomize((JObject)look.Design["Customize"]!, index)))
            return false;
        return IsShown(look.Manipulations, name, slot, id, race);
    }

    /// <summary> Whether the settings of mods show a part with this attribute. The ones of the game itself are always shown. </summary>
    internal static bool IsShown(MetaDictionary manipulations, string name, HumanSlot slot, PrimaryId id, GenderRace race)
        => !ShapeAttributeString.TryRead(name, out var attribute) || !attribute.ValidateCustomAttributeString()
                                                                  || IsShown(manipulations, attribute, slot, id, race);

    private static bool IsShown(MetaDictionary manipulations, ShapeAttributeString attribute, HumanSlot slot, PrimaryId id,
        GenderRace race)
    {
        var entries = new ShapeAttributeHashSet();
        foreach (var (item, entry) in manipulations.Atr)
            if (item.Attribute == attribute)
                entries.TrySet(item.Slot, item.Id, item.GenderRaceCondition, entry.Value, out _);
        return entries.CheckEntry(slot, id, race) ?? true;
    }

    /// <summary> The hairstyles that most races share show how hair has to change to fit the head of each race. </summary>
    private ExampleFitter? CreateHairFitter()
    {
        const int firstSharedHairstyle = 101;
        const int maximumExampleCount = 12;
        return CreateFitter(Enumerable.Range(firstSharedHairstyle, 100).Select(id => new PrimaryId((ushort)id))
            .Select(id => (GetHairModelPath(_from, id), GetHairModelPath(_to, id))), _deformer, "j_kao", maximumExampleCount);
    }

    /// <param name="examples"> The paths of models that the old and the new race have. Files that do not exist are skipped. </param>
    private ExampleFitter? CreateFitter(IEnumerable<(string From, string To)> examples, RacialModelDeformer deformer,
        string defaultBone, int maximumExampleCount)
    {
        try
        {
            return ExampleFitter.Create(examples
                .Where(example => _game.FileExists(example.From) && _game.FileExists(example.To))
                .Take(maximumExampleCount)
                .Select(example =>
                {
                    var model = new MdlFile(_game.ReadFile(example.From)!);
                    deformer.Apply(model, defaultBone);
                    return (RacialModelDeformer.ReadVertices(model, false),
                        RacialModelDeformer.ReadVertices(new MdlFile(_game.ReadFile(example.To)!), false));
                }));
        }
        catch (Exception ex)
        {
            // The models still fit about as well as the game would do it.
            PluginLog.Warning($"Could not compare the unmodded models of {_from} and {_to}: {ex}");
            return null;
        }
    }

    /// <summary> Removes what the wearer's mods do to a hairstyle. </summary>
    private void RemoveHair(PrimaryId id)
    {
        RemoveFolder(GetFolder(_to, BodySlot.Hair, id));

        foreach (var shape in _manipulations.Shp.Keys
                     .Where(item => item.Slot == HumanSlot.Hair && (item.Id is not { } value || value == id)).ToArray())
            _manipulations.Remove(shape);
        foreach (var attribute in _manipulations.Atr.Keys
                     .Where(item => item.Slot == HumanSlot.Hair && (item.Id is not { } value || value == id)).ToArray())
            _manipulations.Remove(attribute);
    }

    /// <summary> Hairstyles that every race except for Hrothgar has under the same number. </summary>
    private bool IsSharedHairstyle(PrimaryId id)
    {
        if (id.Id is <= 100 or > 200)
            return false;

        var race = MaterialHandling.GetGameGenderRace(_from, id);
        if (race == MaterialHandling.GetGameGenderRace(_to, id))
            return true;
        if (GetMidlander(_from) != GetMidlander(_to) || IsHrothgar(_from) || IsHrothgar(_to))
            return false;

        // Miqo'te have some of them with ears and materials of their own, which do not show what a mod did to the others.
        var folder = GetFolder(race, BodySlot.Hair, id);
        return !_source.Files.Keys.Concat(_source.Swaps.Keys)
            .Any(path => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> The hairstyles of a race that a converted one can replace. </summary>
    public static IReadOnlyList<ushort> GetHairSlots(GameRaceData game, SubRace clan, bool female)
        => game.GetHairstyles(clan, female)
            .Where(id => id <= byte.MaxValue
                         && game.FileExists(GetHairModelPath(GetGenderRace(clan, female), new PrimaryId(id))))
            .ToArray();

    /// <summary> The tails of a race that a converted one can replace. </summary>
    public static IReadOnlyList<ushort> GetTailSlots(GameRaceData game, SubRace clan, bool female)
        => HasTail(clan)
            ? Enumerable.Range(1, MaximumTailCount).Select(id => (ushort)id)
                .Where(id => GetTailIds((byte)id).Any(tail
                    => game.FileExists(GetTailModelPath(GetGenderRace(clan, female), tail))))
                .ToArray()
            : [];

    /// <summary> Glamourer replaces hairstyles that the race cannot pick, so the converted one has to take the place of one that it can. </summary>
    private PrimaryId FindHairstyle(SubRace clan, bool female, PrimaryId sourceId)
    {
        var options = GetHairSlots(_game, clan, female);
        if (options.Contains(sourceId.Id)
            || (options.Count == 0 && _game.FileExists(GetHairModelPath(_to, sourceId))))
            return sourceId;
        return new PrimaryId(options.Count == 0 ? (ushort)1 : options.Min());
    }

    /// <param name="materials"> The new names that are already in use, and the files that they show. </param>
    /// <param name="look"> The look that has the material, or null for the converted one. </param>
    private string CopyHairMaterial(string fileName, GenderRace race, PrimaryId sourceId, PrimaryId id,
        Dictionary<string, string> materials, Look? look = null)
    {
        // The game replaces the start of the name for hairstyles that races share.
        const int minimumLength = 9;
        if (SnapshotMixer.IsFullPath(fileName))
            return CopyMaterial(fileName, fileName, name => [name], materials, look);
        if (fileName.Length < minimumLength || fileName[0] != '/')
            return fileName;

        var source = FindHairMaterial(look == null ? _sourceFiles : new LookFiles(_game, look), fileName, race, sourceId);
        // Models that stay at their place can also stay as they are, so their names must not change.
        if (look == null && race == _to && sourceId == id)
            return CopyMaterial(source, fileName, _ => [source], materials);

        return CopyMaterial(source, GetHairMaterialName(_to, id, fileName),
            name => [GamePaths.Mtrl.Hair(_to, id, name, out _)], materials, look);
    }

    private string FindHairMaterial(LookFiles files, string fileName, GenderRace race, PrimaryId id)
    {
        // Hair of mods can still have the names of another race or number. The game may load the one of the model instead.
        var paths = new[] { fileName, GetHairMaterialName(race, id, fileName) }
            .Select(name => GamePaths.Mtrl.Hair(race, id, name, out _)).ToArray();
        return paths.FirstOrDefault(files.IsModded) ?? paths.FirstOrDefault(_game.FileExists) ?? paths[0];
    }

    private static string GetHairMaterialName(GenderRace race, PrimaryId id, string fileName)
        => HairMaterialRegex().Replace(fileName,
            $"/mt_c{MaterialHandling.GetGameGenderRace(race, id).ToRaceCode()}h{id.Id:D4}_");

    /// <param name="materials"> The new names that are already in use, and the files that they show. </param>
    /// <param name="look"> The look that has the material, or null for the converted one. </param>
    private string CopyMaterial(string source, string newName, Func<string, IEnumerable<string>> getTargets,
        Dictionary<string, string> materials, Look? look = null)
    {
        // Both looks can have different materials at the same path.
        var key = look == null ? source : $"{source}|{look.Paths.RootPath}";
        look ??= _source;
        // Merged models can have materials that only differ in the part that was replaced.
        for (var i = 2; materials.TryGetValue(newName, out var other) && other != key; ++i)
            newName = Path.ChangeExtension(newName, null).Split("_dellow")[0] + $"_dellow{i}.mtrl";
        materials[newName] = key;
        foreach (var target in getTargets(newName))
            CopyPath(target, source, look);
        GetTextures(look).Keep(source, getTargets(newName).ToArray());
        return newName;
    }

    private LookTextures GetTextures(Look look)
        => new(look, _files, _swaps, _newFiles, _game.ReadFile, _game.FileExists);

    private void ConvertTail(SubRace clan, bool female, bool hasWearer, ushort? slot)
    {
        var sourceClan = GetClan(_source.Design).Clan;
        if (!HasTail(sourceClan))
            return;
        if (!HasTail(clan))
        {
            _problems.Add($"Tail: {clan.ToRace().ToName()} have no tail that it could replace.");
            return;
        }

        var sourceId = FindTail(_source, _from, sourceClan);
        var path = GetTailModelPath(_from, sourceId);
        var customize = (JObject)_design["Customize"]!;
        var shape = slot is { } value && GetTailSlots(_game, clan, female).Contains(value)
            ? (byte)value
            : ReadCustomize(customize, CustomizeIndex.TailShape);
        var ids = GetTailIds(shape)
            .Where(id => _game.FileExists(GetTailModelPath(_to, id))).ToArray();
        if (TryConvertOrRestore("Tail", path, () =>
            {
                if (ids.Length == 0)
                    throw new FileNotFoundException("The new race does not have this tail.");
                foreach (var id in ids)
                    ReshapeTail(sourceId, id, path, hasWearer);
            }))
            WriteCustomize(customize, CustomizeIndex.TailShape, shape);
    }

    // Where tails start inside of the body.
    internal static readonly string[] TailRoots = ["j_kosi", "n_hara", "n_root"];

    private void ReshapeTail(PrimaryId sourceId, PrimaryId id, string path, bool hasWearer)
    {
        var target = GetTailModelPath(_to, id);
        var model = ReadModel(path);
        if (_removesEars)
            TailEars.RemoveFrom(model, true);
        if (_lostProfile.Length > 0)
            TailSize.ApplyCustomizePlus(model, _from, _lostProfile);
        MdlFile? ears = null;
        if (hasWearer)
        {
            // Tails without ears must not take the ones of the wearer away.
            ears = TailEars.HasEars(model, name => IsShown(_source, name, HumanSlot.Ear, sourceId, _from)) ? null : ReadWearerEars();
            RemoveFolder(GetFolder(_to, BodySlot.Tail, id));
            if (HasSecondClanMaterials(_to, id))
                RemoveFolder(GetFolder(_to, BodySlot.Tail, GetSecondClanId(id)));
        }

        var materials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ears != null)
        {
            var wearerId = FindTail(_wearer!, _to, GetClan(_wearer!.Design).Clan);
            CopyTailMaterials(ears, _wearer, _to, wearerId, id, materials);
        }

        CopyTailMaterials(model, null, _from, sourceId, id, materials);
        KeepTailBones(_game, _to, model);
        if (!TailFitter.IsSame(_from, _to))
        {
            // What does not follow the tail moves like everything else on the body.
            var matrices = new Dictionary<string, TransformMatrix>(
                TailFitter.GetMatrices(_from, _to, TailRoots) ?? new Dictionary<string, TransformMatrix>());
            foreach (var (bone, matrix) in TailEars.GetMatrices(model, _deformer))
                matrices[bone] = matrix;
            _deformer.Apply(model, "j_kosi", matrices);
        }

        if (_from != _to)
            TailSize.KeepRaceSize(_game, model, _to, GetTailOwner(_source.Design, _source.Manipulations), _tailOwner ?? GetTailOwner(_design, _manipulations));
        _tailAdjustment.Apply(model, TailFitter.FirstBone, TailFitter.IsTailBone);
        AddModel(target, ears == null ? model : TailEars.Combine(model, ears), path);
        KeepParts(model, _source.Manipulations, HumanSlot.Ear, _from, sourceId, id);
    }

    internal static TailSize.Owner GetTailOwner(JObject design, MetaDictionary changes)
    {
        var (clan, female) = GetClan(design);
        return new TailSize.Owner(changes, clan, female, ReadCustomize((JObject)design["Customize"]!, CustomizeIndex.MuscleMass));
    }

    /// <param name="look"> The look that has the model, or null for the converted one. </param>
    /// <param name="race"> The race of the look. </param>
    /// <param name="sourceId"> The tail that the look has the model at. </param>
    /// <param name="materials"> The new names that are already in use, and the files that they show. </param>
    private void CopyTailMaterials(MdlFile model, Look? look, GenderRace race, PrimaryId sourceId, PrimaryId id,
        Dictionary<string, string> materials)
    {
        for (var i = 0; i < model.Materials.Length; ++i)
        {
            var fileName = model.Materials[i];
            if (SnapshotMixer.IsFullPath(fileName))
                CopyMaterial(fileName, fileName, name => [name], materials, look);
            if (!fileName.StartsWith('/'))
                continue;

            var source = FindTailMaterial(look ?? _source, race, sourceId, fileName);
            var newName = TailMaterialRegex().Replace(fileName, $"/mt_c{_to.ToRaceCode()}t{id.Id:D4}_");
            model.Materials[i] = CopyMaterial(source, newName, name => HasSecondClanMaterials(_to, id)
                ? [.. GetTailMaterialPaths(_to, id, name), GetSecondClanMaterialPath(_to, id, name)]
                : GetTailMaterialPaths(_to, id, name), materials, look);
        }
    }

    /// <summary> The ears that the wearer has in the model of their own tail, or null if there are none. </summary>
    private MdlFile? ReadWearerEars()
    {
        var clan = GetClan(_wearer!.Design).Clan;
        if (!HasTail(clan))
            return null;

        var id = FindTail(_wearer, _to, clan);
        try
        {
            return new LookFiles(_game, _wearer).Read(GetTailModelPath(_to, id)) is { } data
                ? TailEars.TakeFrom(new MdlFile(data), name => IsShown(_wearer, name, HumanSlot.Ear, id, _to))
                : null;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not read the ears of the wearer: {ex}");
            _problems.Add("Tail: the ears of the character could not be kept.");
            return null;
        }
    }

    /// <summary>
    /// Tails with ears of their own go with hair and faces that have none. If the ones of the wearer or a new face do, or a new
    /// hairstyle does, there would be two pairs.
    /// </summary>
    private void RemoveDoubleEars(Look source, Look? wearer, RaceConversionParts parts)
    {
        try
        {
            var result = CreateResult(wearer);
            if (!HasTailEars(result))
                return;

            // The look that the ears are from shows what goes with them.
            var owner = parts.HasFlag(RaceConversionParts.Tail) && !_removesEars && HasTailEars(source) ? source : wearer ?? source;
            var hidesEars = HidesEars(owner.Manipulations);
            foreach (var slot in new[] { BodySlot.Hair, BodySlot.Face })
            {
                // Au Ra have horns on the face. They are no ears and stay.
                if (slot == BodySlot.Face && GetClan(result.Design).Clan is (SubRace.Raen or SubRace.Xaela))
                    continue;

                var path = FindModel(result, slot);
                if (path is not { } shown || (!hidesEars && FindModel(owner, slot) is { } original && HasEars(_game, owner, original.Path,
                        slot == BodySlot.Hair ? HumanSlot.Hair : HumanSlot.Face, original.Id)))
                    continue;
                if (ReadFrom(result, shown.Path) is not { } model || !TailEars.RemoveFrom(model))
                    continue;

                _files[shown.Path] = _newFiles.Add(model.Write(), _files.GetValueOrDefault(shown.Path));
                _swaps.Remove(shown.Path);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not compare the ears of the looks: {ex}");
            _problems.Add("Tail: there may be two pairs of ears.");
        }
    }

    private static bool HidesEars(MetaDictionary manipulations)
        => manipulations.GlobalEqp.Any(item => item.Type == GlobalEqpType.HideMiqoteEars);

    /// <summary> Whether a look shows ears that are in the model of its tail. </summary>
    private bool HasTailEars(Look look)
        => HasTailEars(_game, look);

    private static bool HasTailEars(GameRaceData game, Look look)
    {
        var clan = GetClan(look.Design).Clan;
        var race = GetGenderRace(look.Design);
        if (!HasTail(clan))
            return false;

        var id = FindTail(game, look, race, clan);
        return HasEars(game, look, GetTailModelPath(race, id), HumanSlot.Ear, id);
    }

    private static bool HasEars(GameRaceData game, Look look, string path, HumanSlot slot, PrimaryId id)
        => ReadFrom(game, look, path) is { } model
           && TailEars.HasEars(model, name => IsShown(look, name, slot, id, GetGenderRace(look.Design)));

    private MdlFile? ReadFrom(Look look, string path)
        => ReadFrom(_game, look, path);

    private static MdlFile? ReadFrom(GameRaceData game, Look look, string path)
        => new LookFiles(game, look).Read(path) is { } data ? new MdlFile(data) : null;

    private (PrimaryId Id, string Path)? FindModel(Look look, BodySlot slot)
    {
        var race = GetGenderRace(look.Design);
        var number = ReadCustomize((JObject)look.Design["Customize"]!,
            slot == BodySlot.Hair ? CustomizeIndex.Hairstyle : CustomizeIndex.Face);
        var ids = slot == BodySlot.Hair ? [new PrimaryId(number)] : GetTailIds(number);
        if (slot == BodySlot.Face && (byte)GetClan(look.Design).Clan % 2 == 0)
            Array.Reverse(ids);
        var models = ids.Select(id => ((PrimaryId, string Path)?)(id,
            GamePaths.Mdl.Customization(race, slot, id, slot.ToCustomizationType()))).ToArray();
        var files = new LookFiles(_game, look);
        return models.FirstOrDefault(model => files.IsModded(model!.Value.Path))
               ?? models.FirstOrDefault(model => files.Exists(model!.Value.Path));
    }

    /// <summary> Lets the end of a tail move with the part before it if the new race has fewer bones for it. </summary>
    internal static void KeepTailBones(GameRaceData game, GenderRace race, MdlFile model)
    {
        if (game.ReadFile(GamePaths.Sklb.Customization(race, "base", new PrimaryId(1))) is not { } data)
            return;

        var skeleton = SkeletonFile.Read(data);
        // A skeleton that cannot be read says nothing.
        if (!skeleton.Has(TailFitter.FirstBone))
            return;

        var last = TailFitter.FirstBone;
        foreach (var bone in model.Bones.Where(TailFitter.IsTailBone).Distinct().Order(StringComparer.Ordinal).ToArray())
            if (skeleton.Has(bone))
                last = bone;
            else
                for (var i = 0; i < model.Bones.Length; ++i)
                    if (model.Bones[i] == bone)
                        model.Bones[i] = last;
    }

    /// <summary> The second clan of a race can have its own tails, with numbers above 100. </summary>
    internal static PrimaryId[] GetTailIds(byte shape)
        => [new PrimaryId(shape), new PrimaryId((ushort)(shape + SecondClanOffset))];

    private PrimaryId FindTail(Look look, GenderRace race, SubRace clan)
        => FindTail(_game, look, race, clan);

    private static PrimaryId FindTail(GameRaceData game, Look look, GenderRace race, SubRace clan)
    {
        var ids = GetTailIds(Math.Max((byte)1, ReadCustomize((JObject)look.Design["Customize"]!, CustomizeIndex.TailShape)));
        if (clan == SubRace.Xaela && game.FileExists(GetTailModelPath(race, ids[1])))
            Array.Reverse(ids);

        // Tails can share textures, so these say the least about which one is shown.
        foreach (var part in new[] { "model/", "material/", "texture/" })
            foreach (var id in ids)
            {
                var folder = GetFolder(race, BodySlot.Tail, id) + part;
                if (look.Files.Keys.Concat(look.Swaps.Keys)
                    .Any(path => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                    return id;
            }

        return ids[0];
    }

    private string FindTailMaterial(Look look, GenderRace race, PrimaryId id, string fileName)
    {
        var files = new LookFiles(_game, look);
        if (GetClan(look.Design).Clan == SubRace.Xaela && HasSecondClanMaterials(race, id))
        {
            var path = GetSecondClanMaterialPath(race, id, fileName);
            if (files.IsModded(path) || _game.FileExists(path))
                return path;
        }

        var paths = GetTailMaterialPaths(race, id, fileName).ToArray();
        return paths.FirstOrDefault(files.IsModded, paths[0]);
    }

    /// <summary>
    /// Raen and Xaela show the same tail models, but the game looks for the materials of Xaela at the tail number plus 100.
    /// </summary>
    internal static bool HasSecondClanMaterials(GenderRace race, PrimaryId id)
        => race is GenderRace.AuRaMale or GenderRace.AuRaFemale && id.Id <= SecondClanOffset;

    private static PrimaryId GetSecondClanId(PrimaryId id)
        => new((ushort)(id.Id + SecondClanOffset));

    internal static string GetSecondClanMaterialPath(GenderRace race, PrimaryId id, string fileName)
    {
        var secondId = GetSecondClanId(id);
        var name = TailMaterialRegex().Replace(fileName, $"/mt_c{race.ToRaceCode()}t{secondId.Id:D4}_");
        return GamePaths.Mtrl.Tail(race, secondId, name, new Variant(1), out _);
    }

    /// <summary>
    /// Hrothgar have one set of materials for all tails, with a variant for each. The game puts the race and number of the
    /// tail into the name, so tails of mods can still have the names of another one. The names it uses are first.
    /// </summary>
    internal static IEnumerable<string> GetTailMaterialPaths(GenderRace race, PrimaryId id, string fileName)
    {
        GamePaths.Mtrl.Tail(race, id, fileName, new Variant(1), out var materialId);
        var name = TailMaterialRegex().Replace(fileName, $"/mt_c{race.ToRaceCode()}t{materialId.Id:D4}_");
        var count = race is GenderRace.HrothgarMale or GenderRace.HrothgarFemale ? 5 : 1;
        return new[] { name, fileName }.SelectMany(_ => Enumerable.Range(1, count),
                (item, variant) => GamePaths.Mtrl.Tail(race, id, item, new Variant((byte)variant), out var _))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private void RemoveFolder(string folder)
    {
        foreach (var paths in new[] { _files, _swaps })
            foreach (var path in paths.Keys.Where(path => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                         .ToArray())
                paths.Remove(path);
    }

    private static string GetFolder(GenderRace race, BodySlot slot, PrimaryId id)
        => $"chara/human/c{race.ToRaceCode()}/obj/{slot.ToSuffix()}/{slot.ToAbbreviation()}{id.Id:D4}/";

    /// <summary>
    /// Gear shows skin with the materials of the wearer's race. Body mods bring their own materials, which a snapshot only
    /// has for the race that was saved.
    /// </summary>
    private void ConvertSkin(bool hasWearer)
    {
        // The bodies of the game have the same layout for almost all characters of a gender. Lalafell even share their skin.
        var hasSameLayout = IsFemale(_from) == IsFemale(_to) && !HasOwnBody(_from) && !HasOwnBody(_to)
                            || (IsLalafell(_from) && IsLalafell(_to));
        var keepsPlainSkin = !hasWearer && hasSameLayout;
        var races = new List<GenderRace> { _to };
        // Female Roegadyn share the skin of Highlanders.
        if (_to == GenderRace.RoegadynFemale)
            races.Add(GenderRace.HighlanderFemale);
        if (_to.Fallback() != _to)
            races.Add(_to.Fallback());

        var preferred = races.Append(_from).Append(_from.Fallback()).Select(race => race.ToRaceCode()).ToList();
        var materials = _files.Keys.Concat(_swaps.Keys)
            .Where(path => keepsPlainSkin || !SnapshotMixer.VanillaBodyFileRegex().IsMatch(path))
            .Select(path => (Path: path, Match: SkinMaterialRegex().Match(path)))
            .Where(item => item.Match.Success)
            .GroupBy(item => (HasFolder: item.Match.Groups["folder"].Length > 0, Suffix: item.Match.Groups["suffix"].Value))
            .ToArray();
        // Hrothgar have a variant for each pattern of their fur, and all others only have the first one.
        var shownFolder = GetSkinFolder(IsHrothgar(_from) ? GetFurPattern(_source.Design) : 1);
        var folders = Enumerable.Range(1, IsHrothgar(_to) ? FurPatternCount : 1).Select(GetSkinFolder).ToArray();
        var result = new LookFiles(_game, CreateResult(_wearer));
        foreach (var group in materials)
        {
            var source = group.MinBy(item =>
            {
                var rank = preferred.IndexOf(item.Match.Groups["race"].Value);
                return (IsThere(item.Path) ? 0 : 1, rank < 0 ? int.MaxValue : rank, item.Match.Groups["folder"].Value == shownFolder ? 0 : 1);
            }).Path;
            foreach (var race in races)
                // Some clans, such as Xaela, use the second body for their own skin.
                foreach (var body in new[] { "0001", "0101" })
                foreach (var folder in group.Key.HasFolder ? folders : [string.Empty])
                {
                    var target = GetSkinMaterialPath(race, body, folder, group.Key.Suffix);
                    if ((_files.ContainsKey(target) || _swaps.ContainsKey(target)) && (target == source || IsThere(target) || !IsThere(source)))
                        continue;

                    if (_files.TryGetValue(source, out var hash))
                    {
                        _files[target] = hash;
                        _swaps.Remove(target);
                    }
                    else
                    {
                        _files.Remove(target);
                        _swaps[target] = _swaps[source];
                    }
                }
        }

        if (!hasWearer)
            KeepPaintedSkin(races, folders, hasSameLayout,
                materials.Any(group => group.Key.Suffix != "a" && !BodyKinds.IsAddition(group.Key.Suffix)));
        return;

        // Looks can list files that they do not have.
        bool IsThere(string path)
            => result.IsModded(path) && result.IsCompleteMaterial(path);
    }

    /// <summary>
    /// Mods can also only change the textures of the unmodded skin, such as for tattoos. Races with a skin of their own do not
    /// use these.
    /// </summary>
    /// <param name="hasBodyMod"> Whether the gear shows the skin of a body mod, which was already converted. </param>
    private void KeepPaintedSkin(IReadOnlyList<GenderRace> races, string[] folders, bool hasSameLayout, bool hasBodyMod)
    {
        try
        {
            var shown = FindPlainSkin();
            var isModded = IsModded(shown);
            if (!isModded && !HasModdedTextures(shown))
                return;

            // Fur has materials that others cannot use.
            if (!hasSameLayout || (!isModded && IsHrothgar(_from) != IsHrothgar(_to)))
            {
                if (!hasBodyMod)
                    _problems.Add("Skin: tattoos and other changes of the skin were not taken, because the two bodies have another layout.");
                return;
            }

            if (isModded)
                return;

            foreach (var race in races)
                foreach (var body in new[] { "0001", "0101" })
                foreach (var folder in folders)
                {
                    var target = GetSkinMaterialPath(race, body, folder, "a");
                    if (target != shown && !_files.ContainsKey(target) && !_swaps.ContainsKey(target) && _game.FileExists(target)
                        && !HasModdedTextures(target))
                        _swaps[target] = shown;
                }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not bring the skin of {_from} along: {ex}");
        }
    }

    /// <summary> The material of the unmodded skin that the source shows. </summary>
    private string FindPlainSkin()
    {
        var races = new List<GenderRace> { _from };
        if (_from == GenderRace.RoegadynFemale)
            races.Add(GenderRace.HighlanderFemale);
        races.AddRange(_from.Dependencies());
        var folder = GetSkinFolder(IsHrothgar(_from) ? GetFurPattern(_source.Design) : 1);
        string[] bodies = GetClan(_source.Design).Clan == SubRace.Xaela ? ["0101", "0001"] : ["0001"];
        var paths = races.SelectMany(race => bodies.Select(body => GetSkinMaterialPath(race, body, folder, "a"))).ToArray();
        return paths.FirstOrDefault(_sourceFiles.Exists, paths[0]);
    }

    private bool HasModdedTextures(string material)
        => _game.ReadFile(material) is { } data && new MtrlFile(data).Textures
            .SelectMany(texture => GamePaths.Tex.HandleDx11Path(texture, out var dx11Path) ? new[] { texture.Path, dx11Path } : [texture.Path])
            .Any(IsModded);

    private static string GetSkinFolder(int variant)
        => $"v{variant:D4}/";

    private static string GetSkinMaterialPath(GenderRace race, string body, string folder, string suffix)
        => $"chara/human/c{race.ToRaceCode()}/obj/body/b{body}/material/{folder}mt_c{race.ToRaceCode()}b{body}_{suffix}.mtrl";

    /// <summary> Hrothgar have the pattern of their fur where all others have the color of their lips. </summary>
    private static int GetFurPattern(JObject design)
        => Math.Clamp(ReadCustomize((JObject)design["Customize"]!, CustomizeIndex.LipColor), (byte)1, (byte)FurPatternCount);

    /// <summary>
    /// The game has its own files for the movements of each race, but can use most of them on others. Faces are left out,
    /// because these really are different.
    /// </summary>
    private void ConvertAnimations(Look source, LookFiles result, bool hasWearer)
    {
        var races = result.Read(GamePaths.Sklb.Customization(_to, "base", new PrimaryId(1))) is { } skeleton
            ? SkeletonFile.Read(skeleton).AnimationRaces
            : null;
        var leftOut = 0;
        var paths = source.Files.Keys.Concat(source.Swaps.Keys).ToArray();
        foreach (var key in paths.Select(path => AnimationRegex().Match(path)).Where(match => match.Success)
                     .Select(match => match.Groups["key"].Value).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // The game takes the first one that it has a file for.
            var shown = _from.Dependencies().Select(race => GetAnimationPath(race, key)).FirstOrDefault(_originalFiles.Exists);
            var target = _to.Dependencies().Select(race => GetAnimationPath(race, key)).FirstOrDefault(_game.FileExists)
                         ?? GetAnimationPath(_to, key);
            if (shown == null || !_originalFiles.IsModded(shown) || result.IsModded(target))
                continue;

            if (races != null && _originalFiles.Read(shown) is { } data && ReadAnimationRace(data) is { } race && !races.Contains(race))
                ++leftOut;
            else
                CopyPath(target, shown);
        }

        if (leftOut > 0)
            _problems.Add($"{leftOut} animation(s): {GetClan(_design).Clan.ToRace().ToName()} cannot use them.");

        // Animations come with sounds and effects, which are the same for all races.
        if (hasWearer)
            foreach (var path in paths.Where(path => AnimationEffectRegex().IsMatch(path) && !result.IsModded(path)))
                CopyPath(path, path);
    }

    private static string GetAnimationPath(GenderRace race, string key)
        => $"chara/human/c{race.ToRaceCode()}/animation/{key}";

    /// <summary> The race that an animation was made for, or null if it is not for a race. </summary>
    private static GenderRace? ReadAnimationRace(byte[] pap)
    {
        const int race = 10, type = 12, human = 0;
        return pap.Length > type && pap[type] == human
            ? (GenderRace)BinaryPrimitives.ReadUInt16LittleEndian(pap.AsSpan(race))
            : null;
    }

    /// <summary> Shapes and attributes can be limited to a race, so those of the old one have to apply to the new one. </summary>
    private void AddRaceConditions(Func<HumanSlot, bool> isIncluded, Func<PrimaryId, PrimaryId> getId)
    {
        // Settings for all slots must not change what the wearer keeps. Those for a single slot win against them, so they are first.
        foreach (var isForAll in new[] { false, true })
        {
            foreach (var (id, entry) in _source.Manipulations.Shp)
                if (id.Slot == HumanSlot.Unknown == isForAll && (id.GenderRaceCondition == _from || id.GenderRaceCondition == GenderRace.Unknown))
                    foreach (var slot in GetSlots(id.Slot))
                    {
                        var identifier = id with
                        {
                            Slot = slot,
                            Id = id.Id is { } value ? getId(value) : null,
                            GenderRaceCondition = id.GenderRaceCondition == _from ? _to : id.GenderRaceCondition
                        };
                        if (identifier.Validate())
                            _manipulations.TryAdd(identifier, entry);
                    }

            foreach (var (id, entry) in _source.Manipulations.Atr)
                if (id.Slot == HumanSlot.Unknown == isForAll && (id.GenderRaceCondition == _from || id.GenderRaceCondition == GenderRace.Unknown))
                    foreach (var slot in GetSlots(id.Slot))
                        _manipulations.TryAdd(id with
                        {
                            Slot = slot,
                            Id = id.Id is { } value ? getId(value) : null,
                            GenderRaceCondition = id.GenderRaceCondition == _from ? _to : id.GenderRaceCondition
                        }, entry);
        }

        return;

        IEnumerable<HumanSlot> GetSlots(HumanSlot slot)
            => !isIncluded(slot) ? [] : slot == HumanSlot.Unknown && _wearer != null ? SnapshotMixer.ShapeSlots.Where(isIncluded) : [slot];
    }

    private bool TryConvertOrRestore(string name, string path, Action convert)
    {
        var (files, swaps, manipulations) = (_files, _swaps, _manipulations);
        _files = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
        _swaps = new Dictionary<string, string>(swaps, StringComparer.OrdinalIgnoreCase);
        _manipulations = manipulations.Clone();
        if (TryConvert(name, path, convert))
            return true;

        (_files, _swaps, _manipulations) = (files, swaps, manipulations);
        return false;
    }

    /// <param name="name"> What the model is for, to tell the user. </param>
    private bool TryConvert(string name, string path, Action convert)
    {
        try
        {
            convert();
            return true;
        }
        catch (Exception ex)
        {
            // One broken model should not cost the rest of the look.
            // Damaged models fail anywhere, with errors that only help to find the place in the code.
            _problems.Add($"{name} ({Path.GetFileName(path)}): "
                          + (ex is InvalidDataException or FileNotFoundException ? ex.Message : "The model could not be read."));
            PluginLog.Warning($"Could not convert '{path}' from {_from} to {_to}: {ex}");
            return false;
        }
    }

    private MdlFile ReadModel(string gamePath)
    {
        var data = Read(gamePath) ?? throw new FileNotFoundException("The model is missing.");
        var model = new MdlFile(data);
        // Files that only have zeros can be read, but nothing would be shown.
        return model.Version is MdlFile.V5 or MdlFile.V6 ? model : throw new InvalidDataException("The file is not a model.");
    }

    /// <param name="source"> The path of the model that this one was made from. </param>
    private void AddModel(string gamePath, MdlFile model, string source)
    {
        _files[gamePath] = _newFiles.Add(model.Write(), _source.Files.GetValueOrDefault(source));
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
    private void CopyPath(string target, string source, Look? look = null)
    {
        look ??= _source;
        // The game shows its own file if the one of the mod is missing, but it may have none for the new path.
        if (look.Files.TryGetValue(source, out var hash)
            && (look.HasFile(hash) || string.Equals(target, source, StringComparison.OrdinalIgnoreCase) || !_game.FileExists(source)))
        {
            _files[target] = hash;
            _swaps.Remove(target);
        }
        else if (look.Swaps.TryGetValue(source, out var swap))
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
        => _sourceFiles.IsModded(gamePath);

    private byte[]? Read(string gamePath)
        => _sourceFiles.Read(gamePath);

    private EqdpEntryInternal GetEqdp(EqdpIdentifier identifier)
        => _sourceFiles.GetEqdp(identifier);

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
        if (IsHrothgar(_to))
            WriteCustomize(customize, CustomizeIndex.LipColor, (byte)(IsHrothgar(_from) ? GetFurPattern(_source.Design) : 1));
        if (IsHrothgar(_from) != IsHrothgar(_to))
            WriteCustomize(customize, CustomizeIndex.Lipstick, 0);
        KeepColor(clan, female, CustomizeIndex.SkinColor, null);
        KeepColor(clan, female, CustomizeIndex.HairColor, "HairDiffuse");
    }

    internal static byte ReadCustomize(JObject customize, CustomizeIndex index)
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

    internal static (SubRace Clan, bool Female) GetClan(JObject design)
    {
        var customize = (JObject)design["Customize"]!;
        return ((SubRace)ReadCustomize(customize, CustomizeIndex.Clan), ReadCustomize(customize, CustomizeIndex.Gender) == 1);
    }

    internal static GenderRace GetGenderRace(JObject design)
    {
        var (clan, female) = GetClan(design);
        var result = GetGenderRace(clan, female);
        return result == GenderRace.Unknown
            ? throw new InvalidDataException("The look does not say which race it is.")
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

    internal static string GetHairModelPath(GenderRace race, PrimaryId id)
        => GamePaths.Mdl.Customization(race, BodySlot.Hair, id, CustomizationType.Hair);

    internal static string GetTailModelPath(GenderRace race, PrimaryId id)
        => GamePaths.Mdl.Customization(race, BodySlot.Tail, id, CustomizationType.Tail);

    // Models, but also materials and textures, since a mod may only change how an unmodded model looks.
    [GeneratedRegex(
        @"^chara/(equipment/e|accessory/a)(?<id>\d{4})/(model|material|texture)/(.*/)?[^/]*c\d{4}[ea]\k<id>_(?<slot>[a-z]{3})[_.][^/]*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearFileRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/animation/(?<key>a\d{4}/.+\.pap)$", RegexOptions.IgnoreCase)]
    internal static partial Regex AnimationRegex();

    [GeneratedRegex("^(chara/action|vfx|sound)/", RegexOptions.IgnoreCase)]
    private static partial Regex AnimationEffectRegex();

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/obj/body/b(?<body>\d{4})/model/c\k<race>b\k<body>_(?<slot>[a-z]{3})\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex BodyModelRegex();

    // The number of the race in the folder, and in front of the one of the body in names.
    [GeneratedRegex(@"c\d{4}(/obj/|b\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex BodyRaceRegex();

    [GeneratedRegex(@"^/mt_c\d{4}b\d{4}_", RegexOptions.IgnoreCase)]
    private static partial Regex SkinMaterialNameRegex();

    [GeneratedRegex(@"^/mt_c\d{4}h\d{4}_", RegexOptions.IgnoreCase)]
    private static partial Regex HairMaterialRegex();

    [GeneratedRegex(@"^/mt_c\d{4}t\d{4}_", RegexOptions.IgnoreCase)]
    internal static partial Regex TailMaterialRegex();

    [GeneratedRegex(
        @"^chara/human/c(?<race>\d{4})/obj/body/b(?<body>\d{4})/material/(?<folder>(v\d{4}/)?)mt_c\k<race>b\k<body>_(?<suffix>.+)\.mtrl$",
        RegexOptions.IgnoreCase)]
    internal static partial Regex SkinMaterialRegex();
}
