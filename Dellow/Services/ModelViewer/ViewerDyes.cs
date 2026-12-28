using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.MaterialStructs;
using Penumbra.GameData.Files.StainMapStructs;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

/// <summary> Colors materials with the dyes and advanced dyes of a look. </summary>
internal sealed class ViewerDyes(LookFiles files)
{
    // Which part of the character an advanced dye is for, as Glamourer saves it.
    private const int NoOwner = 0;
    private const int HumanOwner = 1;
    private const int MainHandOwner = 2;
    private const int OffHandOwner = 3;

    private readonly Lazy<Dictionary<(int Owner, int Slot, int Material), List<(int Row, JObject Value)>>> _advancedDyes =
        new(() => ReadAdvancedDyes(files.Look.Design["Materials"] as JObject));

    private readonly Lazy<StmFile<LegacyDyePack>?> _legacyTemplates =
        new(() => ReadTemplates(files, LegacyDyePack.DefaultStmPath, data => new StmFile<LegacyDyePack>(data)));

    private readonly Lazy<StmFile<DyePack>?> _templates =
        new(() => ReadTemplates(files, DyePack.DefaultStmPath, data => new StmFile<DyePack>(data)));

    /// <summary> The table of colors of a material after dyeing it, or null if it has none. </summary>
    /// <param name="material"> The material. Its table is changed. </param>
    /// <param name="piece"> The piece that the material belongs to. </param>
    /// <param name="materialIndex"> The number of the material in the model of the piece. </param>
    public ViewerColorRow[]? GetRows(MtrlFile material, ViewerPiece piece, int materialIndex)
    {
        var (owner, slot) = GetPlace(piece);
        return GetRows(material, GetStains(piece), owner, slot, materialIndex);
    }

    /// <summary> The same for a part of the character, which can only have advanced dyes. </summary>
    public ViewerColorRow[]? GetRows(MtrlFile material, CharacterModel model, int materialIndex)
        => GetRows(material, [], HumanOwner, GetSlot(model), materialIndex);

    /// <summary>
    /// Writes the colors into a material, so that it has them without being dyed. Returns null for one without advanced dyes,
    /// or if they do not fit to its kind of table.
    /// </summary>
    public byte[]? Write(MtrlFile material, ViewerPiece piece, int materialIndex)
    {
        var (owner, slot) = GetPlace(piece);
        return Write(material, GetStains(piece), owner, slot, materialIndex);
    }

    /// <summary> The same for a part of the character. </summary>
    public byte[]? Write(MtrlFile material, CharacterModel model, int materialIndex)
        => Write(material, [], HumanOwner, GetSlot(model), materialIndex);

    /// <summary>
    /// Writes all colors into a material of a piece of gear or an accessory, also the ones of the usual dyes. Returns null for
    /// one that is not dyed.
    /// </summary>
    public byte[]? WriteAll(MtrlFile material, EquipSlot slot, int materialIndex)
    {
        var stains = GetStains(slot);
        if (Write(material, stains, HumanOwner, (int)slot.ToIndex(), materialIndex) is { } content)
            return content;
        if (material.Table == null || material.DyeTable == null || stains.All(stain => stain.Id == 0))
            return null;

        ApplyStains(material, stains);
        return material.Write();
    }

    /// <summary> Where the advanced dyes of a material are in the design: their keys without the number of the row. </summary>
    public static uint GetKey(ViewerPiece piece, int materialIndex)
    {
        var (owner, slot) = GetPlace(piece);
        return ((uint)(owner & 0xFF) << 24) | ((uint)(slot & 0xFF) << 16) | ((uint)(materialIndex & 0xFF) << 8);
    }

    /// <summary> How many materials have advanced dyes, whether they are found or not. </summary>
    public int MaterialCount
        => _advancedDyes.Value.Count;

