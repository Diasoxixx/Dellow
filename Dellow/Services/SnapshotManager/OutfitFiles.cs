using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Look = Dellow.Services.SnapshotManager.SnapshotMixer.Look;

namespace Dellow.Services.SnapshotManager;

/// <summary>
/// Knows which pieces of an outfit show each file of a look. The names of files do not always say that, so this follows
/// the models to their materials, and these to their textures.
/// </summary>
internal sealed partial class OutfitFiles
{
    private readonly LookFiles _files;
    private readonly ILookup<string, string> _gearMaterials;
    private readonly ILookup<string, string> _bodyMaterials;
    private readonly List<OutfitModel> _models = [];
    private readonly Dictionary<string, RaceConversionParts> _users = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RaceConversionParts> _sets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _characterFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _textures = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="Materials"> The materials with the names that the model has for them. </param>
    public sealed record OutfitModel(string Path, RaceConversionParts Part, string[] Materials);

    /// <param name="other"> The look that this one is combined with. </param>
    /// <param name="shown"> The pieces that are taken from this look. </param>
    public OutfitFiles(GameRaceData game, Look look, Look other, RaceConversionParts shown)
    {
        _files = new LookFiles(game, look);
        var allPaths = GetPaths(look).Concat(GetPaths(other)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _gearMaterials = allPaths.Select(path => (Path: path, Match: GearMaterialRegex().Match(path)))
            .Where(item => item.Match.Success)
            .ToLookup(item => item.Match.Groups["folder"].Value + item.Match.Groups["name"].Value, item => item.Path,
                StringComparer.OrdinalIgnoreCase);
        _bodyMaterials = GetPaths(look).Where(SnapshotMixer.IsSharedBodyMaterial)
            .ToLookup(path => SnapshotRaceConverter.SkinMaterialRegex().Match(path).Groups["suffix"].Value,
                StringComparer.OrdinalIgnoreCase);

        foreach (var path in GetPaths(look).Where(path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
            if ((GetUsers(path) | GuessUsers(path)) is var part and not RaceConversionParts.None)
                AddModel(path, part);

        // Snapshots do not say which unmodded pieces are worn, but these can use files that a mod for another piece changed.
        GenderRace[] races = [GetRace(look), GetRace(other)];
        foreach (var set in allPaths.Select(path => SetRegex().Match(path)).Where(match => match.Success)
                     .DistinctBy(match => match.Value, StringComparer.OrdinalIgnoreCase))
        {
            var id = new PrimaryId(ushort.Parse(set.Groups["id"].Value, CultureInfo.InvariantCulture));
            foreach (var slot in Names.SuffixToEquipSlot.Values
                         .Where(slot => slot.IsAccessory() == set.Groups["accessory"].Success
                                        && shown.HasFlag(SnapshotMixer.GetPart(slot))))
                foreach (var path in races.Where(race => race != GenderRace.Unknown)
                             .Select(race => GamePaths.Mdl.Gear(id, _files.FindGearRace(race, id, slot), slot)).Distinct())
                    if (!_files.IsModded(path) && game.FileExists(path))
                        AddModel(path, SnapshotMixer.GetPart(slot));
        }

        foreach (var model in _models)
            foreach (var material in model.Materials.SelectMany(name => FindMaterials(model.Path, name)))
                AddUsers(_users, material, model.Part);
        foreach (var material in _users.Keys.Where(IsMaterial).ToArray())
            foreach (var texture in GetTextures(material))
                AddUsers(_users, texture, _users[material]);

        foreach (var material in GetPaths(look).Where(path => IsMaterial(path) && !_users.ContainsKey(path)
                                                                               && path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _characterFiles.Add(material);
            _characterFiles.UnionWith(GetTextures(material).Where(texture => !_users.ContainsKey(texture)));
        }

        return;

        static GenderRace GetRace(Look look)
        {
            var (clan, female) = SnapshotRaceConverter.GetClan(look.Design);
            return SnapshotRaceConverter.GetGenderRace(clan, female);
        }
    }

    public IReadOnlyList<OutfitModel> Models
        => _models;

    public byte[]? Read(string path)
        => _files.Read(path);

    /// <summary> All materials that the snapshot has or that the pieces use. </summary>
    public IEnumerable<string> Materials
        => _users.Keys.Union(GetPaths(_files.Look), StringComparer.OrdinalIgnoreCase).Where(IsMaterial);

    /// <summary> Whether a model or material of these pieces uses a file. </summary>
    public bool IsUsedBy(string path, RaceConversionParts parts)
        => (GetUsers(path) & parts) != 0;

    /// <summary> The same for files that nothing is known to use, which may still be needed. </summary>
    public bool MayBeUsedBy(string path, RaceConversionParts parts)
        => GetUsers(path) == RaceConversionParts.None
           && GuessUsers(path) is var guess && (guess == RaceConversionParts.None || (guess & parts) != 0);

    /// <summary>
    /// Whether a file only shows the skin, hair or face of the character of this look, and none of these pieces. Body mods have
    /// folders of their own for that.
    /// </summary>
    public bool IsOfCharacter(string path)
        => _characterFiles.Contains(path);

    private RaceConversionParts GetUsers(string path)
        => _users.GetValueOrDefault(path)
           // Weapons have a folder of their own, but other pieces can use its files as well.
           | (path.StartsWith("chara/weapon/", StringComparison.OrdinalIgnoreCase)
               ? RaceConversionParts.Weapons
               : RaceConversionParts.None);

    /// <summary> The paths where a material of a model can be, because each version of an item has its own folder. </summary>
    public IEnumerable<string> FindMaterials(string modelPath, string name)
    {
        name = GamePathUtil.Normalize(name);
        if (SnapshotMixer.IsFullPath(name))
            return [name];
        if (SkinMaterialNameRegex().Match(name) is { Success: true } skin)
            return _bodyMaterials[skin.Groups["suffix"].Value];

        var folder = $"{modelPath[..modelPath.LastIndexOf("/model/", StringComparison.OrdinalIgnoreCase)]}/material/";
        return _gearMaterials[folder + name].Union(
            Enumerable.Range(1, byte.MaxValue).Select(version => $"{folder}v{version:D4}/{name}")
                .Where(_files.Game.FileExists), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> Whether a material looks the same in both looks. </summary>
    public bool HasSameMaterial(OutfitFiles other, string path)
        => string.Equals(GetContent(path), other.GetContent(path), StringComparison.OrdinalIgnoreCase)
           && GetTextures(path).Select(GetContent)
               .SequenceEqual(other.GetTextures(path).Select(other.GetContent), StringComparer.OrdinalIgnoreCase);

    /// <summary> The hash of the file at a path, or the path of the game file. </summary>
    private string GetContent(string path)
        => _files.Look.Files.TryGetValue(path, out var hash) ? hash : _files.Look.Swaps.GetValueOrDefault(path, path);

    private void AddModel(string path, RaceConversionParts part)
    {
        AddUsers(_users, path, part);
        if (SetRegex().Match(path) is { Success: true } set && _files.IsModded(path))
            AddUsers(_sets, set.Value, part);

        try
        {
            if (_files.Read(path) is { } data)
                _models.Add(new OutfitModel(path, part, new MdlFile(data).Materials));
        }
        catch (Exception ex)
        {
            // The names of the files still say something about where they belong.
            PluginLog.Warning($"Could not read the materials of '{path}': {ex}");
        }
    }

    private string[] GetTextures(string material)
    {
        if (_textures.TryGetValue(material, out var known))
            return known;

        try
        {
            return _textures[material] = _files.Read(material) is { } data
                ? Array.ConvertAll(new MtrlFile(data).Textures, texture =>
                {
                    GamePaths.Tex.HandleDx11Path(texture, out var path);
                    return _files.Exists(path) ? path : texture.Path;
                })
                : [];
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"Could not read the textures of '{material}': {ex}");
            return _textures[material] = [];
        }
    }

    /// <summary> Finds the pieces that a file is made for by its path. </summary>
    private RaceConversionParts GuessUsers(string path)
    {
        if (SkeletonRegex().Match(path) is { Success: true } skeleton)
            return SnapshotMixer.GetPart(Names.SuffixToEquipSlot[skeleton.Groups["slot"].Value.ToLowerInvariant()]);
        if (SetRegex().Match(path) is not { Success: true } set)
            return RaceConversionParts.None;
        if (set.Groups["accessory"].Success)
            return RaceConversionParts.Accessories;

        // Effects have no slot in their name. They are most likely for what the mods change in the same folder.
        return SlotNameRegex().Match(path) is { Success: true } name
            ? SnapshotMixer.GetPart(Names.SuffixToEquipSlot[name.Groups["slot"].Value.ToLowerInvariant()])
            : _sets.GetValueOrDefault(set.Value);
    }

    private static bool IsMaterial(string path)
        => path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase);

    private static void AddUsers(Dictionary<string, RaceConversionParts> all, string path, RaceConversionParts users)
        => all[path] = all.GetValueOrDefault(path) | users;

    private static IEnumerable<string> GetPaths(Look look)
        => look.Files.Keys.Concat(look.Swaps.Keys);

    [GeneratedRegex(@"^chara/(equipment/e|(?<accessory>accessory/a))(?<id>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex SetRegex();

    [GeneratedRegex(@"^chara/human/c\d{4}/skeleton/(?<slot>met|top)/", RegexOptions.IgnoreCase)]
    private static partial Regex SkeletonRegex();

    [GeneratedRegex(@"_(?<slot>met|top|glv|dwn|sho)[_.][^/]*$", RegexOptions.IgnoreCase)]
    private static partial Regex SlotNameRegex();

    [GeneratedRegex(@"^(?<folder>chara/.+?/material/)v\d{4}/(?<name>.+\.mtrl)$", RegexOptions.IgnoreCase)]
    private static partial Regex GearMaterialRegex();

    [GeneratedRegex(@"^mt_c\d{4}b\d{4}_(?<suffix>.+)\.mtrl$", RegexOptions.IgnoreCase)]
    internal static partial Regex SkinMaterialNameRegex();
}
