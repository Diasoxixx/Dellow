using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.AtchStructs;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.ModelViewer;

/// <summary> Where a weapon is on a character. </summary>
/// <param name="Bone"> The bone of the character that carries it. </param>
/// <param name="Offset"> Goes from the weapon to the bone, for row vectors. </param>
public sealed record WeaponPlacement(string Bone, Matrix4x4 Offset);

/// <summary> Finds the skeletons of a character, and the places where it carries its weapons. </summary>
/// <param name="ids"> The models of the face, the hair and the gear that the character shows. </param>
internal sealed class CharacterSkeletons(LookFiles files, GenderRace race, IReadOnlyDictionary<HumanSlot, PrimaryId> ids)
{
    private const ushort SecondClanOffset = 100;
    private const ushort FirstSpecialFace = 201;

    // The order of the places of a weapon in the files of the game.
    private const int DrawnState = 0;
    private const int SheathedState = 1;

    private readonly Lazy<(GenderRace Race, AtchFile File)?> _attachments = new(() => ReadAttachments(files, race));

    /// <summary> The base skeleton comes first, then the ones for the face, the hair, the head gear and the body gear. </summary>
    public IReadOnlyList<(string Path, byte[] Data)> Read()
    {
        var result = new List<(string Path, byte[] Data)>();
        foreach (var path in FindPaths())
            if (files.Exists(path) && files.Read(path) is { } data)
                result.Add((path, data));
        return result;
    }

    private IEnumerable<string> FindPaths()
    {
        yield return GamePaths.Sklb.Customization(race, "base", 1);

        if (ids.TryGetValue(HumanSlot.Face, out var face)
            && FindPath(EstType.Face, race, GetFaceSkeletonId(face)) is { } facePath)
            yield return facePath;
        if (ids.TryGetValue(HumanSlot.Hair, out var hair) && FindPath(EstType.Hair, race, hair) is { } hairPath)
            yield return hairPath;
        if (ids.TryGetValue(HumanSlot.Head, out var head)
            && FindPath(EstType.Head, files.FindGearRace(race, head, EquipSlot.Head), head) is { } headPath)
            yield return headPath;
        if (ids.TryGetValue(HumanSlot.Body, out var body)
            && FindPath(EstType.Body, files.FindGearRace(race, body, EquipSlot.Body), body) is { } bodyPath)
            yield return bodyPath;
    }

    /// <summary> These clans use the skeletons of the other clan of their race. </summary>
    private PrimaryId GetFaceSkeletonId(PrimaryId face)
        => face.Id is > SecondClanOffset and < FirstSpecialFace
           && SnapshotRaceConverter.GetClan(files.Look.Design).Clan is SubRace.Lost or SubRace.Rava
            ? new PrimaryId((ushort)(face.Id - SecondClanOffset))
            : face;

    private string? FindPath(EstType type, GenderRace skeletonRace, PrimaryId id)
    {
        var identifier = new EstIdentifier(id, type, skeletonRace);
        var skeleton = files.Look.Manipulations.TryGetValue(identifier, out var entry) ? entry : files.Game.GetEst(identifier);
        return skeleton == EstEntry.Zero ? null : GamePaths.Sklb.Customization(skeletonRace, type.ToSuffix(), skeleton.AsId);
    }