    private byte[]? Write(MtrlFile material, StainId[] stains, int owner, int slot, int materialIndex)
    {
        if (material.Table is not ColorTable table || !_advancedDyes.Value.ContainsKey((owner, slot, materialIndex)))
            return null;

        ApplyStains(material, stains);
        ApplyAdvancedDyes(table, owner, slot, materialIndex);
        // The game would put the usual dyes over them again.
        material.DyeTable = null;
        return material.Write();
    }

    private static (int Owner, int Slot) GetPlace(ViewerPiece piece)
        => piece.IsGlasses
            ? (HumanOwner, (int)HumanSlot.Glasses)
            : piece.Slot switch
            {
                EquipSlot.Unknown => (NoOwner, 0),
                EquipSlot.MainHand => (MainHandOwner, 0),
                EquipSlot.OffHand => (OffHandOwner, 0),
                _ => (HumanOwner, (int)piece.Slot.ToIndex())
            };

    /// <summary> Tails are in the same place as the long ears of Viera. </summary>
    private static int GetSlot(CharacterModel model)
        => (int)(model.IsTail ? HumanSlot.Ear : model.Slot);

    private ViewerColorRow[]? GetRows(MtrlFile material, StainId[] stains, int owner, int slot, int materialIndex)
    {
        if (material.Table is not (ColorTable or LegacyColorTable))
            return null;

        ApplyStains(material, stains);
        var isLegacy = material.Table is LegacyColorTable || material.ShaderPackage.Name == "characterlegacy.shpk";
        var table = ColorTable.CastOrConvert(material.Table);
        ApplyAdvancedDyes(table, owner, slot, materialIndex);

        var result = new ViewerColorRow[ColorTable.NumRows];
        for (var i = 0; i < result.Length; ++i)
        {
            var row = table[i];
            result[i] = new ViewerColorRow
            {
                Diffuse = (Vector3)row.DiffuseColor,
                Specular = (Vector3)row.SpecularColor * (isLegacy ? (float)row.Scalar7 : 1f),
                Emissive = (Vector3)row.EmissiveColor,
                Roughness = isLegacy
                    ? ColorTableRow.RoughnessFromShininess(Math.Max((float)row.Scalar3, 1f))
                    : (float)row.Roughness,
                Metalness = isLegacy ? 0f : (float)row.Metalness,
                Sheen = isLegacy
                    ? Vector3.Zero
                    : new Vector3((float)row.SheenRate, (float)row.SheenTintRate, (float)row.SheenAperture),
                MaskRoughness = isLegacy ? 0f : 1f,
                SphereIndex = row.SphereMapIndex,
                SphereAmount = isLegacy ? 0f : (float)row.SphereMapMask,
                Anisotropy = isLegacy ? 0f : (float)row.Anisotropy,
                TileIndex = row.TileIndex,
                TileAlpha = (float)row.TileAlpha,
                TileTransform = new Vector4((float)row.TileTransform.UU, (float)row.TileTransform.UV,
                    (float)row.TileTransform.VU, (float)row.TileTransform.VV)
            };
        }

        return result;
    }

    private void ApplyStains(MtrlFile material, StainId[] stains)
    {
        if (stains.All(stain => stain.Id == 0))
            return;

        // Each file only has the templates of its own kind of material.
        if (_legacyTemplates.Value is { } legacyTemplates)
            material.ApplyDye(legacyTemplates, stains);
        if (_templates.Value is { } templates)
            material.ApplyDye(templates, stains);
    }

