using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.RaceConversion;

public sealed partial class SnapshotRaceConverter
{
    /// <summary> The converted hairstyle, and the names of its materials. Null if the hair is not a converted one. </summary>
    private (PrimaryId Id, Dictionary<string, string> Materials)? _reshapedHair;

    /// <summary>
    /// The ears of Miqo'te are a part of their hair, so hair of other races has none. It gets those of the character, or of a
    /// hairstyle of the game. They are made for the head already, and the face has the skin inside of them. So they are not
    /// reshaped, and do not move with the changes to the hair.
    /// </summary>
    /// <param name="character"> The look of the character that will wear the parts, if the result is not about them. </param>
    private void AddMissingEars(Look source, Look? wearer, RaceConversionParts parts, SubRace clan, bool female, Look? character)
    {
        if (_reshapedHair is not { } hair || !IsMiqote(_to) || _from == _to)
            return;

        var path = GetHairModelPath(_to, hair.Id);
        try
        {
            var result = CreateResult(wearer);
            if (WantsNoEars(result) || ReadFrom(result, path) is not { } model || TailEars.HasEars(model, _ => true))
                return;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not find out whether '{path}' needs ears: {ex}");
            _problems.Add("Hair: it may have no ears.");
            return;
        }

        foreach (var (look, id) in FindEarOwners(wearer, hair.Id, clan, female))
        {
            var (files, swaps, materials) = (_files, _swaps, hair.Materials.ToDictionary(StringComparer.OrdinalIgnoreCase));
            _files = new Dictionary<string, string>(files, StringComparer.OrdinalIgnoreCase);
            _swaps = new Dictionary<string, string>(swaps, StringComparer.OrdinalIgnoreCase);
            try
            {
                if (TryAddEars(look, id, path, hair.Id, materials, wearer))
                    return;
            }
            catch (HairEars.UnsuitableHairException ex)
            {
                (_files, _swaps) = (files, swaps);
                _problems.Add($"Hair: it has no ears, because {ex.Message}.");
                return;
            }
            catch (Exception ex)
            {
                // Another hairstyle can still have ears.
                PluginLog.Warning($"Could not use the ears of hairstyle {id}: {ex}");
            }

            (_files, _swaps) = (files, swaps);
        }

        _problems.Add("Hair: it has no ears, because none could be read from the hairstyles of the game.");
        return;

        bool WantsNoEars(Look result)
        {
            // Some looks show no ears at all, or have them on the tail.
            if (HidesEars(_manipulations) || HasTailEars(result))
                return true;
            if (character != null && IsMiqote(GetGenderRace(character.Design)) && (HidesEars(character.Manipulations) || HasTailEars(character)))
                return true;

            var hasTailEars = HasTailEars(source);
            return IsMiqote(_from) ? !hasTailEars
                // The setting of a tail that is not converted says nothing about the hair.
                : HidesEars(source.Manipulations) && (!hasTailEars || parts.HasFlag(RaceConversionParts.Tail));
        }
    }

    /// <summary> The hairstyles that can have ears for the new hair, with the best one first. </summary>
    private IEnumerable<(Look Look, PrimaryId Id)> FindEarOwners(Look? wearer, PrimaryId replaced, SubRace clan, bool female)
    {
        if (wearer != null)
            yield return (wearer, new PrimaryId(ReadCustomize((JObject)wearer.Design["Customize"]!, CustomizeIndex.Hairstyle)));

        var game = _source with { Files = [], Swaps = [], Manipulations = new() };
        foreach (var id in GetHairSlots(_game, clan, female).Select(id => new PrimaryId(id)).Prepend(replaced).Distinct())
            yield return (game, id);
    }

    /// <param name="look"> The look that shows the ears, or one without any files for those of the game. </param>
    /// <param name="earId"> The hairstyle that has the ears. </param>
    /// <param name="path"> The converted hair. </param>
    /// <param name="materials"> The new names that are already in use, and the files that they show. </param>
    /// <returns> Whether the hairstyle has ears that can be shown. </returns>
    private bool TryAddEars(Look look, PrimaryId earId, string path, PrimaryId id, Dictionary<string, string> materials, Look? wearer)
    {
        var files = new LookFiles(_game, look);
        if (files.Read(GetHairModelPath(_to, earId)) is not { } data
            || HairEars.TakeFrom(new MdlFile(data), name => IsShown(look, name, HumanSlot.Hair, earId, _to)) is not { } ears)
            return false;

        var names = ears.Materials.ToArray();
        if (!Array.TrueForAll(names, name => files.HasContent(SnapshotMixer.IsFullPath(name) ? name : FindHairMaterial(files, name, _to, earId))))
        {
            PluginLog.Debug($"The ears of hairstyle {earId} have a material that is missing.");
            return false;
        }

        // Ears can use the same names for their materials as the hair, so they may get other ones.
        var model = ReadFrom(CreateResult(wearer), path)!;
        ears.AddTo(model, names.ToDictionary(name => name, name => CopyHairMaterial(name, _to, earId, id, materials, look)));
        _files[path] = _newFiles.Add(model.Write(), _files.GetValueOrDefault(path));
        _swaps.Remove(path);
        return true;
    }

    /// <summary> Whether a look has the ears of a Miqo'te in the model of its tail. </summary>
    /// <param name="version"> One of the looks that it has saved, or null for the newest one. </param>
    public static async Task<bool> HasTailEarsAsync(GameRaceData game, string path, GlamourerHistoryEntry? version)
    {
        var look = await SnapshotMixer.ReadLookAsync(path, version).ConfigureAwait(false);
        return HasTailEars(game, look);
    }
}
