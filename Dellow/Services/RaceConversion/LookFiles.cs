using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary> Finds the files that a look shows: the ones in its snapshot, and those of the game for everything else. </summary>
internal sealed class LookFiles(GameRaceData game, SnapshotMixer.Look look)
{
    public SnapshotMixer.Look Look
        => look;

    public GameRaceData Game
        => game;

    public bool IsModded(string gamePath)
        => look.Files.ContainsKey(gamePath) || look.Swaps.ContainsKey(gamePath);

    public bool Exists(string gamePath)
        => IsModded(gamePath) || game.FileExists(gamePath);

    public byte[]? Read(string gamePath)
    {
        if (look.Files.TryGetValue(gamePath, out var hash))
            return look.Paths.FindAnyExistingHashedFilePath(hash) is { } path ? File.ReadAllBytes(path) : null;
        return game.ReadFile(look.Swaps.GetValueOrDefault(gamePath, gamePath));
    }

    public EqdpEntryInternal GetEqdp(EqdpIdentifier identifier)
        => look.Manipulations.TryGetValue(identifier, out var entry) ? entry : game.GetEqdp(identifier);

    /// <summary> How a piece of gear affects what is shown of the other pieces and of the character. </summary>
    public EqpEntry GetEqp(PrimaryId id, EquipSlot slot)
        => look.Manipulations.TryGetValue(new EqpIdentifier(id, slot), out var entry)
            ? entry.ToEntry(slot)
            : game.GetEqp(id) & Eqp.Mask(slot);

    /// <summary> The race whose model is shown, following the rules of the game and the settings of the mods. </summary>
    public GenderRace FindGearRace(GenderRace race, PrimaryId id, EquipSlot slot)
    {
        foreach (var candidate in new[] { race, race.Fallback() })
            if (candidate != GenderRace.MidlanderMale && GetEqdp(new EqdpIdentifier(id, slot, candidate)).Model)
                return candidate;
        return GenderRace.MidlanderMale;
    }
}