    /// <summary> Undyed pieces are still worth showing, so this does not fail. </summary>
    private static T? ReadTemplates<T>(LookFiles files, string path, Func<byte[], T> parse) where T : class
    {
        try
        {
            return files.Game.ReadFile(path) is { } data ? parse(data) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] The dyes in '{path}' could not be read: {ex}");
            return null;
        }
    }

    private StainId[] GetStains(ViewerPiece piece)
    {
        // Glasses are listed as head gear, but have none of its dyes.
        return piece.IsGlasses ? [] : GetStains(piece.Slot);
    }

    private StainId[] GetStains(EquipSlot slot)
    {
        var item = files.Look.Design["Equipment"]?[slot.ToString()] as JObject;
        return [Read("Stain"), Read("Stain2")];

        StainId Read(string key)
            => new(item?[key] is JValue { Type: JTokenType.Integer } value ? (byte)Math.Clamp(value.Value<long>(), 0, byte.MaxValue) : (byte)0);
    }

    /// <summary> The keys are hexadecimal numbers of the weapon or body, the slot, the material and the row. </summary>
    private static Dictionary<(int Owner, int Slot, int Material), List<(int Row, JObject Value)>> ReadAdvancedDyes(JObject? materials)
    {
        var result = new Dictionary<(int, int, int), List<(int, JObject)>>();
        foreach (var property in materials?.Properties() ?? [])
        {
            if (!uint.TryParse(property.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
                || property.Value is not JObject value || (key & 0xFF) >= ColorTable.NumRows
                || value["Enabled"]?.Value<bool>() == false || value["Revert"]?.Value<bool>() == true)
                continue;

            var place = ((int)(key >> 24), (int)((key >> 16) & 0xFF), (int)((key >> 8) & 0xFF));
            if (!result.TryGetValue(place, out var rows))
                result[place] = rows = [];
            rows.Add(((int)(key & 0xFF), value));
        }

        return result;
    }

    private void ApplyAdvancedDyes(ColorTable table, int owner, int slotIndex, int materialIndex)
    {
        foreach (var (index, value) in _advancedDyes.Value.GetValueOrDefault((owner, slotIndex, materialIndex)) ?? [])
        {
            ref var row = ref table[index];
            row.DiffuseColor = ReadColor(value, "Diffuse") ?? row.DiffuseColor;
            row.SpecularColor = ReadColor(value, "Specular") ?? row.SpecularColor;
            row.EmissiveColor = ReadColor(value, "Emissive") ?? row.EmissiveColor;
            row.Scalar3 = ReadNumber(value, "Gloss") ?? row.Scalar3;
            row.Scalar7 = ReadNumber(value, "SpecularA") ?? row.Scalar7;
            row.Roughness = ReadNumber(value, "Roughness") ?? row.Roughness;
            row.Metalness = ReadNumber(value, "Metalness") ?? row.Metalness;
            row.SheenRate = ReadNumber(value, "Sheen") ?? row.SheenRate;
            row.SheenTintRate = ReadNumber(value, "SheenTint") ?? row.SheenTintRate;
            row.SheenAperture = ReadNumber(value, "SheenAperture") ?? row.SheenAperture;
            row.Scalar11 = ReadNumber(value, "Exposure") ?? row.Scalar11;
            row.Anisotropy = ReadNumber(value, "Anisotropy") ?? row.Anisotropy;
            row.SphereMapMask = ReadNumber(value, "SphereMapMask") ?? row.SphereMapMask;
            if (value["SphereMapIndex"] is JValue { Type: JTokenType.Integer } sphere)
                row.SphereMapIndex = (ushort)Math.Clamp(sphere.Value<long>(), 0, ushort.MaxValue);
        }
    }

    /// <summary> Glamourer saves colors the way they look on the screen, but the table has their squares. </summary>
    private static HalfColor? ReadColor(JObject value, string name)
        => ReadNumber(value, name + "R") is { } red && ReadNumber(value, name + "G") is { } green
                                                    && ReadNumber(value, name + "B") is { } blue
            ? new HalfColor(Square(red), Square(green), Square(blue))
            : null;

    private static Half Square(Half value)
        => value * Half.Abs(value);

    private static Half? ReadNumber(JObject value, string name)
        => value[name] is JValue { Type: JTokenType.Float or JTokenType.Integer } number ? (Half)number.Value<float>() : null;
}
