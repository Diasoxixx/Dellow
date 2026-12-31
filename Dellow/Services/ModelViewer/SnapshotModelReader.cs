using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dellow.Services.LookTools;
using Dellow.Common;
using Dellow.Features.Pmp;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;
using Lumina.Data.Parsing;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta.Files;

namespace Dellow.Services.ModelViewer;

/// <summary> Something that a look wears. </summary>
/// <param name="Slot"> Where it is worn. Unknown for weapons that the look has files for, but does not hold. </param>
/// <param name="Variant"> The version of the item, which picks its materials, or null if it is unknown. </param>
/// <param name="ModelPath"> The path of the model in the game. </param>
/// <param name="IsModded"> Whether the snapshot has its own model for it. </param>
public sealed record ViewerPiece(string Name, GearModel Gear, EquipSlot Slot, Variant? Variant, string ModelPath, bool IsModded,
    bool IsGlasses = false);

/// <summary>
/// Reads the newest look of a snapshot the way the game would show it, with the files of the snapshot, its mod settings,
/// its dyes and the character that Glamourer saved. Can be used from any thread, but only from one at a time.
/// </summary>
public sealed partial class SnapshotModelReader
{
    // Glamourer uses the highest numbers for slots with nothing in them.
    private const uint FirstEmptyItemId = uint.MaxValue - 1024;
    private const float WeaponDistance = 0.12f;
    // Gear with less of the skin than this does not show the whole hand or foot.
    private const float SmallestSkinShare = 0.6f;
    private const uint AlphaThresholdId = 0x29AC0223;
    private const uint EmissiveColorId = 0x38A64362;
    private const uint WhiteEyeColorId = 0x11C90091;
    private const uint DiffuseColorId = 0x2C2A34DD;
    private const uint NormalScaleId = 0xB5545FBB;
    private const string NeckBone = "j_kubi";
    private const uint LipRoughnessId = 0x3632401A;
    private const uint TileIndexId = 0x4255F2F4;
    private const uint TileAlphaId = 0x12C6AC9F;
    private const uint TileScaleId = 0x2E60B071;
    private const uint SheenRateId = 0x800EE35F;
    private const uint SheenTintRateId = 0x1F264897;
    private const uint SheenApertureId = 0xF490F76E;
    private const uint SphereIndexId = 0x074953E9;
    private const uint SphereColorId = 0xCB0338DC;
    private const uint IrisThicknessId = 0x66C93D3E;
    // What the colors of the points of a model are used for.
    private const uint VertexColorKey = 0xF52CCF05;
    private const uint VertexColorIsColor = 0xDFE74BAC;
    // How deep the iris is on the texture if the thickness is one.
    private const float IrisDepth = 0.04f;
    private const uint ReflectionSamplerId = 0xFEA0F3D2;
    private const string TileNormalsPath = "chara/common/texture/tile_norm_array.tex";
    private const string TileOrbPath = "chara/common/texture/tile_orb_array.tex";
    private const string SpheresPath = "chara/common/texture/sphere_d_array.tex";

    private static readonly (EquipSlot Slot, ViewerPart Part)[] GearParts =
    [
        (EquipSlot.Head, ViewerPart.Head), (EquipSlot.Body, ViewerPart.Body), (EquipSlot.Hands, ViewerPart.Hands),
        (EquipSlot.Legs, ViewerPart.Legs), (EquipSlot.Feet, ViewerPart.Feet), (EquipSlot.Ears, ViewerPart.Ears),
        (EquipSlot.Neck, ViewerPart.Neck), (EquipSlot.Wrists, ViewerPart.Wrists), (EquipSlot.RFinger, ViewerPart.RightRing),
        (EquipSlot.LFinger, ViewerPart.LeftRing), (EquipSlot.MainHand, ViewerPart.Weapons),
        (EquipSlot.OffHand, ViewerPart.Weapons)
    ];

    // The body of a character is part of what it wears, so there is something in these slots even without gear.
    private static readonly EquipSlot[] SkinSlots = [EquipSlot.Body, EquipSlot.Hands, EquipSlot.Legs, EquipSlot.Feet];

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly ViewerDyes _dyes;
    private readonly CharacterAppearance _appearance;
    private readonly Dictionary<ViewerPart, List<ViewerPiece>> _worn;
    private readonly Lazy<PbdFile> _deformers;

    // Kept while the reader is used, so that showing or hiding a part is quick.
    private readonly Dictionary<(string Path, bool IsAdjusted), MdlFile> _models = [];
    private readonly Dictionary<(string Path, HumanSlot Slot, int Index), (ViewerMaterial? Material, string[] Problems)>
        _materials = [];
    private readonly Dictionary<string, ViewerTexture?> _textures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _textureProblems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fitProblems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(MdlFile Model, int Mesh), ViewerVertex[]> _vertices = [];
    private readonly Dictionary<string, ViewerTextureArray?> _textureArrays = [];
    // Only grows, so that the numbers in the points that were read before stay right.
    private readonly List<string> _bones = [];
    private readonly Dictionary<string, ushort> _boneNumbers = new(StringComparer.Ordinal);
    private List<string> _problems = [];
    private readonly List<string> _report = [];

    /// <summary> A model with everything that depends on what it is. </summary>
    /// <param name="Slot"> Where it is on the character. </param>
    /// <param name="IsHidden"> Whether the parts with an attribute are not shown. </param>
    /// <param name="FindMaterial"> Finds the path of a material by the name in the model. </param>
    /// <param name="GetRows"> Reads the table of colors of a material, with the dyes. </param>
    /// <param name="GetMaterialPaths"> Where the game looks for a material that is missing. </param>
    private sealed record Source(string Name, string Path, MdlFile Model, HumanSlot Slot, Func<string, bool> IsHidden,
        Func<string, string?> FindMaterial, Func<MtrlFile, int, ViewerColorRow[]?> GetRows, Func<string, IEnumerable<string>> GetMaterialPaths);

    private SnapshotModelReader(LookFiles files, IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        _files = files;
        WornItems = worn;
        _race = SnapshotRaceConverter.GetGenderRace(files.Look.Design);
        _dyes = new ViewerDyes(files);
        _appearance = new CharacterAppearance(files, _race);
        _deformers = new Lazy<PbdFile>(files.ReadDeformers);
        Pieces = FindPieces(worn);
        _worn = FindWorn();
        Parts = Enum.GetValues<ViewerPart>().Where(HasPart).ToArray();
    }

    /// <summary> Textures are not read in sizes above this. Has to be set before anything is read. </summary>
    internal int LargestTexture { get; set; } = ViewerTexture.MaximumSize;

    public IReadOnlyList<ViewerPiece> Pieces { get; }

    /// <summary> The models of what the look has on, also without files for them. Glasses are at their own slot. </summary>
    internal IReadOnlyDictionary<EquipSlot, WornItem> WornItems { get; }

    /// <summary> The parts of the whole character that this look has. </summary>
    public IReadOnlyList<ViewerPart> Parts { get; }

    /// <summary> The pieces that are worn over the skin. </summary>
    internal IReadOnlyList<ViewerPiece> WornClothes
        => SkinSlots.Select(slot => GearParts.First(item => item.Slot == slot).Part)
            .SelectMany(part => _worn.GetValueOrDefault(part) ?? []).ToArray();

    /// <summary> The pieces on the head, without glasses. </summary>
    internal IReadOnlyList<ViewerPiece> HeadGear
        => _worn.GetValueOrDefault(ViewerPart.Head) ?? [];

    /// <summary> The path of the model of the hair, or null without any. </summary>
    internal string? HairPath
        => _appearance.Models.FirstOrDefault(model => model.Slot == HumanSlot.Hair)?.ModelPath;

    /// <summary> All looks that the snapshot has saved, from the oldest to the newest. </summary>
    public IReadOnlyList<GlamourerHistoryEntry> Looks { get; private init; } = [];

    /// <summary> The one of <see cref="Looks"/> that this reads. </summary>
    public GlamourerHistoryEntry? ShownLook { get; private init; }