    /// <summary> Where the character carries a weapon, or null if that is not known. </summary>
    /// <param name="isOffHand"> Whether it is held in the left hand. </param>
    public WeaponPlacement? GetWeaponPlacement(PrimaryId weapon, bool isOffHand, bool isDrawn)
    {
        var type = files.Game.GetWeaponType(weapon);
        if (_attachments.Value is not { } attachments || GetAttachType(type) is not { } attachType)
            return null;

        var state = isDrawn ? DrawnState : SheathedState;
        if (!files.Look.Manipulations.TryGetValue(new AtchIdentifier(attachType, attachments.Race, (ushort)state), out var entry))
        {
            if (attachments.File.GetPoint(attachType) is not { } point || point.Entries.Length <= state)
                return null;

            entry = point.Entries[state];
        }

        var bone = entry.BoneAsString();
        // Pairs share one place in the file, which is for the right hand.
        if (isOffHand && type is FullEquipType.FistsOff or FullEquipType.DaggersOff or FullEquipType.GlaivesOff
                      && bone.EndsWith("_r", StringComparison.Ordinal))
            bone = $"{bone[..^2]}_l";

        return new WeaponPlacement(bone,
            Matrix4x4.CreateScale(entry.Scale)
            * Matrix4x4.CreateRotationX(entry.RotationX)
            * Matrix4x4.CreateRotationY(entry.RotationY)
            * Matrix4x4.CreateRotationZ(entry.RotationZ)
            * Matrix4x4.CreateTranslation(entry.Offset));
    }

    private static (GenderRace Race, AtchFile File)? ReadAttachments(LookFiles files, GenderRace race)
    {
        foreach (var candidate in race.Dependencies())
            if (GamePaths.Attach(candidate) is var path && files.Exists(path) && files.Read(path) is { } data)
                return (candidate, new AtchFile(data));
        return null;
    }

    private static AtchType? GetAttachType(FullEquipType type)
        => type switch
        {
            FullEquipType.Fists or FullEquipType.FistsOff => AtchType.Claws,
            FullEquipType.Sword => AtchType.Sword,
            FullEquipType.Shield => AtchType.Shield,
            FullEquipType.Axe => AtchType.GreatAxe,
            FullEquipType.Bow => AtchType.Bow,
            FullEquipType.BowOff => AtchType.Quiver,
            FullEquipType.Lance => AtchType.Spear,
            FullEquipType.StaffBlm or FullEquipType.StaffWhm => AtchType.Greatstaff,
            FullEquipType.Wand or FullEquipType.Scepter => AtchType.Staff,
            FullEquipType.Book => AtchType.Book,
            FullEquipType.Daggers or FullEquipType.DaggersOff => AtchType.Daggers,
            FullEquipType.Broadsword => AtchType.Greatsword,
            FullEquipType.Gun => AtchType.Gun,
            FullEquipType.GunOff => AtchType.Aetherotransformer,
            FullEquipType.Orrery => AtchType.Globe,
            FullEquipType.OrreryOff => AtchType.Cardholder,
            FullEquipType.Katana => AtchType.Katana,
            FullEquipType.KatanaOff => AtchType.KatanaSheathe,
            FullEquipType.Rapier => AtchType.Rapier,
            FullEquipType.RapierOff => AtchType.Focus,
            FullEquipType.Cane => AtchType.Cane,
            FullEquipType.Gunblade => AtchType.Gunblade,
            FullEquipType.Glaives or FullEquipType.GlaivesOff => AtchType.Chakrams,
            FullEquipType.Scythe => AtchType.Scythe,
            FullEquipType.Nouliths => AtchType.Nouliths,
            FullEquipType.Twinfangs => AtchType.Bld,
            FullEquipType.TwinfangsOff => AtchType.Bl2,
            FullEquipType.Brush => AtchType.UnknownBrs,
            FullEquipType.Palette => AtchType.UnknownPlt,
            FullEquipType.Saw => AtchType.Saw,
            FullEquipType.CrossPeinHammer or FullEquipType.RaisingHammer => AtchType.BlacksmithArmorer,
            FullEquipType.LapidaryHammer => AtchType.GoldsmithMlt,
            FullEquipType.Frypan => AtchType.LeatherworkerCulinarian,
            FullEquipType.Pickaxe => AtchType.Pickaxe,
            FullEquipType.Hatchet => AtchType.Hatchet,
            FullEquipType.FishingRod => AtchType.FisherFsh,
            _ => null
        };
}
