using System.Diagnostics;
using System.Threading;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.Services.GameView;

internal sealed partial class GameViewDresser
{
    // Both as Glamourer saves them.
    private const ulong NoGlassesId = 3ul << 48;

    // In the order of the game.
    private static readonly (EquipSlot Slot, ViewerPart Part)[] ArmorSlots =
    [
        (EquipSlot.Head, ViewerPart.Head), (EquipSlot.Body, ViewerPart.Body), (EquipSlot.Hands, ViewerPart.Hands),
        (EquipSlot.Legs, ViewerPart.Legs), (EquipSlot.Feet, ViewerPart.Feet), (EquipSlot.Ears, ViewerPart.Ears),
        (EquipSlot.Neck, ViewerPart.Neck), (EquipSlot.Wrists, ViewerPart.Wrists), (EquipSlot.RFinger, ViewerPart.RightRing),
        (EquipSlot.LFinger, ViewerPart.LeftRing)
    ];

    // Two games can run at once, and one that closes must not delete the files of the other one.
    private const string TemporaryName = "GameView";
    private static readonly string TemporaryParent = Path.Combine(Path.GetTempPath(), "Dellow");
    private static readonly string TemporaryFolder = Path.Combine(TemporaryParent, $"{TemporaryName}-{Environment.ProcessId}");
    private static int _hasDeletedAbandoned;

    /// <summary> Reads what the shown look consists of. Can be called from any thread. </summary>
    public static GameViewLook Read(SnapshotModelReader reader, IReadOnlySet<ViewerPart> hiddenParts)
    {
        DeleteAbandonedFiles();
        var look = reader.Files.Look;
        var problems = new List<string>();
        var design = (JObject)look.Design.DeepClone();
        Hide(design, hiddenParts);
        if (!GlamourerDesignUtil.TryEncodeDesignJson(design, out var state))
            throw new InvalidDataException("The Glamourer look could not be read.");

        if (hiddenParts.Contains(ViewerPart.Hair) && reader.Parts.Contains(ViewerPart.Hair))
            problems.Add("The game cannot hide the hair.");
        if (hiddenParts.Contains(ViewerPart.Tail) && reader.Parts.Contains(ViewerPart.Tail))
            problems.Add("The game cannot hide tails or long ears.");

        var files = FindFiles(look, out var missingCount);
        if (missingCount > 0)
            problems.Add($"The look lacks {missingCount} of its files.");

        // Without this, the character would have the body of the game where gear is hidden. All of it is always there, so that
        // hiding something only changes what the character wears.
        var bodies = reader.GetBodiesWithoutGear(out var bodyProblem);
        if (bodyProblem != null)
            problems.Add(bodyProblem);
        foreach (var body in bodies)
            files[body.GamePath] = WriteTemporaryFile(PluginUtil.GetFileHash(body.Content), ".mdl", body.Content);
        foreach (var material in reader.GetDyedMaterials())
            files[material.GamePath] = WriteTemporaryFile(PluginUtil.GetFileHash(material.Content), ".mtrl", material.Content);
        var manipulations = look.Manipulations.Clone();
        reader.AddBodySettings(manipulations, bodies);

        var modelData = ReadModelData(design, reader, hiddenParts);
        var profile = ReadCustomizePlus(look.CustomizePlus?.CustomizeData);
        var rootScale = profile == null ? Vector3.One
            : BodyShape.ReadCustomizePlus(profile).Where(bone => bone.Bone == "n_root").Select(bone => bone.Change.Scale)
                .FirstOrDefault(Vector3.One);
        return new GameViewLook(state, files,
            manipulations.Count == 0 ? string.Empty : PenumbraMetaCodec.CompressV1(manipulations),
            profile, modelData.CustomizeData.Race, modelData.CustomizeData.Sex)
        {
            ModelData = modelData,
            RootScale = rootScale == Vector3.One ? null : rootScale,
            Problems = problems
        };
    }