    /// <param name="chosenLook"> The look to read. The newest one is used without it, or if it is not in the snapshot anymore. </param>
    /// <param name="bodies"> Where to find the body under the gear. </param>
    public static async Task<SnapshotModelReader> OpenAsync(GameRaceData game, ISnapshotChangedItemService changedItemService,
        string snapshotPath, GlamourerHistoryEntry? chosenLook = null, BodyLibrary? bodies = null)
    {
        var (looks, shownLook) = await ReadLooksAsync(snapshotPath, chosenLook).ConfigureAwait(false);
        var look = await SnapshotMixer.ReadLookAsync(snapshotPath, shownLook).ConfigureAwait(false);
        return await OpenAsync(game, changedItemService, look, looks, shownLook, bodies).ConfigureAwait(false);
    }

    /// <summary> All looks that a snapshot has saved, and the chosen one or the newest one of them. </summary>
    internal static async Task<(IReadOnlyList<GlamourerHistoryEntry> Looks, GlamourerHistoryEntry? ShownLook)> ReadLooksAsync(
        string snapshotPath, GlamourerHistoryEntry? chosenLook)
    {
        var history = await JsonUtil.DeserializeStateAsync<GlamourerHistory>(SnapshotPaths.From(snapshotPath).GlamourerHistoryFile)
            .ConfigureAwait(false);
        var looks = history?.Entries ?? [];
        return (looks, looks.LastOrDefault(entry => IsSame(entry, chosenLook)) ?? looks.LastOrDefault());

        // The name can change in the meantime.
        static bool IsSame(GlamourerHistoryEntry entry, GlamourerHistoryEntry? other)
            => entry.Timestamp == other?.Timestamp && entry.GlamourerString == other.GlamourerString;
    }

    /// <summary> Reads a look that does not have to be saved. </summary>
    /// <param name="looks"> All looks of the snapshot that it is based on. </param>
    /// <param name="shownLook"> The one of them that it is based on. </param>
    /// <param name="bodies"> Where to find the body under the gear. </param>
    internal static async Task<SnapshotModelReader> OpenAsync(GameRaceData game, ISnapshotChangedItemService changedItemService,
        SnapshotMixer.Look look, IReadOnlyList<GlamourerHistoryEntry> looks, GlamourerHistoryEntry? shownLook,
        BodyLibrary? bodies = null)
    {
        var worn = GlamourerDesignUtil.TryEncodeDesignJson(look.Design, out var design)
            ? await changedItemService.GetWornItemsAsync(design).ConfigureAwait(false)
            : new Dictionary<EquipSlot, WornItem>();
        // A bare part whose model is gone would be a hole. Without the entry, a body that fits or the one of the game is there.
        var lost = look.Files.Where(file => GearModel.Parse(file.Key) is { IsWeapon: false, Id.Id: 0 } gear && SkinSlots.Contains(gear.Slot)
                                                                                                     && !look.HasFile(file.Value)).Select(file => file.Key).ToHashSet();
        if (lost.Count > 0)
            look = look with { Files = look.Files.Where(file => !lost.Contains(file.Key)).ToDictionary(look.Files.Comparer) };
        return new SnapshotModelReader(new LookFiles(game, look), worn)
        {
            Looks = looks, ShownLook = shownLook, Bodies = bodies, LostBodies = lost.Select(path => GearModel.Parse(path)!.Value.Slot).ToHashSet()
        };
    }

    private List<ViewerPiece> FindPieces(IReadOnlyDictionary<EquipSlot, WornItem> worn)
    {
        var modded = _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys)
            .Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            .Select(path => (Path: path, Gear: GearModel.Parse(path)))
            .Where(item => item.Gear != null)
            .ToLookup(item => item.Gear!.Value, item => item.Path);

        var result = new List<ViewerPiece>();
        foreach (var (slot, _) in GearParts)
        {
            if (!worn.TryGetValue(slot, out var item))
                continue;

            var gear = new GearModel(item.Id, slot is EquipSlot.MainHand or EquipSlot.OffHand ? EquipSlot.Unknown : slot,
                item.Body);
            Add(gear, slot, item.Variant, gear.GetName(worn));
        }

        // Glasses use the same kind of model as head gear.
        if (_files.Look.Design["Bonus"]?["Glasses"]?["BonusId"] is JValue { Type: JTokenType.Integer } glassesId
            && ulong.TryParse(glassesId.ToString(CultureInfo.InvariantCulture), out var id)
            && FindGlasses(new CustomItemId(id)) is { } glasses)
            Add(new GearModel(glasses.Id, EquipSlot.Head), EquipSlot.Head, glasses.Variant, $"Glasses - {glasses.Name}", true);

        foreach (var group in modded.Where(group => result.All(piece => piece.Gear != group.Key)))
            result.Add(new ViewerPiece(group.Key.GetName(worn), group.Key, group.Key.Slot, null, group.First(), true));
        return result;

