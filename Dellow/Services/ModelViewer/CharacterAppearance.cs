using System.Text.RegularExpressions;
using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

/// <summary> A model that belongs to the character instead of to the outfit. </summary>
/// <param name="Slot"> Face, Hair or Ear, where the last one is for the long ears of Viera. Unknown for the others. </param>
/// <param name="IsNeck"> Whether it is the ring of skin that closes the gap between the head and the body. </param>
internal sealed record CharacterModel(HumanSlot Slot, PrimaryId Id, string ModelPath, bool IsTail, bool IsNeck = false)
{
    /// <summary> The model of the neck can have others, for gaps next to gear that the game only shows at times. </summary>
    public const string NeckAttribute = "atr_cn_neck";
}

/// <summary> Finds the face, hair, tail and colors that were picked for the character of a look. </summary>
internal sealed partial class CharacterAppearance
{
    private const ushort SecondClanOffset = 100;
    // Eye shape and mouth share their byte with another option, which has the highest bit.
    private const byte NumberMask = 0x7F;
    private const int TonedColorCount = 128;
    private const float DarkToneStrength = 0.6f;
    private const float LightToneStrength = 0.3f;

    private static readonly PrimaryId NeckId = 2;

    private const uint SkinTypeKey = 0x380CAED0;
    private const uint FaceSkin = 0xF5673524;
    private const uint BodySkin = 0x2BDB45F1;
    private const uint EmissiveSkin = 0x72E697CD;
    private const uint HairTypeKey = 0x24826489;
    private const uint FaceHair = 0x6E5B8F10;

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly SubRace _clan;
    private readonly bool _isFemale;
    private readonly JObject? _customize;
    private readonly JObject? _parameters;
    private readonly List<string> _problems = [];

    public CharacterAppearance(LookFiles files, GenderRace race)
    {
        _files = files;
        _race = race;
        _customize = files.Look.Design["Customize"] as JObject;
        _parameters = files.Look.Design["Parameters"] as JObject;
        _clan = (SubRace)GetValue(CustomizeIndex.Clan);
        _isFemale = GetValue(CustomizeIndex.Gender) == 1;

        Models = FindModels();
        Colors = ReadColors();
        MirrorsFacePaint = GetValue(CustomizeIndex.FacePaintReversed) != 0;
        if ((GetValue(CustomizeIndex.FacePaint) & NumberMask) is var paint and not 0)
            FacePaintPath = FindTexture(GamePaths.Tex.FaceDecal((byte)paint), "Face paint");
        if (GetValue(CustomizeIndex.LegacyTattoo) != 0)
            LegacyTattooPath = FindTexture(GamePaths.Tex.LegacyDecal, "Legacy tattoo");
    }

    /// <summary> What could not be found. The rest is still worth showing. </summary>
    public IReadOnlyList<string> Problems
        => _problems;

    /// <summary> The models that exist. </summary>
    public IReadOnlyList<CharacterModel> Models { get; }

    public ViewerColors Colors { get; }

    public string? FacePaintPath { get; }

    /// <summary> Whether the face paint is on the other side. </summary>
    public bool MirrorsFacePaint { get; }

    public string? LegacyTattooPath { get; }

    /// <summary> How the shader of a material treats its textures. </summary>
    /// <param name="path"> Where the material is, which tells what it is for if the shader is not known. </param>
    public static ViewerSurface GetSurface(MtrlFile material, GenderRace race, string path)
    {
        switch (GetShaderName(material))
        {
            case "skin":
                return GetSkin();
            case "hair":
                return GetHair();
            case "iris":
                return ViewerSurface.Eye;
            case "characterstockings":
                return ViewerSurface.Stockings;
            case "charactertattoo":
                return ViewerSurface.Tattoo;
            case "characterreflection":
                return ViewerSurface.Reflection;
            case { } name when name.StartsWith("character", StringComparison.Ordinal):
                return ViewerSurface.Gear;
        }

        // Mods can bring a shader with any name. Most are a changed one of the game, so they still have its keys.
        if (FindKey(SkinTypeKey) != null)
            return GetSkin();
        if (FindKey(HairTypeKey) != null)
            return GetHair();
        if (!path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase))
            return ViewerSurface.Gear;
        if (path.Contains("_iri_", StringComparison.OrdinalIgnoreCase))
            return ViewerSurface.Eye;
        if (path.Contains("_etc_", StringComparison.OrdinalIgnoreCase))
            return ViewerSurface.FaceHair;
        if (path.Contains("/obj/body/", StringComparison.OrdinalIgnoreCase))
            return ViewerSurface.Skin;
        if (path.Contains("/obj/face/", StringComparison.OrdinalIgnoreCase))
            return ViewerSurface.Face;
        return path.Contains("_hir_", StringComparison.OrdinalIgnoreCase) ? ViewerSurface.Hair : ViewerSurface.Gear;