    /// <summary> Takes off what is hidden, as if the character was saved without it. </summary>
    private static void Hide(JObject design, IReadOnlySet<ViewerPart> hiddenParts)
    {
        if (design["Equipment"] is not JObject equipment)
            return;

        foreach (var (slot, part) in ArmorSlots)
        {
            if (!hiddenParts.Contains(part) || equipment[slot.ToString()] is not JObject item)
                continue;

            // The left ring has the same number as the right one.
            item["ItemId"] = uint.MaxValue - 128 - (uint)(slot == EquipSlot.LFinger ? EquipSlot.RFinger : slot);
            item["Apply"] = true;
            foreach (var stain in new[] { "Stain", "Stain2" })
                if (item.ContainsKey(stain))
                    item[stain] = 0;
        }

        // Weapons stay in the hands of the character, since the game decides by them how it moves.
        if (hiddenParts.Contains(ViewerPart.Weapons))
            equipment["Weapon"] = new JObject { ["Show"] = false, ["Apply"] = true };
        if (hiddenParts.Contains(ViewerPart.Glasses) && design["Bonus"]?["Glasses"] is JObject glasses)
        {
            glasses["BonusId"] = NoGlassesId;
            glasses["Apply"] = true;
        }
    }

    private static Dictionary<string, string> FindFiles(SnapshotMixer.Look look, out int missingCount)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        missingCount = 0;
        foreach (var (gamePath, hash) in look.Files)
        {
            var path = look.NewFiles.TryGetValue(hash, out var content)
                ? WriteTemporaryFile(hash, Path.GetExtension(gamePath), content)
                : look.OtherPaths.Prepend(look.Paths).Select(paths => paths.ResolveHashedFilePath(hash, gamePath))
                    .FirstOrDefault(File.Exists);
            if (path != null)
                result[gamePath] = path;
            else
                ++missingCount;
        }