        void Add(GearModel gear, EquipSlot slot, Variant variant, string name, bool isGlasses = false)
        {
            var path = gear.IsWeapon ? GamePaths.Mdl.Weapon(gear.Id, gear.Body) : FindGearModel(gear.Id, slot);
            // Snapshots may lack the setting that says which race the model of a mod is for.
            if (!_files.IsModded(path))
                path = modded[gear].FirstOrDefault() ?? path;
            // The first set is what characters wear when they wear nothing.
            if ((gear.Id.Id == 0 && !_files.IsModded(path)) || !_files.Exists(path))
                return;

            result.Add(new ViewerPiece(name, gear, slot, variant, path, _files.IsModded(path), isGlasses));
        }
    }

    private GameRaceData.Glasses? FindGlasses(CustomItemId id)
    {
        if (id is { IsCustom: true, IsBonusItem: true })
            return new GameRaceData.Glasses(id.SplitBonus.Model, id.SplitBonus.Variant, "Unknown");

        // The number may be marked as one of glasses.
        var row = id.IsBonusItem ? id.BonusItem.Id : id.Id;
        return row is > 0 and <= ushort.MaxValue ? _files.Game.GetGlasses((ushort)row) : null;
    }

    private string FindGearModel(PrimaryId id, EquipSlot slot)
        => GamePaths.Mdl.Gear(id, _files.FindGearRace(_race, id, slot), slot);

    /// <summary> What the character has on in each part. </summary>
    private Dictionary<ViewerPart, List<ViewerPiece>> FindWorn()
    {
        var result = new Dictionary<ViewerPart, List<ViewerPiece>>();
        var equipment = _files.Look.Design["Equipment"];
        foreach (var piece in Pieces)
        {
            var part = piece.IsGlasses ? ViewerPart.Glasses : GearParts.FirstOrDefault(item => item.Slot == piece.Slot).Part;
            // Without a variant, the piece is not known to be worn. That can also mean that the item is too new to be known.
            var isWorn = piece.Variant != null
                         || (piece.Slot != EquipSlot.Unknown && !result.ContainsKey(part)
                                                             && equipment?[piece.Slot.ToString()]?["ItemId"] is JValue
                                                             {
                                                                 Type: JTokenType.Integer
                                                             } id && id.Value<ulong>() is > 0 and < FirstEmptyItemId);
            if (!isWorn || (part == ViewerPart.Head && equipment?["Hat"]?["Show"] is JValue { Type: JTokenType.Boolean } show
                                                    && !show.Value<bool>()))
                continue;

            if (!result.TryGetValue(part, out var pieces))
                result[part] = pieces = [];
            pieces.Add(piece);
        }

        return result;
    }

    private bool HasPart(ViewerPart part)
        => part switch
        {
            ViewerPart.Hair => _appearance.Models.Any(model => model.Slot == HumanSlot.Hair),
            ViewerPart.Tail => _appearance.Models.Any(IsTailPart),
            _ => _worn.ContainsKey(part)
        };

    private static bool IsTailPart(CharacterModel model)
        => model.IsTail || model.Slot == HumanSlot.Ear;

    /// <summary> Reads one piece on its own. </summary>
    public ViewerModel Read(ViewerPiece piece)
    {
        _problems = [];
        _missingMaterials.Clear();
        var hiddenPartCount = 0;
        var rules = new OutfitRules(_files, _race, new Dictionary<HumanSlot, PrimaryId> { [GetHumanSlot(piece)] = piece.Gear.Id });
        var source = CreateSource(piece, attribute => !piece.Gear.IsWeapon && rules.IsTurnedOff(GetHumanSlot(piece), attribute));
        var shapes = rules.GetCustomShapes(GetHumanSlot(piece), GetShapeNames(source.Model));
        var meshes = ReadMeshes(source, piece.Gear.IsWeapon ? _ => false : shapes.Contains, ref hiddenPartCount);
        return new ViewerModel(meshes, GetBounds(meshes) ?? default, hiddenPartCount, _problems)
        {
            MissingMaterials = [.. _missingMaterials.Values],
            Bones = [.. _bones],
            TileNormals = ReadTiles(meshes, TileNormalsPath),
            TileOrb = ReadTiles(meshes, TileOrbPath),
            Spheres = ReadTiles(meshes, SpheresPath)
        };
    }

    /// <summary> Reads the whole character with its outfit. </summary>
    /// <param name="shown"> The parts to show. Without gear, the body is still there. </param>
    public ViewerModel ReadCharacter(IReadOnlySet<ViewerPart> shown)
    {
        _problems = [.. _appearance.Problems];
        _missingMaterials.Clear();
        _report.Clear();
        var pieces = _worn.Where(item => item.Key != ViewerPart.Weapons && shown.Contains(item.Key))
            .SelectMany(item => item.Value).ToList();
        // Snapshots rarely have the body mod itself, since it is not in use under gear.
        var bodies = GetWholeBodies(part => !shown.Contains(part));
        foreach (var slot in SkinSlots)
            if (pieces.All(piece => piece.Slot != slot)
                && (bodies.GetValueOrDefault(slot.ToHumanSlot())?.Piece ?? FindBodyWithoutGear(slot)) is { } body)
                pieces.Add(body);

        var ids = _appearance.Models.Where(model => model.Slot != HumanSlot.Unknown)
            .ToDictionary(model => model.Slot, model => model.Id);
        foreach (var piece in pieces)
            ids[GetHumanSlot(piece)] = piece.Gear.Id;
        var rules = new OutfitRules(_files, _race, ids);

        Report($"race {_race}, skin clan {SnapshotRaceConverter.GetClan(_files.Look.Design).Clan}, {rules.Describe()}");
        Report(string.Create(CultureInfo.InvariantCulture,
            $"left eye {_appearance.Colors.LeftEye:0.###}, right eye {_appearance.Colors.RightEye:0.###}, face paint {_appearance.FacePaintPath ?? "none"} {_appearance.Colors.FacePaint:0.###}"));
        foreach (var piece in pieces)
            Report($"{GetHumanSlot(piece)}: {piece.ModelPath}{(piece.IsModded ? " modded" : "")}, variant {piece.Variant?.Id.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, "
                   + $"parts {FindImc(piece)?.AttributeMask.ToString("X3", CultureInfo.InvariantCulture) ?? "all"}"
                   + $"{(rules.IsHidden(GetHumanSlot(piece)) ? ", HIDDEN" : "")}");

        // Without a whole body, the parts that are in the gear are used.
        var skins = new Dictionary<HumanSlot, List<ViewerMesh>>();
        foreach (var piece in pieces.Where(piece => piece.Gear.Id.Id == 0 && !piece.IsModded))
            if (ReadHiddenSkin(piece.Slot, shown, rules) is { Count: > 0 } skin)
                skins[GetHumanSlot(piece)] = skin;

        var sources = new List<Source>();
        foreach (var piece in pieces.Where(piece => !rules.IsHidden(GetHumanSlot(piece))))
            TryAdd(piece.Name, () => bodies.GetValueOrDefault(GetHumanSlot(piece)) is { } body && body.Piece == piece
                ? CreateSource(body, rules)
                : CreateSource(piece, attribute => rules.IsHidden(GetHumanSlot(piece), attribute)));
        foreach (var model in _appearance.Models)
        {
            var isShown = model.IsTail ? !rules.IsTailHidden : model.IsNeck ? !rules.IsNeckHidden : !rules.IsHidden(model.Slot);
            if (isShown && (model.Slot == HumanSlot.Face || model.IsNeck || shown.Contains(IsTailPart(model) ? ViewerPart.Tail : ViewerPart.Hair)))
                TryAdd(Path.GetFileName(model.ModelPath), () => CreateSource(model, rules));
        }

        var shapes = rules.GetShapes(sources.Where(source => source.Slot != HumanSlot.Unknown).DistinctBy(source => source.Slot)
            .ToDictionary(source => source.Slot, IReadOnlyList<string> (source) => bodies.GetValueOrDefault(source.Slot)?.Piece.ModelPath == source.Path
                // The parts of a whole body already fit together, and to the gear.
                ? GetShapeNames(source.Model).Where(shape => !OutfitRules.IsCustom(shape)).ToArray()
                : GetShapeNames(source.Model)));
        var hiddenPartCount = 0;
        var parts = new List<(HumanSlot Slot, List<ViewerMesh> Meshes)>();
        ViewerBounds? face = null;
        foreach (var source in sources)
        {
            var own = shapes.GetValueOrDefault(source.Slot);
            var model = _appearance.Models.FirstOrDefault(model => model.ModelPath == source.Path);
            try
            {
                if (bodies.GetValueOrDefault(source.Slot) is { } body && body.Piece.ModelPath == source.Path)
                {
                    parts.Add((source.Slot, ReadMeshes(body, source, shape => own?.Contains(shape) == true)));
                    continue;
                }

                var added = ReadMeshes(source, shape => own?.Contains(shape) == true
                                                        || (model != null && _appearance.IsShapeShown(model, shape)),
                    ref hiddenPartCount);
                parts.Add((source.Slot, added));
                if (source.Slot == HumanSlot.Face)
                    face = GetBounds(added);
            }
            catch (Exception ex)
            {
                AddProblem(source.Path, ex);
            }
        }

        TrimBodies(parts, bodies.Keys);
        AddHiddenSkins(parts, skins);
        var meshes = parts.SelectMany(part => part.Meshes).ToList();
        var character = GetBounds(meshes);
        var weapons = new List<ViewerWeapon>();
        if (shown.Contains(ViewerPart.Weapons) && _worn.TryGetValue(ViewerPart.Weapons, out var pairs))
            AddWeapons(pairs, character ?? default, meshes, weapons, ref hiddenPartCount);
        return new ViewerModel(meshes, GetBounds(meshes) ?? default, hiddenPartCount, _problems, face)
        {
            MissingMaterials = [.. _missingMaterials.Values],
            Bones = [.. _bones],
            Weapons = weapons,
            Character = character,
            Report = string.Join('\n', _report),
            TileNormals = ReadTiles(meshes, TileNormalsPath),
            TileOrb = ReadTiles(meshes, TileOrbPath),
            Spheres = ReadTiles(meshes, SpheresPath)
        };

        void TryAdd(string name, Func<Source> create)
        {
            try
            {
                sources.Add(create());
            }
            catch (Exception ex)
            {
                // The rest of the character is still worth showing.
                AddProblem(name, ex);
            }
        }
    }

    /// <summary> The part of the body that is there without gear, or null if there is no model for it. </summary>
    private ViewerPiece? FindBodyWithoutGear(EquipSlot slot)
    {
        var path = FindGearModel(default, slot);
        // Snapshots may lack the setting that says which race the body of a mod is for.
        if (!_files.IsModded(path))
            path = Pieces.FirstOrDefault(piece => piece.IsModded && piece.Gear == new GearModel(default, slot))?.ModelPath ?? path;
        // The setting can be there without the file, since the body mod is not in use under gear.
        if (!_files.Exists(path))
            path = new[] { _race.Fallback(), GenderRace.MidlanderMale }
                .Select(race => GamePaths.Mdl.Gear(default, race, slot)).FirstOrDefault(_files.Exists) ?? path;
        if (_files.Exists(path))
            return new ViewerPiece("Body", new GearModel(default, slot), slot, new Variant(1), path, _files.IsModded(path));

        _problems.Add($"The body without gear: {Path.GetFileName(path)} is missing.");
        return null;
    }

    /// <summary> Gear can have the skin of a part in it that is hidden. A dress can have the legs in it, for example. </summary>
    private static void TrimBodies(List<(HumanSlot Slot, List<ViewerMesh> Meshes)> parts, IReadOnlyCollection<HumanSlot> bodies)
    {
        if (bodies.Count == 0)
            return;

        var cover = new BodyCover(parts.Where(part => part.Slot is HumanSlot.Body or HumanSlot.Hands or HumanSlot.Legs or HumanSlot.Feet
                                                      && !bodies.Contains(part.Slot))
            .SelectMany(part => part.Meshes).Where(mesh => mesh.Material.Surface == ViewerSurface.Skin));
        for (var i = 0; i < parts.Count; ++i)
            if (bodies.Contains(parts[i].Slot))
                parts[i] = (parts[i].Slot, parts[i].Meshes.Select(cover.Trim).OfType<ViewerMesh>().ToList());
    }

    /// <summary> Replaces the body of the game with the one in gear that is not shown. </summary>
    private static void AddHiddenSkins(List<(HumanSlot Slot, List<ViewerMesh> Meshes)> parts, Dictionary<HumanSlot, List<ViewerMesh>> skins)
    {
        if (skins.Count == 0)
            return;

        // What is visible already, so that no two skins are in the same place. A dress can have the legs in it too.
        var visible = parts.Where(part => part.Slot is HumanSlot.Body or HumanSlot.Hands or HumanSlot.Legs or HumanSlot.Feet
                                          && !skins.ContainsKey(part.Slot))
            .SelectMany(part => part.Meshes).Where(mesh => mesh.Material.Surface == ViewerSurface.Skin).ToList();
        foreach (var (slot, skin) in skins.OrderBy(item => item.Key is HumanSlot.Hands or HumanSlot.Feet)
                     .ThenByDescending(item => BodyCover.GetArea(item.Value)))
        {
            // Hands and feet have a shape that depends on the gear, such as for high heels, so two of them cannot be mixed.
            var index = parts.FindIndex(part => part.Slot == slot);
            if (slot is HumanSlot.Hands or HumanSlot.Feet && index >= 0
                                                          && GetOwnArea(slot, skin) <= BodyCover.GetArea(parts[index].Meshes) * SmallestSkinShare)
            {
                skins.Remove(slot);
                continue;
            }

            var cover = new BodyCover(visible);
            skins[slot] = skin.Select(cover.Trim).OfType<ViewerMesh>().ToList();
            visible.AddRange(skins[slot]);
        }

        var body = new BodyCover(visible);
        foreach (var (slot, skin) in skins)
        {
            var index = parts.FindIndex(part => part.Slot == slot);
            if (index < 0)
                parts.Add((slot, skin));
            else
                parts[index] = (slot, slot is HumanSlot.Hands or HumanSlot.Feet
                    ? skin
                    : [.. skin, .. parts[index].Meshes.Select(body.Fill).OfType<ViewerMesh>()]);
        }

        return;

        // Long boots and gloves can have some skin of the legs and arms in them, which is no foot or hand.
        float GetOwnArea(HumanSlot slot, List<ViewerMesh> skin)
        {
            var limb = new BodyCover(parts.Where(part => part.Slot == (slot == HumanSlot.Feet ? HumanSlot.Legs : HumanSlot.Body))
                .SelectMany(part => part.Meshes).Where(mesh => mesh.Material.Surface == ViewerSurface.Skin));
            return BodyCover.GetArea(skin.Select(limb.Fill).OfType<ViewerMesh>());
        }
    }

    /// <summary> The skin of the character in modded gear that is not shown. </summary>
    private List<ViewerMesh> ReadHiddenSkin(EquipSlot slot, IReadOnlySet<ViewerPart> shown, OutfitRules rules)
    {
        // Lalafell keep the body and underwear of the game.
        if (_race is GenderRace.LalafellMale or GenderRace.LalafellFemale)
            return [];

        var part = GearParts.First(item => item.Slot == slot).Part;
        if (shown.Contains(part) || !_worn.TryGetValue(part, out var pieces)
                                 || pieces.FirstOrDefault(piece => piece.IsModded) is not { } worn)
            return [];

        try
        {
            var source = CreateSource(worn, attribute => rules.IsHidden(GetHumanSlot(worn), attribute));
            if (FindSkinMaterialName(source.Model) is not { } name)
                return [];

            var hiddenPartCount = 0;
            var skin = ReadMeshes(source, _ => false, ref hiddenPartCount, name);
            if (hiddenPartCount == 0)
                return skin;

            // Gear can turn off the skin that it covers, which is still the best one for that place.
            var cover = new BodyCover(skin);
            return [.. skin, .. ReadMeshes(source with { IsHidden = _ => false }, _ => false, ref hiddenPartCount, name)
                .Select(cover.Fill).OfType<ViewerMesh>()];
        }
        catch (Exception ex)
        {
            AddProblem(worn.Name, ex);
            return [];
        }
    }

    /// <summary> Puts the weapons next to the character, on the side of the hand that holds them. </summary>
    private void AddWeapons(IEnumerable<ViewerPiece> pieces, ViewerBounds character, List<ViewerMesh> meshes,
        List<ViewerWeapon> weapons, ref int hiddenPartCount)
    {
        foreach (var weapon in pieces)
            try
            {
                var added = ReadMeshes(CreateSource(weapon, _ => false), _ => false, ref hiddenPartCount);
                if (GetBounds(added) is not { } bounds)
                    continue;

                // Characters look at the viewer, so their right hand is on the left side.
                var x = weapon.Slot == EquipSlot.OffHand
                    ? character.Maximum.X + WeaponDistance - bounds.Minimum.X
                    : character.Minimum.X - WeaponDistance - bounds.Maximum.X;
                var shift = new Vector3(x, character.Minimum.Y - bounds.Minimum.Y, character.Center.Z - bounds.Center.Z);
                // The bones of weapons have the same names as some of the character, so they get one of their own.
                var bone = $"{weapon.Slot}:{weapon.ModelPath}";
                var weights = new ViewerBoneWeights();
                weights.Bones[0] = GetBoneNumber(bone);
                weights.Amounts[0] = byte.MaxValue;
                weapons.Add(new ViewerWeapon(bone, shift, weapon.Gear.Id, weapon.Slot == EquipSlot.OffHand));
                meshes.AddRange(added.Select(mesh => mesh with
                {
                    Vertices = Array.ConvertAll(mesh.Vertices,
                        vertex => vertex with { Position = vertex.Position + shift, Weights = weights })
                }));
            }
            catch (Exception ex)
            {
                AddProblem(weapon.Name, ex);
            }
    }

    private static HumanSlot GetHumanSlot(ViewerPiece piece)
        => piece.IsGlasses ? HumanSlot.Glasses : piece.Gear.IsWeapon ? HumanSlot.Unknown : piece.Slot.ToHumanSlot();

    /// <param name="isTurnedOff"> Whether something else than the version of the item turns off an attribute. </param>
    private Source CreateSource(ViewerPiece piece, Func<string, bool> isTurnedOff)
    {
        var model = piece.Gear.IsWeapon ? ReadModel(piece.ModelPath) : ReadAdjustedModel(piece);
        var imc = FindImc(piece);
        var prefixes = PmpToggleBuilder.GetVariantPrefixes(piece.Gear.Slot);
        return new Source(piece.Name, piece.ModelPath, model, GetHumanSlot(piece),
            attribute => IsVariantPart(attribute, out var part)
                ? imc is { } entry && (entry.AttributeMask & (1 << part)) == 0
                : isTurnedOff(attribute),
            name => FindMaterial(name, piece, imc?.MaterialId),
            (material, index) => _dyes.GetRows(material, piece, index),
            name => GetMaterialFolder(ref name, piece) is var folder ? [$"{folder}v{imc?.MaterialId ?? 1:D4}/{name}"] : []);

        bool IsVariantPart(string attribute, out int part)
        {
            part = attribute.Length == 0 ? -1 : attribute[^1] - 'a';
            return part is >= 0 and < ImcEntry.NumAttributes
                   && prefixes.Any(prefix => attribute.Length == prefix.Length + 1
                                             && attribute.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    private Source CreateSource(CharacterModel model, OutfitRules rules)
        => new(model.IsTail ? "Tail" : model.IsNeck ? "Neck" : model.Slot.ToString(), model.ModelPath, ReadModel(model.ModelPath), model.Slot,
            attribute => model.IsNeck
                ? attribute != CharacterModel.NeckAttribute
                : _appearance.IsHidden(model, attribute) || rules.IsHidden(model.Slot, attribute),
            name => SkinMaterialNameRegex().Match(GamePathUtil.Normalize(name)) is { Success: true } skin
                ? FindSkinMaterial(skin.Groups["suffix"].Value)
                : _appearance.FindMaterial(model, name),
            (material, index) => _dyes.GetRows(material, model, index), name => _appearance.GetMaterialPaths(model, name));

    private MdlFile ReadModel(string path)
    {
        if (_models.TryGetValue((path, false), out var known))
            return known;

        var model = new MdlFile(_files.Read(path)
                                ?? throw new FileNotFoundException("The model is missing from the look and the game."));
        if (model.LodCount == 0)
            throw new InvalidDataException("The model is empty.");
        return _models[(path, false)] = model;
    }

    /// <summary> Gear that was made for another race changes its shape to fit the one that wears it, as in the game. </summary>
    private MdlFile ReadAdjustedModel(ViewerPiece piece)
    {
        var race = GetGearRace(piece.ModelPath);
        if (race == _race)
            return ReadModel(piece.ModelPath);
        if (_models.TryGetValue((piece.ModelPath, true), out var known))
        {
            if (_fitProblems.TryGetValue(piece.ModelPath, out var problem))
                AddProblem(problem);
            return known;
        }

        var model = new MdlFile(_files.Read(piece.ModelPath)
                                ?? throw new FileNotFoundException("The model is missing from the look and the game."));
        if (model.LodCount == 0)
            throw new InvalidDataException("The model is empty.");

        try
        {
            new RacialModelDeformer(_deformers.Value, race, _race).Apply(model, SnapshotRaceConverter.GetDefaultBone(piece.Slot));
        }
        catch (Exception ex)
        {
            _fitProblems[piece.ModelPath] = AddProblem($"{piece.Name} could not be fitted to the character", ex);
            // The model may be changed in part.
            return _models[(piece.ModelPath, true)] = ReadModel(piece.ModelPath);
        }

        return _models[(piece.ModelPath, true)] = model;
    }

    private GenderRace GetGearRace(string modelPath)
        => GearRaceRegex().Match(modelPath) is { Success: true } match
            ? (GenderRace)ushort.Parse(match.Groups["race"].Value, CultureInfo.InvariantCulture)
            : _race;

    /// <summary> Reads a piece of gear as it is in its file, to change it. </summary>
    /// <returns> The model, and how the points of its meshes are reshaped for the character. Without any, they stay as they are. </returns>
    internal (MdlFile Model, IReadOnlyDictionary<int, TransformMatrix[]> Matrices) ReadOriginalModel(string path)
    {
        var model = new MdlFile(_files.Read(path)
                                ?? throw new FileNotFoundException("The model is missing from the look and the game."));
        var race = GetGearRace(path);
        return race == _race || _fitProblems.ContainsKey(path) || GearModel.Parse(path) is not { } gear
            ? (model, new Dictionary<int, TransformMatrix[]>())
            : (model, new RacialModelDeformer(_deformers.Value, race, _race)
                .GetMatrices(model, SnapshotRaceConverter.GetDefaultBone(gear.Slot)));
    }

    private static string[] GetShapeNames(MdlFile model)
        => model.Shapes.Select(shape => shape.ShapeName).Distinct().ToArray();

    /// <param name="onlyMaterial"> Leaves out all parts with another material than this. </param>
    private List<ViewerMesh> ReadMeshes(Source source, Func<string, bool> isShapeShown, ref int hiddenPartCount,
        string? onlyMaterial = null)
    {
        var model = source.Model;
        var hiddenAttributes = 0u;
        for (var i = 0; i < Math.Min(model.Attributes.Length, 32); ++i)
            if (source.IsHidden(model.Attributes[i]))
                hiddenAttributes |= 1u << i;

        var shapes = model.Shapes.Where(shape => isShapeShown(shape.ShapeName)).ToArray();
        Report($"{Path.GetFileName(source.Path)}: hides [{string.Join(' ', model.Attributes.Where((_, i) => i < 32 && (hiddenAttributes & (1u << i)) != 0))}], "
               + $"shapes [{string.Join(' ', shapes.Select(shape => shape.ShapeName))}]");
        var result = new List<ViewerMesh>();
        foreach (var meshIndex in GetMeshIndices(model))
        {
            var mesh = model.Meshes[meshIndex];
            if (onlyMaterial != null && (mesh.MaterialIndex >= model.Materials.Length
                                         || model.Materials[mesh.MaterialIndex] != onlyMaterial))
                continue;

            var indices = ReadIndices(model, meshIndex, hiddenAttributes, shapes, ref hiddenPartCount);
            Report($"  {meshIndex}: {(mesh.MaterialIndex < model.Materials.Length ? model.Materials[mesh.MaterialIndex] : "no material")}, "
                   + $"{indices.Length} of {mesh.IndexCount}");
            if (indices.Length == 0 || mesh.VertexCount == 0 || ReadMaterial(source, mesh.MaterialIndex) is not { } material)
                continue;

            Report($"    {material.Description}");

            var vertices = GetVertices(source, meshIndex);
            if (material.Surface is ViewerSurface.Skin or ViewerSurface.Fur)
                AddNeck(vertices);
            var isTurned = TurnForward(vertices, indices);
            result.Add(new ViewerMesh(vertices, indices, material)
            {
                ModelPath = source.Path,
                MeshIndex = meshIndex,
                IsTurned = isTurned,
                IsGear = source.Path.StartsWith("chara/equipment/", StringComparison.OrdinalIgnoreCase)
                         && source.Slot is (HumanSlot.Body or HumanSlot.Hands or HumanSlot.Legs or HumanSlot.Feet),
                IsSkin = mesh.MaterialIndex < model.Materials.Length
                         && SkinMaterialNameRegex().IsMatch(GamePathUtil.Normalize(model.Materials[mesh.MaterialIndex]))
            });
        }

        return result;
    }

    private static ViewerBounds? GetBounds(IReadOnlyCollection<ViewerMesh> meshes)
    {
        if (meshes.Count == 0)
            return null;

        var minimum = new Vector3(float.MaxValue);
        var maximum = new Vector3(float.MinValue);
        foreach (var mesh in meshes)
            foreach (var index in mesh.Indices)
            {
                minimum = Vector3.Min(minimum, mesh.Vertices[index].Position);
                maximum = Vector3.Max(maximum, mesh.Vertices[index].Position);
            }

        return new ViewerBounds(minimum, maximum);
    }

    /// <summary> The visible meshes of the most detailed version. The others are for shadows, water and fog. </summary>
    internal static IEnumerable<int> GetMeshIndices(MdlFile model)
    {
        var lod = model.Lods[0];
        var result = Enumerable.Range(lod.MeshIndex, lod.MeshCount);
        if (model.ExtraLods.Length > 0)
        {
            var extra = model.ExtraLods[0];
            result = result.Concat(Enumerable.Range(extra.GlassMeshIndex, extra.GlassMeshCount))
                .Concat(Enumerable.Range(extra.MaterialChangeMeshIndex, extra.MaterialChangeMeshCount))
                .Concat(Enumerable.Range(extra.CrestChangeMeshIndex, extra.CrestChangeMeshCount));
        }

        return result.Where(index => index < model.Meshes.Length).Distinct();
    }

    private ViewerVertex[] GetVertices(Source source, int meshIndex)
    {
        var key = (source.Model, meshIndex);
        if (_vertices.TryGetValue(key, out var known))
            return known;

        var vertices = ReadVertices(source.Model, meshIndex);
        try
        {
            AddWeights(source.Model, meshIndex, vertices);
        }
        catch (Exception ex)
        {
            // It can still be shown, but does not move.
            AddProblem(source.Path, ex);
        }

        return _vertices[key] = vertices;
    }

    private void AddWeights(MdlFile model, int meshIndex, ViewerVertex[] vertices)
    {
        var weights = RacialModelDeformer.ReadWeights(model, model.Meshes[meshIndex],
            model.VertexDeclarations[meshIndex].VertexElements, 0);
        // There are hundreds of thousands of points, so this does not create anything for each of them.
        Span<(ushort Bone, float Weight)> shares = stackalloc (ushort, float)[ViewerBoneWeights.Count];
        for (var i = 0; i < vertices.Length; ++i)
        {
            // The strongest ones first. The ones that are equal stay in their order.
            var own = CollectionsMarshal.AsSpan(weights[i]);
            var total = 0f;
            for (var j = 0; j < own.Length; ++j)
            {
                var item = own[j];
                total += item.Weight;
                var place = j;
                for (; place > 0 && own[place - 1].Weight < item.Weight; --place)
                    own[place] = own[place - 1];
                own[place] = item;
            }

            if (total <= 0f)
                continue;

            var count = Math.Min(own.Length, shares.Length);
            for (var j = 0; j < count; ++j)
                shares[j] = (GetBoneNumber(own[j].Bone), own[j].Weight / total);
            vertices[i] = vertices[i] with { Weights = ViewerBoneWeights.Create(shares[..count]) };
        }
    }

    /// <summary> Finds how much of the skin of the body is the neck. That is the most at the border to the face. </summary>
    private void AddNeck(ViewerVertex[] vertices)
    {
        var neck = _boneNumbers.TryGetValue(NeckBone, out var number) ? number : -1;
        for (var i = 0; i < vertices.Length; ++i)
        {
            var weights = vertices[i].Weights;
            var amount = 0;
            for (var j = 0; j < ViewerBoneWeights.Count; ++j)
                if (weights.Amounts[j] > 0 && weights.Bones[j] == neck)
                    amount += weights.Amounts[j];
            vertices[i] = vertices[i] with { EyeSides = new Vector2(amount / (float)byte.MaxValue, 0f) };
        }
    }

    private ushort GetBoneNumber(string name)
    {
        if (_boneNumbers.TryGetValue(name, out var number))
            return number;

        number = checked((ushort)_bones.Count);
        _bones.Add(name);
        return _boneNumbers[name] = number;
    }

    private static ViewerVertex[] ReadVertices(MdlFile model, int meshIndex)
    {
        var mesh = model.Meshes[meshIndex];
        var elements = model.VertexDeclarations[meshIndex].VertexElements;
        var position = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Position)
                       ?? throw new InvalidDataException("The model has a mesh without positions.");
        var normal = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Normal);
        var upward = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Tangent1);
        var uvs = RacialModelDeformer.ReadUvs(model, mesh, elements, 0);
        var secondUvs = RacialModelDeformer.ReadSecondUvs(model, mesh, elements, 0);
        var color = RacialModelDeformer.Find(elements, MdlFile.VertexUsage.Color);
        var result = new ViewerVertex[mesh.VertexCount];
        for (var i = 0; i < result.Length; ++i)
        {
            var direction = Vector3.Zero;
            if (normal is { } element && RacialModelDeformer.TryReadDirection(
                    RacialModelDeformer.LocateElement(model, mesh, 0, element, i), element.Type, out var value))
                direction = value.AsVector3();
            var place = RacialModelDeformer
                .ReadVector(RacialModelDeformer.LocateElement(model, mesh, 0, position, i), position.Type).AsVector3();
            // One damaged point would leave the camera without a place to go.
            if (!float.IsFinite(place.LengthSquared()))
                place = Vector3.Zero;
            result[i] = new ViewerVertex(place, direction, GetUpward(i), uvs[i], secondUvs[i], GetEyeSides(place, i))
            {
                Color = GetColor(i)
            };
        }

        return result;

        // Pieces that meet, such as the face and the body, only look the same at the border with the directions of the model.
        Vector4 GetUpward(int vertex)
        {
            if (upward is not { } element || !RacialModelDeformer.TryReadDirection(
                    RacialModelDeformer.LocateElement(model, mesh, 0, element, vertex), element.Type, out var value))
                return Vector4.Zero;

            // Mods can also have something else here, which is not a direction.
            var length = value.AsVector3().Length();
            return length is > 0.9f and < 1.1f && MathF.Abs(value.W) > 0.5f
                ? new Vector4(value.AsVector3() / length, MathF.Sign(value.W))
                : Vector4.Zero;
        }

        Vector4 GetColor(int vertex)
        {
            if (color is not { Type: (byte)MdlFile.VertexType.NByte4 } colors)
                return Vector4.One;

            var data = RacialModelDeformer.LocateElement(model, mesh, 0, colors, vertex);
            return new Vector4(data[0], data[1], data[2], data[3]) / byte.MaxValue;
        }

        // The game mixes the colors of both eyes by the red and green of the model, wherever the eye is. Modded faces often
        // have the same there for both eyes, and then both of them get the same color.
        Vector2 GetEyeSides(Vector3 place, int vertex)
        {
            // Characters look along the third axis, so their left side is where the first one is positive.
            if (color is not { Type: (byte)MdlFile.VertexType.NByte4 } sides)
                return place.X > 0f ? Vector2.UnitX : Vector2.UnitY;

            var data = RacialModelDeformer.LocateElement(model, mesh, 0, sides, vertex);
            var amounts = new Vector2(data[0], data[1]) / byte.MaxValue;
            return amounts * amounts;
        }
    }

    private static ushort[] ReadIndices(MdlFile model, int meshIndex, uint hiddenAttributes,
        IReadOnlyCollection<MdlFile.Shape> shapes, ref int hiddenPartCount)
    {
        var mesh = model.Meshes[meshIndex];
        var data = model.RemainingData.AsSpan(checked((int)(model.IndexOffset[0] + mesh.StartIndex * sizeof(ushort))),
            checked((int)mesh.IndexCount * sizeof(ushort)));
        var all = new ushort[mesh.IndexCount];
        for (var i = 0; i < all.Length; ++i)
            all[i] = BinaryPrimitives.ReadUInt16LittleEndian(data[(i * sizeof(ushort))..]);

        // Shapes replace some corners of the triangles with other points.
        foreach (var shape in shapes)
            foreach (var part in model.ShapeMeshes.Skip(shape.ShapeMeshStartIndex[0]).Take(shape.ShapeMeshCount[0]))
            {
                if (part.MeshIndexOffset != mesh.StartIndex)
                    continue;

                foreach (var value in model.ShapeValues.Skip((int)part.ShapeValueOffset).Take((int)part.ShapeValueCount))
                    if (value.BaseIndicesIndex < all.Length && value.ReplacingVertexIndex < mesh.VertexCount)
                        all[value.BaseIndicesIndex] = value.ReplacingVertexIndex;
            }

        var result = new List<ushort>(all.Length);
        if (mesh.SubMeshCount == 0)
            AddRange(0, mesh.IndexCount);

        foreach (var part in model.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount))
        {
            if (part.IndexCount == 0)
                continue;

            if ((part.AttributeIndexMask & hiddenAttributes) != 0)
                ++hiddenPartCount;
            else
                AddRange(part.IndexOffset - (long)mesh.StartIndex, part.IndexCount);
        }

        return result.ToArray();

        void AddRange(long start, uint count)
        {
            // Damaged models can have parts that reach out of the mesh, or triangles with points that do not exist.
            var end = Math.Min(start + count, all.Length);
            for (var i = Math.Max(start, 0); i + 3 <= end; i += 3)
                if (all[i] < mesh.VertexCount && all[i + 1] < mesh.VertexCount && all[i + 2] < mesh.VertexCount)
                    result.AddRange(all.AsSpan((int)i, 3));
        }
    }

    /// <summary> Makes all triangles counterclockwise when seen from the side that the normals point to. </summary>
    /// <returns> Whether they were not before. </returns>
    private static bool TurnForward(ViewerVertex[] vertices, ushort[] indices)
    {
        var balance = 0;
        for (var i = 0; i < indices.Length; i += 3)
        {
            var (a, b, c) = (vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]);
            var facing = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            balance += Math.Sign(Vector3.Dot(facing, a.Normal + b.Normal + c.Normal));
        }

        if (balance >= 0)
            return false;

        for (var i = 0; i < indices.Length; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        return true;
    }

    /// <summary> The materials and parts of the version of the item that is worn. </summary>
    private ImcEntry? FindImc(ViewerPiece piece)
    {
        if (piece.Variant is not { } variant)
            return null;

        var identifier = piece.Gear.GetPartOwner().ToImc(variant);
        if (_files.Look.Manipulations.TryGetValue(identifier, out var changed))
            return changed;
        if (_files.Game.ReadFile(identifier.GamePathString()) is not { } data)
            return null;

        var entry = ImcFile.GetEntry(data, identifier.EquipSlot, variant, out var exists);
        return exists ? entry : null;
    }

    /// <summary> The material, or null for one that is not drawn. </summary>
    private ViewerMaterial? ReadMaterial(Source source, int index)
    {
        var name = index < source.Model.Materials.Length ? source.Model.Materials[index] : string.Empty;
        var key = (source.Path, source.Slot, index);
        if (_materials.TryGetValue(key, out var known))
        {
            foreach (var problem in known.Problems)
                AddProblem(problem);
            return known.Material;
        }

        if (!HasMaterial(source, name))
        {
            AddMissingMaterial(source, name);
            return null;
        }

        var others = _problems;
        _problems = [];

        try
        {
            var path = source.FindMaterial(name) ?? throw new FileNotFoundException("The material is missing.");
            var material = new MtrlFile(_files.Read(path) ?? throw new FileNotFoundException("The material is missing."));
            var result = CreateMaterial(material, path, source, source.GetRows(material, index));
            if (result != null)
                result = result with { Path = path, Description = Describe(path, material, result) };
            _materials[key] = (result, [.. _problems]);
            return result;
        }
        catch (Exception ex)
        {
            AddProblem(name, ex);
            // These lie in front of the eyes, which would be hidden without a material that says what to leave out.
            if (source.Slot == HumanSlot.Face && FaceDetailMaterialNameRegex().IsMatch(name))
            {
                _materials[key] = (null, [.. _problems]);
                return null;
            }

            // The shape is still worth showing.
            return ViewerMaterial.Unknown;
        }
        finally
        {
            foreach (var problem in _problems)
                if (!others.Contains(problem))
                    others.Add(problem);
            _problems = others;
        }
    }

    private string Describe(string path, MtrlFile material, ViewerMaterial result)
    {
        var textures = material.ShaderPackage.Samplers.Where(sampler => sampler.TextureIndex < material.Textures.Length)
            .Select(sampler => $"{sampler.SamplerId:X8} {material.Textures[sampler.TextureIndex].Path}");
        var constants = material.ShaderPackage.Constants
            .Select(constant => $"{constant.Id:X8}={string.Join('/', material.GetConstantValue<float>(constant).ToArray())}");
        var keys = material.ShaderPackage.ShaderKeys.Select(key => $"{key.Key:X8}={key.Value:X8}");
        return $"{path}{(_files.IsModded(path) ? " modded" : "")}, {material.ShaderPackage.Name} as {result.Surface}, flags {material.ShaderPackage.Flags:X}, "
               + $"textures [{string.Join(", ", textures)}], settings [{string.Join(' ', constants)}], keys [{string.Join(' ', keys)}], "
               + $"normal {result.Normal?.Format}, diffuse {result.Diffuse?.Format}, mask {result.Mask?.Format}, colors {result.Rows != null}";
    }

    private string? FindMaterial(string name, ViewerPiece piece, byte? materialId)
    {
        name = GamePathUtil.Normalize(name);
        if (name.StartsWith("chara/", StringComparison.OrdinalIgnoreCase))
            return _files.Exists(name) ? name : null;
        if (SkinMaterialNameRegex().Match(name) is { Success: true } skin)
            return FindSkinMaterial(skin.Groups["suffix"].Value);

        // All machinists share one of the materials of their weapons.
        if (piece.Gear is { IsWeapon: true } weapon && weapon.Id.Id / 100 == 20 && name.EndsWith("_c.mtrl", StringComparison.OrdinalIgnoreCase))
            return GamePaths.Mtrl.Weapon(2001, 1, 1, "c");

        var folder = GetMaterialFolder(ref name, piece);
        if (materialId is { } id && $"{folder}v{id:D4}/{name}" is var path && _files.Exists(path))
            return path;

        // Without the version, or with one that has no such material, what the snapshot has is the best guess.
        return FindModded(modded => modded.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                                    && modded.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase))
               ?? (_files.Exists($"{folder}v0001/{name}") ? $"{folder}v0001/{name}" : null);
    }

    /// <summary> Where the materials of gear are. The name can change, as the second weapon of some pairs uses those of the first one. </summary>
    private static string GetMaterialFolder(ref string name, ViewerPiece piece)
    {
        name = GamePathUtil.Normalize(name);
        var gear = piece.Gear;
        if (!gear.IsWeapon)
            return $"{(gear.Slot.IsAccessory() ? "chara/accessory/a" : "chara/equipment/e")}{gear.Id.Id:D4}/material/";

        var owner = gear.GetPartOwner();
        if (owner != gear)
            name = name.Replace($"mt_w{gear.Id.Id:D4}", $"mt_w{owner.Id.Id:D4}", StringComparison.OrdinalIgnoreCase);
        return $"chara/weapon/w{owner.Id.Id:D4}/obj/body/b{owner.Body.Id:D4}/material/";
    }

    /// <summary> Skin that is part of gear is the one of the character, no matter which race the gear was made for. </summary>
    private string? FindSkinMaterial(string suffix)
    {
        var races = new List<GenderRace> { _race };
        // Female Roegadyn share the skin of Highlanders.
        if (_race == GenderRace.RoegadynFemale)
            races.Add(GenderRace.HighlanderFemale);
        races.AddRange(_race.Dependencies());
        races.Add(GenderRace.MidlanderMale);

        // Some clans, such as Xaela, use the second body for their own skin.
        var clan = SnapshotRaceConverter.GetClan(_files.Look.Design).Clan;
        string[] bodies = clan == SubRace.Xaela ? ["0101", "0001"] : ["0001", "0101"];
        foreach (var body in bodies)
        {
            var paths = races.Distinct().Select(race => race.ToRaceCode())
                .Select(race => $"chara/human/c{race}/obj/body/b{body}/material/v0001/mt_c{race}b{body}_{suffix}.mtrl").ToArray();
            if ((paths.FirstOrDefault(path => _files.IsModded(path) && _files.HasContent(path)) ?? paths.FirstOrDefault(_files.HasContent)) is { } found)
                return found;
        }

        // Mods can bring the skins of many races, so the ones of the same gender come first.
        var isFemale = _race.Split().Item1 == Gender.Female;
        return _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys)
                   .Select(path => (Path: path, Match: SnapshotRaceConverter.SkinMaterialRegex().Match(path)))
                   .Where(item => item.Match.Success && _files.HasContent(item.Path)
                                  && string.Equals(item.Match.Groups["suffix"].Value, suffix, StringComparison.OrdinalIgnoreCase))
                   .OrderByDescending(item => GetGender(item.Path) == isFemale)
                   .Select(item => item.Path).FirstOrDefault()
               // Mods for a body that is not in the snapshot still have the usual skin.
               ?? (suffix != "a" ? FindSkinMaterial("a") : null);

        static bool? GetGender(string path)
            => HumanRaceRegex().Match(path) is { Success: true } match
                ? ushort.Parse(match.Groups["race"].Value, CultureInfo.InvariantCulture) / 100 % 2 == 0
                : null;
    }

    private string? FindModded(Func<string, bool> isMatch)
        => _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys).FirstOrDefault(isMatch);

    private ViewerMaterial? CreateMaterial(MtrlFile material, string path, Source source, ViewerColorRow[]? rows)
    {
        // These only darken what is behind them.
        if (material.ShaderPackage.Name == "characterocclusion.shpk")
            return null;

        var surface = CharacterAppearance.GetSurface(material, _race, path);
        // Only faces have lips.
        if (surface == ViewerSurface.Face && source.Slot != HumanSlot.Face)
            surface = ViewerSurface.Skin;

        var flags = new Penumbra.GameData.Files.MaterialStructs.ShaderFlags(material.ShaderPackage.Flags);
        var index = ReadTexture(material, ShpkFile.IndexSamplerId);
        var isSkin = surface is ViewerSurface.Skin or ViewerSurface.Face or ViewerSurface.Fur;
        return new ViewerMaterial(surface,
            flags.EnableTransparency || material.ShaderPackage.Name is "characterglass.shpk" or "charactertransparency.shpk",
            flags.HideBackfaces)
        {
            Normal = ReadTexture(material, ShpkFile.NormalSamplerId),
            Index = index,
            Mask = ReadTexture(material, ShpkFile.MaskSamplerId),
            Diffuse = ReadTexture(material, ShpkFile.DiffuseSamplerId),
            Specular = ReadTexture(material, surface == ViewerSurface.Reflection ? ReflectionSamplerId : ShpkFile.SpecularSamplerId),
            FacePaint = surface == ViewerSurface.Face && _appearance.FacePaintPath is { } paint ? ReadTexture(paint) : null,
            LegacyTattoo = surface == ViewerSurface.Skin && _appearance.LegacyTattooPath is { } tattoo
                ? ReadTexture(tattoo)
                : null,
            MirrorsFacePaint = _appearance.MirrorsFacePaint,
            AlphaThreshold = ReadConstant(material, AlphaThresholdId) is { Length: > 0 } threshold
                ? threshold[0]
                : ViewerMaterial.DefaultAlphaThreshold,
            Glow = surface is ViewerSurface.Eye or ViewerSurface.Reflection || CharacterAppearance.IsGlowingSkin(material)
                ? ReadColor(material, EmissiveColorId) ?? Vector3.Zero
                : Vector3.Zero,
            EyeWhite = ReadColor(material, WhiteEyeColorId) ?? Vector3.One,
            // The setting is the square root of what the game uses.
            Tint = surface is ViewerSurface.Gear or ViewerSurface.Stockings or ViewerSurface.Reflection
                ? Vector3.One
                : ReadColor(material, DiffuseColorId) is { } tint ? Vector3.Min(tint * tint, new Vector3(4f)) : Vector3.One,
            NormalScale = isSkin ? _appearance.MuscleTone : ReadNumber(material, NormalScaleId, 1f),
            LipRoughness = ReadNumber(material, LipRoughnessId, 0.7f),
            SkinTile = isSkin && ReadConstant(material, TileIndexId) is { Length: > 0 } tile
                              && ReadConstant(material, TileScaleId) is { Length: > 1 } scale
                ? new Vector4(tile[0], ReadNumber(material, TileAlphaId, 1f), scale[0], scale[1])
                : Vector4.Zero,
            Sheen = new Vector3(ReadNumber(material, SheenRateId, 0f), ReadNumber(material, SheenTintRateId, 0f),
                ReadNumber(material, SheenApertureId, 1f)),
            EyeSphere = surface == ViewerSurface.Eye && ReadConstant(material, SphereIndexId) is { Length: > 0 } sphere
                ? new Vector2(sphere[0], (ReadColor(material, SphereColorId) ?? Vector3.One).X)
                : Vector2.Zero,
            // Some mods have numbers here that only make sense for other shaders.
            IrisDepth = surface == ViewerSurface.Eye
                ? Math.Clamp(ReadNumber(material, IrisThicknessId, 0f), 0f, 1f) * IrisDepth
                : 0f,
            HasVertexColors = surface == ViewerSurface.Gear
                              && material.ShaderPackage.ShaderKeys.Any(key => key is { Key: VertexColorKey, Value: VertexColorIsColor }),
            Rows = rows,
            HasIndexRows = index != null,
            TakesPictures = surface == ViewerSurface.Gear && index != null && SkinStamper.CanChangeGear(material),
            Colors = _appearance.Colors
        };
    }

    /// <summary> A setting of the shader, or nothing if the material does not have it. </summary>
    private static ReadOnlySpan<float> ReadConstant(MtrlFile material, uint id)
    {
        foreach (var constant in material.ShaderPackage.Constants)
            if (constant.Id == id)
                return material.GetConstantValue<float>(constant);
        return [];
    }

    private static float ReadNumber(MtrlFile material, uint id, float fallback)
        => ReadConstant(material, id) is { Length: > 0 } value && float.IsFinite(value[0]) ? value[0] : fallback;

    private static Vector3? ReadColor(MtrlFile material, uint id)
        => ReadConstant(material, id) is { Length: >= 3 } value ? Vector3.Max(new Vector3(value), Vector3.Zero) : null;

    private ViewerTexture? ReadTexture(MtrlFile material, uint samplerId)
    {
        foreach (var sampler in material.ShaderPackage.Samplers)
        {
            if (sampler.SamplerId != samplerId || sampler.TextureIndex >= material.Textures.Length)
                continue;

            var texture = material.Textures[sampler.TextureIndex];
            GamePaths.Tex.HandleDx11Path(texture, out var path);
            path = GamePathUtil.Normalize(path);
            path = _files.Exists(path) ? path : GamePathUtil.Normalize(texture.Path);
            // Tools put this where a material has no texture.
            return path.EndsWith("/dummy.tex", StringComparison.OrdinalIgnoreCase) && !_files.IsModded(path) ? null : ReadTexture(path);
        }

        return null;
    }

    private ViewerTexture? ReadTexture(string path)
    {
        if (_textures.TryGetValue(path, out var known))
        {
            if (known == null)
                AddProblem(_textureProblems[path]);
            return known;
        }

        try
        {
            return _textures[path] = _files.FindOnDisk(path) is { } file
                ? ViewerTexture.Read(file, LargestTexture)
                : ViewerTexture.Parse(_files.Read(path) ?? throw new FileNotFoundException("The texture is missing."), LargestTexture);
        }
        catch (Exception ex)
        {
            _textureProblems[path] = AddProblem(path, ex);
            return _textures[path] = null;
        }
    }

    /// <summary> The fabric patterns, which all gear shares. </summary>
    private ViewerTextureArray? ReadTiles(IEnumerable<ViewerMesh> meshes, string path)
    {
        var isUsed = path == SpheresPath
            ? meshes.Any(mesh => mesh.Material.EyeSphere.Y != 0f || mesh.Material.Rows?.Any(row => row.SphereAmount != 0f) == true)
            : meshes.Any(mesh => mesh.Material.Rows != null || mesh.Material.SkinTile.Y > 0f);
        if (!isUsed)
            return null;
        if (_textureArrays.TryGetValue(path, out var known))
            return known;

        try
        {
            return _textureArrays[path] = _files.Read(path) is { } data ? ViewerTextureArray.Parse(data) : null;
        }
        catch (Exception ex)
        {
            // The fabric is only smooth without them, so this is not worth a warning.
            PluginLog.Debug($"[Viewer] Could not read '{path}': {ex}");
            return _textureArrays[path] = null;
        }
    }

    /// <summary> Finds the skeletons for everything that the look has on, even if it is not shown. </summary>
    internal CharacterSkeletons CreateSkeletons()
    {
        var ids = _appearance.Models.Where(model => model.Slot is HumanSlot.Face or HumanSlot.Hair)
            .DistinctBy(model => model.Slot).ToDictionary(model => model.Slot, model => model.Id);
        foreach (var piece in _worn.Values.SelectMany(pieces => pieces))
            if (piece is { IsGlasses: false, Slot: EquipSlot.Head or EquipSlot.Body })
                ids[piece.Slot.ToHumanSlot()] = piece.Gear.Id;
        return new CharacterSkeletons(_files, _race, ids);
    }

    internal LookFiles Files
        => _files;

    internal GenderRace Race
        => _race;

    /// <summary> The models of the weapons that the character has. </summary>
    internal IEnumerable<(PrimaryId Id, bool IsOffHand)> Weapons
        => _worn.GetValueOrDefault(ViewerPart.Weapons, []).Select(piece => (piece.Gear.Id, piece.Slot == EquipSlot.OffHand));

    private void Report(string line)
        => _report.Add(line);

    private string AddProblem(string name, Exception exception)
    {
        var problem = $"{Path.GetFileName(name)}: {exception.Message}";
        AddProblem(problem);
        PluginLog.Verbose($"[Viewer] Could not read '{name}': {exception}");
        return problem;
    }

    private void AddProblem(string problem)
    {
        if (!_problems.Contains(problem))
            _problems.Add(problem);
    }

    [GeneratedRegex(@"^mt_c\d{4}b\d{4}_(?<suffix>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex SkinMaterialNameRegex();

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex HumanRaceRegex();

    [GeneratedRegex(@"_etc_[a-z]\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex FaceDetailMaterialNameRegex();

    [GeneratedRegex(@"/c(?<race>\d{4})[ea]\d{4}_[a-z]{3}\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex GearRaceRegex();
}
