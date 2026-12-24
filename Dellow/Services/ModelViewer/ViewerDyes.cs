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
        // Glasses are listed as head gear, but have none of its dyes.
        var (owner, slot) = piece.IsGlasses
            ? (HumanOwner, (int)HumanSlot.Glasses)
            : piece.Slot switch
            {
                EquipSlot.Unknown => (NoOwner, 0),
                EquipSlot.MainHand => (MainHandOwner, 0),
                EquipSlot.OffHand => (OffHandOwner, 0),
                _ => (HumanOwner, (int)piece.Slot.ToIndex())
            };
        return GetRows(material, piece.IsGlasses ? [] : GetStains(piece.Slot), owner, slot, materialIndex);
    }

    /// <summary> The same for a part of the character, which can only have advanced dyes. </summary>
    public ViewerColorRow[]? GetRows(MtrlFile material, CharacterModel model, int materialIndex)
        // Tails are in the same place as the long ears of Viera.
        => GetRows(material, [], HumanOwner, (int)(model.IsTail ? HumanSlot.Ear : model.Slot), materialIndex);

    private ViewerColorRow[]? GetRows(MtrlFile material, StainId[] stains, int owner, int slot, int materialIndex)
    {
        if (material.Table is not (ColorTable or LegacyColorTable))
            return null;

        if (stains.Any(stain => stain.Id != 0))
        {
            // Each file only has the templates of its own kind of material.
            if (_legacyTemplates.Value is { } legacyTemplates)
                material.ApplyDye(legacyTemplates, stains);
            if (_templates.Value is { } templates)
                material.ApplyDye(templates, stains);
        }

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
                TileIndex = row.TileIndex,
                TileAlpha = (float)row.TileAlpha,
                TileTransform = new Vector4((float)row.TileTransform.UU, (float)row.TileTransform.UV,
                    (float)row.TileTransform.VU, (float)row.TileTransform.VV)
            };
        }

        return result;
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

    private StainId[] GetStains(EquipSlot slot)
    {
        var item = files.Look.Design["Equipment"]?[slot.ToString()] as JObject;
        return [Read("Stain"), Read("Stain2")];

        StainId Read(string key)
            => new(item?[key] is JValue { Type: JTokenType.Integer } value ? value.Value<byte>() : (byte)0);
    }

    /// <summary> The keys are hexadecimal numbers of the weapon or body, the slot, the material and the row. </summary>
    private void ApplyAdvancedDyes(ColorTable table, int owner, int slotIndex, int materialIndex)
    {
        foreach (var property in (files.Look.Design["Materials"] as JObject)?.Properties() ?? [])
        {
            if (!uint.TryParse(property.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
                || property.Value is not JObject value
                || key >> 24 != owner || ((key >> 16) & 0xFF) != slotIndex || ((key >> 8) & 0xFF) != materialIndex
                || (key & 0xFF) >= ColorTable.NumRows
                || value["Enabled"]?.Value<bool>() == false || value["Revert"]?.Value<bool>() == true)
                continue;

            ref var row = ref table[(int)(key & 0xFF)];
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