        foreach (var (gamePath, swap) in look.Swaps)
            if (!string.IsNullOrWhiteSpace(gamePath) && !string.IsNullOrWhiteSpace(swap))
                result[gamePath] = swap;
        return result;
    }

    /// <summary> Outfits from the lab are only in memory, but the game reads files. </summary>
    private static string WriteTemporaryFile(string hash, string extension, byte[] content)
    {
        var path = Path.Combine(TemporaryFolder, hash + extension);
        if (File.Exists(path) && new FileInfo(path).Length == content.Length)
            return path;

        Directory.CreateDirectory(TemporaryFolder);
        // Never leaves a part of a file for the game to read.
        var unfinishedPath = $"{path}.{Guid.NewGuid():N}";
        File.WriteAllBytes(unfinishedPath, content);
        File.Move(unfinishedPath, path, true);
        return path;
    }

    /// <summary> A game that crashed has left its files behind. </summary>
    private static void DeleteAbandonedFiles()
    {
        if (Interlocked.Exchange(ref _hasDeletedAbandoned, 1) != 0)
            return;

        try
        {
            if (!Directory.Exists(TemporaryParent))
                return;

            foreach (var folder in Directory.EnumerateDirectories(TemporaryParent, $"{TemporaryName}-*").ToArray())
                if (int.TryParse(Path.GetFileName(folder)[(TemporaryName.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    && !IsRunning(id))
                    Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[GameView] Old temporary files could not be deleted: {ex.Message}");
        }
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void DeleteTemporaryFiles()
    {
        try
        {
            if (Directory.Exists(TemporaryFolder))
                Directory.Delete(TemporaryFolder, true);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"[GameView] The temporary files could not be deleted yet: {ex.Message}");
        }
    }

    private static string? ReadCustomizePlus(string? data)
    {
        if (string.IsNullOrEmpty(data))
            return null;

        string json;
        try
        {
            json = Encoding.UTF8.GetString(Convert.FromBase64String(data));
        }
        catch (FormatException)
        {
            json = data;
        }

        return CustomizePlusUtil.TryNormalizeIpcProfileJson(json, out var normalized) ? normalized : null;
    }

    private static unsafe CharaViewModelData ReadModelData(JObject design, SnapshotModelReader reader,
        IReadOnlySet<ViewerPart> hiddenParts)
    {
        var result = new CharaViewModelData();
        ReadCustomize(design["Customize"] as JObject).Write(&result.CustomizeData);

        var equipment = design["Equipment"] as JObject;
        foreach (var (index, (slot, part)) in ArmorSlots.Index())
            if (!hiddenParts.Contains(part) && reader.WornItems.TryGetValue(slot, out var item))
                result.EquipmentModelIds[index].Value = ToValue(new CharacterArmor(item.Id, item.Variant, ReadStains(equipment, slot)));

        // The main hand is needed to know how the character stands, even if it is hidden.
        foreach (var (index, slot) in new[] { EquipSlot.MainHand, EquipSlot.OffHand }.Index())
            if (reader.WornItems.TryGetValue(slot, out var item))
                result.WeaponModelIds[index].Value =
                    new CharacterWeapon(item.Id, item.Body, item.Variant, ReadStains(equipment, slot)).Value;

        if (!hiddenParts.Contains(ViewerPart.Glasses) && design["Bonus"]?["Glasses"]?["BonusId"] is JValue { Type: JTokenType.Integer } id
            && ulong.TryParse(id.ToString(CultureInfo.InvariantCulture), out var number))
        {
            var glasses = new CustomItemId(number);
            // Ones without a number of their own can only come from Glamourer.
            var row = glasses.IsBonusItem ? glasses.BonusItem.Id : number;
            if (!glasses.IsCustom && row <= ushort.MaxValue)
                result.GlassesIds[0] = (ushort)row;
        }

        result.HeadgearHidden = !ReadSwitch(equipment, "Hat", "Show", true);
        result.WeaponHidden = !ReadSwitch(equipment, "Weapon", "Show", true);
        result.VisorClosed = ReadSwitch(equipment, "Visor", "IsToggled", false);
        result.VieraEarsHidden = !ReadSwitch(equipment, "VieraEars", "Show", true);
        return result;
    }

    private static CustomizeArray ReadCustomize(JObject? customize)
    {
        var result = CustomizeArray.Default;
        foreach (var index in CustomizeIndex.Values)
        {
            var value = customize?[index.ToString()] is JObject option ? option["Value"] : null;
            if (value is JValue { Type: JTokenType.Boolean } isOn)
                result[index] = isOn.Value<bool>() ? CustomizeValue.Max : CustomizeValue.Zero;
            else if (value is JValue { Type: JTokenType.Integer } number)
                // Switches are saved as zero or anything else, and only have one bit.
                result[index] = index.ToByteAndMask().Mask is var mask && byte.PopCount(mask) == 1 && number.Value<long>() != 0
                    ? CustomizeValue.Max
                    : (CustomizeValue)(byte)Math.Clamp(number.Value<long>(), byte.MinValue, byte.MaxValue);
        }

        // Looks always have the clan, which settles the race.
        if (result.Clan.ToRace() is var race and not Race.Unknown)
            result.Race = race;
        return result;
    }

    private static StainIds ReadStains(JObject? equipment, EquipSlot slot)
    {
        var item = equipment?[slot.ToString()] as JObject;
        return new StainIds(Read("Stain"), Read("Stain2"));

        StainId Read(string key)
            => new(item?[key] is JValue { Type: JTokenType.Integer } value ? value.Value<byte>() : (byte)0);
    }

    private static bool ReadSwitch(JObject? equipment, string name, string key, bool fallback)
        => equipment?[name]?[key] is JValue { Type: JTokenType.Boolean } value ? value.Value<bool>() : fallback;

    private static ulong ToValue(CharacterArmor armor)
        => armor.Set.Id | ((ulong)armor.Variant.Id << 16) | ((ulong)armor.Stains.Stain1.Id << 24)
           | ((ulong)armor.Stains.Stain2.Id << 32);
}