        ViewerSurface GetSkin()
            => FindKey(SkinTypeKey) switch
            {
                // The shader is made for faces unless the material says otherwise.
                null or FaceSkin => ViewerSurface.Face,
                BodySkin or EmissiveSkin => ViewerSurface.Skin,
                _ => race is GenderRace.HrothgarMale or GenderRace.HrothgarFemale ? ViewerSurface.Fur : ViewerSurface.Skin
            };

        ViewerSurface GetHair()
            => FindKey(HairTypeKey) == FaceHair ? ViewerSurface.FaceHair : ViewerSurface.Hair;

        uint? FindKey(uint key)
        {
            foreach (var item in material.ShaderPackage.ShaderKeys)
                if (item.Key == key)
                    return item.Value;
            return null;
        }
    }

    /// <summary> The shader of the game. Mods can have their own version of one, with a name such as "skin-eve.shpk". </summary>
    private static string GetShaderName(MtrlFile material)
        => Path.GetFileNameWithoutExtension(material.ShaderPackage.Name).Split('-', '_')[0].ToLowerInvariant();

    /// <summary> Whether the alpha channel of the normal map says where skin glows. </summary>
    public static bool IsGlowingSkin(MtrlFile material)
        => GetShaderName(material) == "skin"
           && material.ShaderPackage.ShaderKeys.Any(item => item is { Key: SkinTypeKey, Value: EmissiveSkin });

    /// <summary> The path of a material, or null if there is none. </summary>
    /// <param name="name"> The name in the model. The skin of the body is not found here. </param>
    public string? FindMaterial(CharacterModel model, string name)
    {
        name = GamePathUtil.Normalize(name);
        if (name.Length == 0)
            return null;
        if (name.StartsWith("chara/", StringComparison.OrdinalIgnoreCase))
            return _files.Exists(name) ? name : null;

        // Mods may use the materials of another race or number.
        var match = MaterialNameRegex().Match(name);
        // Shorter names cannot be translated from one race to another.
        var paths = match.Success ? GetMaterialPaths(model, match, name) : [];
        return FindSecondClanMaterial(model, match, name, paths)
               ?? (model.IsTail ? null : paths.Concat(GetRenamedPaths(model, match, name)).FirstOrDefault(_files.IsModded))
               ?? paths.FirstOrDefault(_files.Exists)
               ?? GetRenamedPaths(model, match, name).FirstOrDefault(_files.Exists)
               ?? _files.Look.Files.Keys.Concat(_files.Look.Swaps.Keys).FirstOrDefault(path
                   => path.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase)
                      && path.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary> Where the game looks for a material of the character. </summary>
    public IEnumerable<string> GetMaterialPaths(CharacterModel model, string name)
    {
        name = GamePathUtil.Normalize(name);
        var match = MaterialNameRegex().Match(name);
        return match.Success
            ? GetMaterialPaths(model, match, name).Concat(GetRenamedPaths(model, match, name)).Concat(GetSecondClanPaths(model, match, name))
            : [];
    }

    /// <summary>
    /// The second clan of a race can share the model of a face with the first one, but the game then looks for its materials
    /// at the number plus 100. Some of them can still be the ones of the first clan.
    /// </summary>
    private string? FindSecondClanMaterial(CharacterModel model, Match match, string name, IEnumerable<string> others)
    {
        var paths = GetSecondClanPaths(model, match, name);
        if (paths.Length == 0)
            return null;

        // What a mod has for either of the two was loaded by the game, so it was in use.
        return paths.Concat(others).FirstOrDefault(_files.IsModded) ?? paths.FirstOrDefault(_files.Exists);
    }

    private string[] GetSecondClanPaths(CharacterModel model, Match match, string name)
    {
        // Every second clan has an even number.
        if ((byte)_clan % 2 != 0 || model.Slot is not (HumanSlot.Face or HumanSlot.Ear) || !match.Success
            || match.Groups["slot"] is not { Value: "f" or "F" or "z" or "Z" } slot
            || ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture) is var id && id > SecondClanOffset)
            return [];

        var ownName = $"{name[..(slot.Index + 1)]}{id + SecondClanOffset:D4}{name[(slot.Index + 5)..]}";
        return GetOwnPaths(MaterialNameRegex().Match(ownName), ownName);
    }

    /// <summary> Whether an attribute is for a facial feature that the character does not have. </summary>
    public bool IsHidden(CharacterModel model, string attribute)
        => model.Slot == HumanSlot.Face && IsFeatureHidden(attribute, GetValue);

    /// <summary> Whether an attribute of a face is for a facial feature that is turned off. </summary>
    internal static bool IsFeatureHidden(string attribute, Func<CustomizeIndex, byte> getValue)
    {
        const string prefix = "atr_fv_";
        if (attribute.Length != prefix.Length + 1 || !attribute.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        // The legacy tattoo follows the seven features.
        var feature = attribute[^1] - 'a';
        return feature is >= 0 and <= CustomizeIndex.LegacyTattoo - CustomizeIndex.FacialFeature1
               && getValue((CustomizeIndex)((int)CustomizeIndex.FacialFeature1 + feature)) == 0;
    }

    /// <summary> Whether a shape is the one that was picked for a part of the face. </summary>
    public bool IsShapeShown(CharacterModel model, string shape)
    {
        if (model.Slot != HumanSlot.Face || FaceShapeRegex().Match(shape) is not { Success: true } match)
            return false;

        var part = match.Groups["part"].Value;
        if (part == "irs")
            return GetValue(CustomizeIndex.SmallIris) != 0;

        var index = part switch
        {
            "brw" => CustomizeIndex.Eyebrows,
            "eye" => CustomizeIndex.EyeShape,
            "chk" => CustomizeIndex.Jaw,
            "mth" => CustomizeIndex.Mouth,
            _ => CustomizeIndex.Nose
        };
        // The first option is the model without any shape.
        return (GetValue(index) & NumberMask) == match.Groups["option"].Value[0] - 'a' + 1;
    }

    private List<CharacterModel> FindModels()
    {
        var result = new List<CharacterModel>();
        Add("Face", HumanSlot.Face, BodySlot.Face, GetIds(GetValue(CustomizeIndex.Face)));
        Add("Hair", HumanSlot.Hair, BodySlot.Hair, [new PrimaryId(GetValue(CustomizeIndex.Hairstyle))]);

        // Viera have their ears where the others have their tail.
        var shape = Math.Max((byte)1, GetValue(CustomizeIndex.TailShape));
        if (SnapshotRaceConverter.HasTail(_clan))
            Add("Tail", HumanSlot.Unknown, BodySlot.Tail, GetIds(shape));
        else if (_race is GenderRace.VieraMale or GenderRace.VieraFemale)
            Add("Ears", HumanSlot.Ear, BodySlot.Ear, GetIds(shape));

        var neck = GamePaths.Mdl.Customization(_race, BodySlot.Body, NeckId, CustomizationType.Body);
        if (_files.Exists(neck))
            result.Add(new CharacterModel(HumanSlot.Unknown, NeckId, neck, false, true));
        return result;

        void Add(string name, HumanSlot slot, BodySlot bodySlot, PrimaryId[] ids)
        {
            var models = ids.Select(id => new CharacterModel(slot, id,
                    GamePaths.Mdl.Customization(_race, bodySlot, id, bodySlot.ToCustomizationType()), bodySlot == BodySlot.Tail))
                .ToArray();
            // A snapshot only has the models of its own character, so they settle which number is meant.
            if ((models.FirstOrDefault(model => _files.IsModded(model.ModelPath))
                 ?? models.FirstOrDefault(model => _files.Exists(model.ModelPath))) is { } found)
                result.Add(found);
            else
                _problems.Add($"{name}: The model {Path.GetFileName(models[0].ModelPath)} is missing.");
        }
    }

    /// <summary> The second clan of a race can have models of its own, with numbers above 100. The likely one is first. </summary>
    private PrimaryId[] GetIds(byte number)
    {
        PrimaryId[] ids = [new(number), new((ushort)(number + SecondClanOffset))];
        if (_clan is SubRace.Duskwight or SubRace.Dunesfolk or SubRace.KeeperOfTheMoon or SubRace.Hellsguard or SubRace.Xaela
            or SubRace.Veena)
            Array.Reverse(ids);
        return ids;
    }

    private IEnumerable<string> GetMaterialPaths(CharacterModel model, Match name, string fileName)
        => GetMaterialPathsOfModel(model, $"/{fileName}").Concat(GetOwnPaths(name, fileName));

    private IEnumerable<string> GetMaterialPathsOfModel(CharacterModel model, string fileName)
    {
        if (model.IsTail)
        {
            if (_clan == SubRace.Xaela && SnapshotRaceConverter.HasSecondClanMaterials(_race, model.Id))
                yield return SnapshotRaceConverter.GetSecondClanMaterialPath(_race, model.Id, fileName);

            // Hrothgar have a variant for each tail.
            var paths = SnapshotRaceConverter.GetTailMaterialPaths(_race, model.Id, fileName).ToArray();
            if (paths.Length > 1 && model.Id.Id > 0 && model.Id.Id <= paths.Length)
                yield return paths[model.Id.Id - 1];
            foreach (var path in paths)
                yield return path;
            yield break;
        }

        if (model.Slot == HumanSlot.Hair)
        {
            yield return GamePaths.Mtrl.Hair(_race, model.Id, fileName, out _);
            yield break;
        }

        var slot = model.Slot == HumanSlot.Ear ? BodySlot.Ear : BodySlot.Face;
        yield return GamePaths.Mtrl.CustomizationFolder(_race, slot, model.Id) + fileName;
        yield return GamePaths.Mtrl.CustomizationFolder(_race, slot, model.Id, new Variant(1)) + fileName;
    }

    /// <summary>
    /// What a mod has in its model can be the name of another race or number, but the game loads the one of the model itself.
    /// </summary>
    private static string[] GetRenamedPaths(CharacterModel model, Match name, string fileName)
    {
        if (!name.Success || ModelNameRegex().Match(Path.GetFileName(model.ModelPath)) is not { Success: true } owner)
            return [];

        var slot = name.Groups["slot"];
        if (!string.Equals(slot.Value, owner.Groups["slot"].Value, StringComparison.OrdinalIgnoreCase))
            return [];

        var renamed = $"mt_{owner.Value}{fileName[(slot.Index + 5)..]}";
        return GetOwnPaths(MaterialNameRegex().Match(renamed), renamed);
    }

    /// <summary> Where the material belongs according to its name. </summary>
    private static string[] GetOwnPaths(Match name, string fileName)
    {
        var slot = name.Groups["slot"].Value.ToLowerInvariant();
        var folder = slot switch
        {
            "h" => "hair",
            "f" => "face",
            "t" => "tail",
            _ => "zear"
        };
        var path = $"chara/human/c{name.Groups["race"].Value}/obj/{folder}/{slot}{name.Groups["id"].Value}/material/";
        return [$"{path}{fileName}", $"{path}v0001/{fileName}"];
    }

    private ViewerColors ReadColors()
    {
        var skin = ReadClanColor(CustomizeIndex.SkinColor, false);
        var hair = ReadClanColor(CustomizeIndex.HairColor, true);
        GameRaceData.SharedColors? shared = null;
        try
        {
            shared = _files.Game.GetSharedColors();
        }
        catch (Exception ex)
        {
            AddProblem("Colors of the character", ex);
        }

        var highlights = Pick(shared?.Highlights, CustomizeIndex.HighlightsColor);
        var features = Pick(shared?.Features, CustomizeIndex.TattooColor);
        var rightEye = Pick(shared?.Eyes, CustomizeIndex.EyeColorRight);
        var leftEye = Pick(shared?.Eyes, CustomizeIndex.EyeColorLeft);
        var isLinear = AreParametersLinear([
            ("SkinDiffuse", skin), ("HairDiffuse", hair), ("FeatureColor", features), ("RightEye", rightEye),
            ("LeftEye", leftEye)
        ]);

        var hairColor = Get("HairDiffuse", hair);
        return new ViewerColors
        {
            Skin = Get("SkinDiffuse", skin),
            Hair = hairColor,
            Highlights = GetValue(CustomizeIndex.Highlights) != 0 ? Get("HairHighlight", highlights) : hairColor,
            Features = Get("FeatureColor", features),
            RightEye = Get("RightEye", rightEye),
            LeftEye = Get("LeftEye", leftEye),
            Lips = GetToned("LipDiffuse", shared?.Lips, CustomizeIndex.LipColor, GetValue(CustomizeIndex.Lipstick) != 0),
            FacePaint = GetToned("DecalColor", shared?.FacePaint, CustomizeIndex.FacePaintColor, true),
            LimbalRings = Vector2.Clamp(
                new Vector2(ReadPercentage("RightLimbalIntensity") ?? 0f, ReadPercentage("LeftLimbalIntensity") ?? 0f),
                Vector2.Zero, Vector2.One)
        };

        Vector3? Pick(Vector3[]? colors, CustomizeIndex index)
            => colors != null && GetValue(index) is var number && number < colors.Length ? colors[number] : null;

        Vector3 Get(string parameter, Vector3? picked)
            => ReadParameter(parameter, isLinear) ?? (picked is { } color ? color * color : Vector3.One);

        Vector4 GetToned(string parameter, Vector3[]? colors, CustomizeIndex index, bool isUsed)
        {
            var strength = GetValue(index) < TonedColorCount ? DarkToneStrength : LightToneStrength;
            if (ReadParameter(parameter, isLinear) is { } exact)
                return new Vector4(exact, Math.Clamp(ReadNumber(_parameters?[parameter]?["Alpha"]) ?? strength, 0f, 1f));
            return isUsed && Pick(colors, index) is { } color ? new Vector4(color * color, strength) : Vector4.Zero;
        }
    }

    private Vector3? ReadClanColor(CustomizeIndex index, bool isHair)
    {
        try
        {
            var colors = _files.Game.GetColors(_clan, _isFemale, isHair);
            return GetValue(index) is var number && number < colors.Length ? colors[number] : null;
        }
        catch (Exception ex)
        {
            AddProblem(isHair ? "Hair color" : "Skin color", ex);
            return null;
        }
    }

    /// <summary>
    /// It depends on the version whether looks store exact colors or their squares. The ones that were not changed are the
    /// same as the picked ones, which tells the two apart.
    /// </summary>
    private bool AreParametersLinear(IEnumerable<(string Name, Vector3? Picked)> colors)
    {
        var (linear, squareRoot) = (0f, 0f);
        foreach (var (name, picked) in colors)
        {
            if (picked is not { } color || _parameters?[name] is not JObject value || IsSet(value["Apply"])
                || ReadColor(value) is not { } stored)
                continue;

            linear += Vector3.Distance(stored, color * color);
            squareRoot += Vector3.Distance(stored, color);
        }

        return linear <= squareRoot;
    }

    /// <summary> The exact color if the look replaces the picked one. </summary>
    private Vector3? ReadParameter(string name, bool isLinear)
    {
        if (_parameters?[name] is not JObject value || !IsSet(value["Apply"]) || ReadColor(value) is not { } color)
            return null;

        color = Vector3.Max(color, Vector3.Zero);
        return isLinear ? color : color * color;
    }

    /// <summary> How much the muscles of the skin show. This is one unless the look changes it. </summary>
    public float MuscleTone
        => Math.Clamp(ReadPercentage("MuscleTone") ?? 1f, -3f, 3f);

    private float? ReadPercentage(string name)
        => _parameters?[name] is JObject value && IsSet(value["Apply"]) ? ReadNumber(value["Percentage"]) : null;

    private static Vector3? ReadColor(JObject value)
        => ReadNumber(value["Red"]) is { } red && ReadNumber(value["Green"]) is { } green && ReadNumber(value["Blue"]) is { } blue
            ? new Vector3(red, green, blue)
            : null;

    private static float? ReadNumber(JToken? token)
        => token is JValue { Type: JTokenType.Integer or JTokenType.Float } value ? value.Value<float>() : null;

    private static bool IsSet(JToken? token)
        => token is JValue { Type: JTokenType.Boolean } value && value.Value<bool>();

    /// <summary> What was picked for an option. Switches are zero or anything else. </summary>
    private byte GetValue(CustomizeIndex index)
        => (_customize?[index.ToString()] is JObject option ? option["Value"] : null) switch
        {
            JValue { Type: JTokenType.Boolean } value => value.Value<bool>() ? (byte)1 : (byte)0,
            JValue { Type: JTokenType.Integer } value => (byte)Math.Clamp(value.Value<long>(), byte.MinValue, byte.MaxValue),
            _ => 0
        };

    private string? FindTexture(string path, string name)
    {
        if (_files.Exists(path))
            return path;

        _problems.Add($"{name}: The texture is missing.");
        return null;
    }

    private void AddProblem(string name, Exception exception)
    {
        _problems.Add($"{name}: {exception.Message}");
        PluginLog.Verbose($"[Viewer] Could not read '{name}': {exception}");
    }

    [GeneratedRegex(@"^mt_c(?<race>\d{4})(?<slot>[hftz])(?<id>\d{4})_.+\.mtrl$", RegexOptions.IgnoreCase)]
    private static partial Regex MaterialNameRegex();

    [GeneratedRegex(@"^c\d{4}(?<slot>[hftz])\d{4}", RegexOptions.IgnoreCase)]
    private static partial Regex ModelNameRegex();

    // It is not known for sure how the shapes of noses and small irises are called.
    [GeneratedRegex("^shp_(?<part>brw|eye|chk|mth|nse|nos|irs)_(?<option>[a-z])$")]
    private static partial Regex FaceShapeRegex();
}
