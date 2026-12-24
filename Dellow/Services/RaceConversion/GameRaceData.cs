using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Lumina.Excel.Sheets;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.RaceConversion;

/// <summary> What the unmodded game knows about the models of each race. </summary>
public sealed class GameRaceData(Func<string, byte[]?> readFile, Func<SubRace, bool, IReadOnlyCollection<ushort>> getHairstyles,
    Func<string, bool>? fileExists = null, Func<ushort, GameRaceData.Glasses?>? getGlasses = null,
    Func<IReadOnlyDictionary<ushort, FullEquipType>>? getWeaponTypes = null,
    Func<IReadOnlyList<GameRaceData.EmoteAnimation>>? getEmotes = null, Func<uint, PrimaryId>? getGearModel = null)
{
    private readonly Dictionary<string, byte[]> _tables = [];
    private readonly Lazy<IReadOnlyDictionary<ushort, FullEquipType>> _weaponTypes =
        new(() => getWeaponTypes?.Invoke() ?? new Dictionary<ushort, FullEquipType>());
    private readonly Lazy<IReadOnlyList<EmoteAnimation>> _emotes = new(() => getEmotes?.Invoke() ?? []);

    public static GameRaceData FromGame()
        => new(ReadGameFile,
            (clan, female) => ReadHairstyleIcons(clan, female).Keys.ToArray(), Svc.Data.FileExists, ReadGlasses,
            ReadWeaponTypes, ReadEmotes, ReadGearModel);

    private static byte[]? ReadGameFile(string path)
    {
        if (!Svc.Data.FileExists(path))
            return null;

        try
        {
            return Svc.Data.GetFile(path)?.Data;
        }
        catch (ArgumentException) when (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
        {
            return GameTextureStream.Read(Svc.Data.GameData, path);
        }
    }

    /// <summary> The model of a pair of glasses, or null if there is none with this number. </summary>
    public Glasses? GetGlasses(ushort id)
        => getGlasses?.Invoke(id);

    public sealed record Glasses(PrimaryId Id, Variant Variant, string Name);

    private static Glasses? ReadGlasses(ushort id)
        => Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Glasses>().GetRowOrDefault(id) is { } row
            ? new Glasses(new PrimaryId((ushort)row.Model), new Variant((byte)(row.Model >> 16)), row.Name.ExtractText())
            : null;

    /// <summary> The model of a piece of gear, or zero if there is nothing to see. </summary>
    public PrimaryId GetGearModel(CustomItemId id)
        => id.IsItem ? getGearModel?.Invoke(id.Item.Id) ?? default : id is { IsCustom: true, IsBonusItem: false } ? id.Split.Model : default;

    private static PrimaryId ReadGearModel(uint id)
        => Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(id) is { } row ? new PrimaryId((ushort)row.ModelMain) : default;

    /// <summary> What kind of weapon a model is, or Unknown if no item uses it. </summary>
    public FullEquipType GetWeaponType(PrimaryId id)
        => _weaponTypes.Value.GetValueOrDefault(id.Id, FullEquipType.Unknown);

    /// <summary> The movements of all emotes, in the order of the game. </summary>
    public IReadOnlyList<EmoteAnimation> GetEmotes()
        => _emotes.Value;

    /// <param name="Key"> The path of the animation inside of the folder of a race, without its extension. </param>
    /// <param name="Index"> Which of the movements of the emote this is. </param>
    public sealed record EmoteAnimation(string Name, string Category, string Key, int Index, bool IsLoop);

    private static Dictionary<ushort, FullEquipType> ReadWeaponTypes()
    {
        var result = new Dictionary<ushort, FullEquipType>();
        foreach (var row in Svc.Data.GetExcelSheet<Item>())
        {
            var type = ((EquipSlot)row.EquipSlotCategory.RowId).ToEquipType((WeaponCategory)row.ItemUICategory.RowId);
            if (type.ToSlot() is not (EquipSlot.MainHand or EquipSlot.OffHand))
                continue;

            if ((ushort)row.ModelMain is > 0 and var main)
                result.TryAdd(main, type);
            if ((ushort)row.ModelSub is > 0 and var sub)
                result.TryAdd(sub, type.ValidOffhand());
        }

        return result;
    }

    private static List<EmoteAnimation> ReadEmotes()
    {
        var result = new List<EmoteAnimation>();
        foreach (var row in Svc.Data.GetExcelSheet<Emote>().OrderBy(row => row.Order))
        {
            var name = row.Name.ExtractText();
            if (name.Length == 0)
                continue;

            for (var i = 0; i < row.ActionTimeline.Count; ++i)
                if (row.ActionTimeline[i] is { RowId: > 0, ValueNullable: { } timeline } && timeline.Key.ExtractText() is { Length: > 0 } key)
                    result.Add(new EmoteAnimation(name, row.EmoteCategory.ValueNullable?.Name.ExtractText() ?? string.Empty, key, i,
                        timeline.IsLoop));
        }

        return result;
    }

    public byte[]? ReadFile(string gamePath)
        => readFile(gamePath);

    public bool FileExists(string gamePath)
        => fileExists?.Invoke(gamePath) ?? readFile(gamePath) != null;

    public PbdFile ReadDeformers()
        => new(ReadTable(GamePaths.Pbd.Path));

    /// <summary> The hairstyles that can be picked for a clan. Empty if they could not be read. </summary>
    public IReadOnlyCollection<ushort> GetHairstyles(SubRace clan, bool female)
        => getHairstyles(clan, female);

    /// <summary> Whether a race has its own model for a piece of gear. </summary>
    public EqdpEntryInternal GetEqdp(EqdpIdentifier identifier)
    {
        var folder = identifier.Slot.IsAccessory() ? "accessorydeformerparameter" : "equipmentdeformerparameter";
        ReadOnlySpan<byte> data = ReadTable($"chara/xls/charadb/{folder}/c{identifier.GenderRace.ToRaceCode()}.eqdp");

        // Two bytes that identify the file, the size and number of blocks, the offset of each block, and the entries.
        const int headerSize = 6;
        const ushort collapsedBlock = ushort.MaxValue;
        var blockSize = ReadUInt16(data, 2);
        var blockCount = ReadUInt16(data, 4);
        var block = identifier.SetId.Id / blockSize;
        if (block >= blockCount)
            return default;

        var offset = ReadUInt16(data, headerSize + block * 2);
        if (offset == collapsedBlock)
            return default;

        var entry = ReadUInt16(data, headerSize + (blockCount + offset + identifier.SetId.Id % blockSize) * 2);
        return new EqdpEntryInternal((EqdpEntry)entry, identifier.Slot);
    }

    /// <summary> How a piece of gear affects what is shown of the other pieces and of the character. </summary>
    public EqpEntry GetEqp(PrimaryId id)
    {
        ReadOnlySpan<byte> data = ReadTable("chara/xls/equipmentparameter/equipmentparameter.eqp");

        // Blocks where all entries are the default are left out. The first entry says which ones are there.
        const int blockSize = 160;
        const int blockCount = 64;
        var number = Math.Max((int)id.Id, 1);
        var block = number / blockSize;
        var usedBlocks = BinaryPrimitives.ReadUInt64LittleEndian(data);
        if (block >= blockCount || (usedBlocks & (1ul << block)) == 0)
            return Eqp.DefaultEntry;

        var index = BitOperations.PopCount(usedBlocks & ((1ul << block) - 1)) * blockSize + number % blockSize;
        return (EqpEntry)BinaryPrimitives.ReadUInt64LittleEndian(data[(index * sizeof(ulong))..]);
    }

    /// <summary> The extra skeleton that a race uses for a hairstyle or a piece of gear. </summary>
    public EstEntry GetEst(EstIdentifier identifier)
    {
        ReadOnlySpan<byte> data = ReadTable(identifier.Slot switch
        {
            EstType.Hair => "chara/xls/charadb/hairskeletontemplate.est",
            EstType.Face => "chara/xls/charadb/faceskeletontemplate.est",
            EstType.Head => "chara/xls/charadb/extra_met.est",
            EstType.Body => "chara/xls/charadb/extra_top.est",
            _ => throw new ArgumentOutOfRangeException(nameof(identifier))
        });

        // The number of entries, then the id and race of each entry, then the skeleton of each entry.
        var count = BinaryPrimitives.ReadInt32LittleEndian(data);
        for (var i = 0; i < count; ++i)
            if (ReadUInt16(data, 4 + i * 4) == identifier.SetId.Id
                && ReadUInt16(data, 6 + i * 4) == (ushort)identifier.GenderRace)
                return new EstEntry(ReadUInt16(data, 4 + count * 4 + i * 2));

        return EstEntry.Zero;
    }

    /// <summary>
    /// The hair or skin colors that the numbers in a look stand for, from 0 to 1. Each clan and gender has its own.
    /// </summary>
    public Vector3[] GetColors(SubRace clan, bool female, bool hair)
    {
        const int pickableColorCount = 192;
        ref readonly var data = ref MemoryMarshal.AsRef<CmpData>(ReadTable("chara/xls/charamake/human.cmp"));
        var gender = female ? Gender.Female : Gender.Male;
        var result = new Vector3[pickableColorCount];
        for (var i = 0; i < result.Length; ++i)
        {
            var color = hair ? data.GetHair(clan, gender)[i].Main : data.GetSkin(clan, gender, false)[i];
            result[i] = new Vector3(color.R, color.G, color.B) / byte.MaxValue;
        }

        return result;
    }

    /// <summary>
    /// The colors that are the same for all clans, from 0 to 1. Lipstick and face paint have dark ones, followed by as
    /// many light ones that cover less.
    /// </summary>
    public SharedColors GetSharedColors()
    {
        ref readonly var colors = ref MemoryMarshal.AsRef<CmpData>(ReadTable("chara/xls/charamake/human.cmp")).Parameters;
        return new SharedColors(Convert(colors.Eyes), Convert(colors.HairHighlights), Convert(colors.Features),
            [.. Convert(colors.LipsDark), .. Convert(colors.LipsLight)],
            [.. Convert(colors.FacePaintDark), .. Convert(colors.FacePaintLight)]);

        static Vector3[] Convert(ReadOnlySpan<ImSharp.Rgba32> colors)
        {
            var result = new Vector3[colors.Length];
            for (var i = 0; i < result.Length; ++i)
                result[i] = new Vector3(colors[i].R, colors[i].G, colors[i].B) / byte.MaxValue;
            return result;
        }
    }

    public sealed record SharedColors(Vector3[] Eyes, Vector3[] Highlights, Vector3[] Features, Vector3[] Lips,
        Vector3[] FacePaint);

    private byte[] ReadTable(string gamePath)
    {
        if (!_tables.TryGetValue(gamePath, out var data))
            _tables[gamePath] = data = readFile(gamePath)
                                       ?? throw new FileNotFoundException($"The game file '{gamePath}' could not be read.");
        return data;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    /// <summary> The hairstyles that can be picked for a clan, and their icons in the character creation. </summary>
    public static IReadOnlyDictionary<ushort, uint> ReadHairstyleIcons(SubRace clan, bool female)
    {
        var result = new SortedDictionary<ushort, uint>();
        var options = Svc.Data.GetExcelSheet<CharaMakeCustomize>();
        const uint hairstyleIndex = 6;
        foreach (var row in Svc.Data.GetExcelSheet<HairMakeType>())
        {
            if (row.Tribe.RowId != (uint)clan || row.Gender != (female ? 1 : 0))
                continue;

            foreach (var menu in row.CharaMakeStruct)
            {
                if (menu.Customize != hairstyleIndex)
                    continue;

                foreach (var id in menu.SubMenuParam.Take(menu.SubMenuNum))
                    if (options.GetRowOrDefault(id) is { FeatureID: > 0 } option)
                        result.TryAdd(option.FeatureID, option.Icon);
            }
        }

        return result;
    }
}
