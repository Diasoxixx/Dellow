using System.Buffers.Binary;
using Dellow.Features.Pmp;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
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

    /// <summary> Files of the snapshot can be listed without being there. The game then uses its own, if it has one. </summary>
    public bool HasContent(string gamePath)
        => look.Files.TryGetValue(gamePath, out var hash) ? look.HasFile(hash) || game.FileExists(gamePath) : Exists(gamePath);

    /// <summary> Whether a mod really has a file here, and not only its name. </summary>
    public bool HasModdedContent(string gamePath)
        => look.Files.TryGetValue(gamePath, out var hash) ? look.HasFile(hash) : look.Swaps.ContainsKey(gamePath);

    /// <summary> Whether a material and all of its textures are there. Without one of them, the skin is black or not shown at all. </summary>
    public bool IsCompleteMaterial(string gamePath)
    {
        try
        {
            return Read(gamePath) is { } data && new MtrlFile(data).Textures.All(texture => texture.Path.Length == 0 || HasContent(texture.Path)
                || (GamePaths.Tex.HandleDx11Path(texture, out var other) && HasContent(other)));
        }
        catch (Exception ex)
        {
            PluginLog.Verbose($"'{gamePath}' could not be read: {ex.Message}");
            return false;
        }
    }

    public byte[]? Read(string gamePath)
    {
        if (look.Files.TryGetValue(gamePath, out var hash))
            return look.ReadFile(hash) ?? game.ReadFile(gamePath);
        return game.ReadFile(look.Swaps.GetValueOrDefault(gamePath, gamePath));
    }

    /// <summary>
    /// Reads a model without its points, or null if it is not there. The rest has the names of its materials and bones, and is
    /// only a small part of a detailed model.
    /// </summary>
    public MdlFile? ReadModelNames(string gamePath)
        => FindOnDisk(gamePath) is { } path ? ReadNames(path) : Read(gamePath) is { } data ? new MdlFile(data) : null;

    /// <summary> Reads the start of a model file, and only all of it if that is not enough. </summary>
    internal static MdlFile ReadNames(string path)
    {
        const int stackSizeOffset = 4, runtimeSizeOffset = 8;
        // The reader must not reach the end, or it could have needed more.
        const int extraSize = 1 << 12;
        using (var stream = File.OpenRead(path))
        {
            var header = new byte[MdlFile.FileHeaderSize];
            if (stream.ReadAtLeast(header, header.Length, false) == header.Length)
            {
                var size = (long)MdlFile.FileHeaderSize + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(stackSizeOffset))
                                                        + BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(runtimeSizeOffset)) + extraSize;
                if (size < stream.Length)
                {
                    var start = new byte[size];
                    stream.Position = 0;
                    stream.ReadExactly(start);
                    try
                    {
                        if (new MdlFile(start) is { RemainingData.Length: > 0 } model)
                            return model;
                    }
                    catch (Exception ex)
                    {
                        PluginLog.Verbose($"'{Path.GetFileName(path)}' has to be read completely: {ex.Message}");
                    }
                }
            }
        }

        return new MdlFile(File.ReadAllBytes(path));
    }

    /// <summary> Where a file of the look is on the disk, or null if it is not from there. </summary>
    public string? FindOnDisk(string gamePath)
        => look.Files.TryGetValue(gamePath, out var hash) && !look.NewFiles.ContainsKey(hash) ? look.FindFile(hash) : null;

    /// <summary> Skeleton mods add bones, and bring a file along that says how to reshape them. </summary>
    public PbdFile ReadDeformers()
    {
        try
        {
            if (IsModded(GamePaths.Pbd.Path) && Read(GamePaths.Pbd.Path) is { } data)
            {
                CheckDeformers(data);
                return new PbdFile(data);
            }
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not read the bones of the look: {ex}");
        }

        return game.ReadDeformers();
    }

    /// <summary>
    /// The reader makes room for as many entries as a file says it has before it reads them, so a damaged one can ask for
    /// many gigabytes.
    /// </summary>
    private static void CheckDeformers(byte[] data)
    {
        // Each deformer has an entry of 12 bytes and one of 8 in the tree. Its list of bones can be anywhere.
        // There are only a few dozen races, so far more than that is damage, too.
        const int entrySize = 12, treeSize = 8, maximumCount = 256;
        var count = BinaryPrimitives.ReadInt32LittleEndian(data);
        Require(count is >= 0 and <= maximumCount && count <= (data.Length - sizeof(int)) / (entrySize + treeSize));
        for (var i = 0; i < count; ++i)
        {
            var offset = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(sizeof(int) + i * entrySize + sizeof(int)));
            if (offset == 0)
                continue;

            Require(offset > 0 && offset <= data.Length - sizeof(int));
            var bones = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
            // Every bone has at least the length of its name.
            Require(bones >= 0 && bones <= (data.Length - offset) / sizeof(ushort));
        }

        static void Require(bool isPossible)
        {
            if (!isPossible)
                throw new InvalidDataException("The file that reshapes the bones is damaged.");
        }
    }

    public EqdpEntryInternal GetEqdp(EqdpIdentifier identifier)
        => look.Manipulations.TryGetValue(identifier, out var entry) ? entry : game.GetEqdp(identifier);

    /// <summary> How a piece of gear affects what is shown of the other pieces and of the character. </summary>
    public EqpEntry GetEqp(PrimaryId id, EquipSlot slot)
        => look.Manipulations.TryGetValue(new EqpIdentifier(id, slot), out var entry)
            ? entry.ToEntry(slot)
            : game.GetEqp(id) & Eqp.Mask(slot);

    /// <summary>
    /// Snapshots may lack the setting that says which race the model of a mod is for. The game would show its own model then, or
    /// nothing at all. This adds the setting, unless the look says that its character shows another model.
    /// </summary>
    public static SnapshotMixer.Look AddModelSettings(GameRaceData game, SnapshotMixer.Look look, GenderRace race)
    {
        var files = new LookFiles(game, look);
        var races = new[] { race, race.Fallback(), GenderRace.MidlanderMale }.Distinct().ToArray();
        var missing = new Dictionary<EqdpIdentifier, bool>();
        foreach (var gear in look.Files.Keys.Concat(look.Swaps.Keys).Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                     .Select(GearModel.Parse).OfType<GearModel>().Where(gear => !gear.IsWeapon).Distinct())
        {
            var shown = files.FindGearRace(race, gear.Id, gear.Slot);
            if (files.IsModded(GetPath(shown)))
                continue;

            var used = Array.FindIndex(races, candidate => files.IsModded(GetPath(candidate)));
            // The game really shows its own model if that comes first.
            if (used < 0 || (used > Array.IndexOf(races, shown) && game.FileExists(GetPath(shown))))
                continue;

            var changes = races.Take(used + 1).Where(candidate => candidate != GenderRace.MidlanderMale)
                .Select(candidate => (Id: new EqdpIdentifier(gear.Id, gear.Slot, candidate), IsUsed: candidate == races[used]))
                .Where(item => files.GetEqdp(item.Id).Model != item.IsUsed).ToArray();
            if (Array.Exists(changes, item => look.Manipulations.Contains(item.Id)))
                continue;

            foreach (var (id, isUsed) in changes)
                missing[id] = isUsed;
            continue;

            string GetPath(GenderRace candidate)
                => GamePaths.Mdl.Gear(gear.Id, candidate, gear.Slot);
        }

        if (missing.Count == 0)
            return look;

        var settings = look.Manipulations.Clone();
        foreach (var (id, isUsed) in missing)
            settings.TryAdd(id, game.GetEqdp(id) with { Model = isUsed });
        return look with { Manipulations = settings };
    }

    /// <summary> The race whose model is shown, following the rules of the game and the settings of the mods. </summary>
    public GenderRace FindGearRace(GenderRace race, PrimaryId id, EquipSlot slot)
    {
        foreach (var candidate in new[] { race, race.Fallback() })
            if (candidate != GenderRace.MidlanderMale && GetEqdp(new EqdpIdentifier(id, slot, candidate)).Model)
                return candidate;
        return GenderRace.MidlanderMale;
    }
}
