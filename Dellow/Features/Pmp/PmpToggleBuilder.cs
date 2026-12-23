using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Penumbra.Collections.Cache;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Files;
using Penumbra.Meta.Manipulations;

namespace Dellow.Features.Pmp;

/// <param name="Id"> The model of the item. </param>
/// <param name="Variant"> The variant of the model that the item uses. </param>
/// <param name="Name"> The name of the item. </param>
public readonly record struct WornItem(PrimaryId Id, Variant Variant, string Name);

/// <summary>
/// Recreates the options of a mod that show and hide parts of a model. A snapshot has the whole model, and separately the
/// information which of its parts were visible. This turns that information back into options that can be changed.
/// Options that replace files cannot be recreated, since a snapshot only has the files that were in use.
/// </summary>
/// <param name="state"> Everything the mods had changed when the snapshot was saved. </param>
/// <param name="race"> The race of the character, or unknown. </param>
/// <param name="worn"> The items that the character wore, as far as they are known. </param>
/// <param name="readGameFile"> Reads a file of the unmodded game. </param>
public sealed partial class PmpToggleBuilder(MetaDictionary state, GenderRace race,
    IReadOnlyDictionary<EquipSlot, WornItem> worn, Func<string, byte[]?> readGameFile)
{
    private const string AttributePrefix = "atrx_";
    private const string ShapePrefix = "shpx_";
    private const int MaximumOptionCount = 32;

    /// <summary> What all models of an item have in common, since there may be one for each race. </summary>
    private sealed class ItemParts
    {
        // The materials of each part, to help with telling the parts apart.
        public readonly SortedDictionary<int, SortedSet<string>> Variants = [];
        public readonly SortedDictionary<string, SortedSet<string>> Attributes = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Shapes = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Adds the option groups for all exported gear, except for parts that other options already control.
    /// </summary>
    /// <param name="showAll"> Show every part unless the user turns it off, instead of only those that were visible. </param>
    public void AddTo(PmpExportPlan plan, bool showAll)
    {
        var defaults = plan.Manipulations;
        var claimedVariants = plan.ClaimedManipulations.OfType<ImcIdentifier>()
            .Select(identifier => (identifier.PrimaryId, identifier.EquipSlot)).ToHashSet();
        var claimedAttributes = plan.ClaimedManipulations.OfType<AtrIdentifier>()
            .Select(identifier => identifier.Attribute.ToString()).ToHashSet();
        var claimedShapes = plan.ClaimedManipulations.OfType<ShpIdentifier>()
            .Select(identifier => identifier.Shape.ToString()).ToHashSet();
        foreach (var ((id, slot), parts) in ReadGear(plan.GetModels()))
        {
            if (claimedVariants.Contains((id, slot)))
                parts.Variants.Clear();
            foreach (var attribute in claimedAttributes)
                parts.Attributes.Remove(attribute);
            parts.Shapes.ExceptWith(claimedShapes);

            var name = GetItemName(worn, id, slot);
            AddGroup(CreateVariantGroup(name, id, slot, parts, showAll));
            AddGroup(CreateAttributeGroup(name, id, slot, parts, defaults, showAll));
            AddGroup(CreateShapeGroup(name, id, slot, parts, defaults));
        }

        return;

        void AddGroup(JObject? group)
        {
            if (group != null)
                plan.Groups.Add(group);
        }
    }

    public static string GetItemName(IReadOnlyDictionary<EquipSlot, WornItem> worn, PrimaryId id, EquipSlot slot)
        => worn.TryGetValue(slot, out var item) && item.Id == id
            ? $"{GetSlotName(slot)} - {item.Name}"
            : $"{GetSlotName(slot)} - {(slot.IsAccessory() ? 'a' : 'e')}{id.Id:D4}";

    /// <summary>
    /// Adds the changes to custom attributes and shapes that the exported models depend on. They do not belong to any item, so
    /// they get lost when only some items are exported.
    /// </summary>
    /// <returns> The names of all attributes and shapes of the exported models. </returns>
    public HashSet<string> AddUsedShapesAndAttributes(PmpExportPlan plan)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, model) in ReadModels(plan.GetModels()))
        {
            names.UnionWith(model.Attributes);
            names.UnionWith(model.Shapes.Select(shape => shape.ShapeName));
        }

        foreach (var (identifier, entry) in state.Shp)
            if (names.Contains(identifier.Shape.ToString()))
                plan.Manipulations.TryAdd(identifier, entry);
        foreach (var (identifier, entry) in state.Atr)
            if (names.Contains(identifier.Attribute.ToString()))
                plan.Manipulations.TryAdd(identifier, entry);
        return names;
    }

    private static IEnumerable<(string GamePath, MdlFile Model)> ReadModels(
        IEnumerable<(string GamePath, string FilePath)> models)
    {
        foreach (var (gamePath, filePath) in models)
        {
            MdlFile model;
            try
            {
                model = new MdlFile(File.ReadAllBytes(filePath));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[PMP] Could not read the parts of '{gamePath}': {ex.Message}");
                continue;
            }

            yield return (gamePath, model);
        }
    }

    private static SortedDictionary<(PrimaryId Id, EquipSlot Slot), ItemParts> ReadGear(
        IEnumerable<(string GamePath, string FilePath)> models)
    {
        var result = new SortedDictionary<(PrimaryId Id, EquipSlot Slot), ItemParts>(
            Comparer<(PrimaryId Id, EquipSlot Slot)>.Create((left, right)
                => (left.Slot, left.Id.Id).CompareTo((right.Slot, right.Id.Id))));
        foreach (var (gamePath, model) in ReadModels(models.Where(model => GearModelRegex().IsMatch(model.GamePath))))
        {
            var match = GearModelRegex().Match(gamePath);
            if (!Names.SuffixToEquipSlot.TryGetValue(match.Groups["slot"].Value.ToLowerInvariant(), out var slot))
                continue;

            var id = new PrimaryId(ushort.Parse(match.Groups["id"].Value, CultureInfo.InvariantCulture));
            if (!result.TryGetValue((id, slot), out var parts))
                result[(id, slot)] = parts = new ItemParts();
            ReadParts(model, slot, parts);
        }

        return result;
    }

    private static void ReadParts(MdlFile model, EquipSlot slot, ItemParts parts)
    {
        var variantPrefix = GetVariantPrefix(slot);
        foreach (var mesh in model.Meshes)
        {
            var material = mesh.MaterialIndex < model.Materials.Length
                ? Path.GetFileNameWithoutExtension(model.Materials[mesh.MaterialIndex])
                : string.Empty;
            foreach (var subMesh in model.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount))
            {
                if (subMesh.IndexCount == 0)
                    continue;

                for (var i = 0; i < Math.Min(model.Attributes.Length, 32); ++i)
                {
                    if ((subMesh.AttributeIndexMask & (1u << i)) == 0)
                        continue;

                    var attribute = model.Attributes[i];
                    if (attribute.Length == variantPrefix.Length + 1 && attribute.StartsWith(variantPrefix, StringComparison.Ordinal)
                                                                     && attribute[^1] - 'a' is >= 0 and < ImcEntry.NumAttributes)
                        AddMaterial(parts.Variants, attribute[^1] - 'a', material);
                    else if (IsCustomName(attribute, AttributePrefix))
                        AddMaterial(parts.Attributes, attribute, material);
                }
            }
        }

        foreach (var shape in model.Shapes)
            if (IsCustomName(shape.ShapeName, ShapePrefix) && !IsConnector(shape.ShapeName))
                parts.Shapes.Add(shape.ShapeName);
        return;

        static void AddMaterial<TKey>(SortedDictionary<TKey, SortedSet<string>> materials, TKey key, string material)
            where TKey : notnull
        {
            if (!materials.TryGetValue(key, out var used))
                materials[key] = used = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            if (material.Length > 0)
                used.Add(material);
        }
    }

    /// <summary> The parts that belong to a variant of the item. This is what most mods use for their options. </summary>
    private JObject? CreateVariantGroup(string name, PrimaryId id, EquipSlot slot, ItemParts parts, bool showAll)
    {
        if (parts.Variants.Count == 0)
            return null;

        var changed = state.Imc
            .Where(change => change.Key.ObjectType is ObjectType.Equipment or ObjectType.Accessory
                             && change.Key.PrimaryId == id && change.Key.EquipSlot == slot)
            .ToDictionary(change => change.Key.Variant, change => change.Value);
        var gameFile = readGameFile(new ImcIdentifier(slot, id, (Variant)1).GamePathString());
        var variant = worn.TryGetValue(slot, out var item) && item.Id == id
            ? item.Variant
            : changed.Keys.Where(key => key.Id > 0).OrderBy(key => key.Id).FirstOrDefault((Variant)1);
        if (GetEntry(variant) is not { } entry)
            return null;

        // Penumbra can apply the options to all variants, but then it uses the same settings or those of the game for all.
        var variants = Enumerable.Range(1, gameFile == null ? 0 : BitConverter.ToUInt16(gameFile)).Select(i => (Variant)i)
            .Union(changed.Keys.Where(key => key.Id > 0)).ToArray();
        var onlyAttributes = variants.All(key => GetGameEntry(key) is { } original
                                                 && HideParts(GetEntry(key)!.Value) == HideParts(original));
        var allVariants = onlyAttributes || variants.All(key => GetEntry(key) is { } other && HideParts(other) == HideParts(entry));

        // Penumbra does not accept groups without a material.
        if (entry.MaterialId == 0)
        {
            if (!onlyAttributes)
                return null;
            entry = entry with { MaterialId = 1 };
        }

        var options = new JArray();
        var defaultSettings = 0ul;
        var toggled = 0;
        foreach (var (index, materials) in parts.Variants)
        {
            var mask = 1 << index;
            var visible = (entry.AttributeMask & mask) != 0;
            if (visible || showAll)
                defaultSettings |= 1ul << options.Count;
            toggled |= mask;
            var option = CreateOption($"Part {(char)('A' + index)}", visible, materials);
            option["AttributeMask"] = mask;
            options.Add(option);
        }

        // The options turn parts on, so the group itself must not show them.
        var identifier = new ImcIdentifier(slot, id, variant);
        var serialized = MetaDictionary.Serialize(identifier,
            entry with { AttributeMask = (ushort)(entry.AttributeMask & ~toggled) })["Manipulation"]!;
        var group = CreateGroup($"{name} - Parts", "Imc", defaultSettings, options);
        group["AllVariants"] = allVariants;
        group["OnlyAttributes"] = onlyAttributes;
        group["Identifier"] = identifier.AddToJson(new JObject());
        group["DefaultEntry"] = serialized["Entry"]!.DeepClone();
        return group;

        ImcEntry? GetEntry(Variant key)
            => changed.TryGetValue(key, out var value) ? value : GetGameEntry(key);

        ImcEntry? GetGameEntry(Variant key)
        {
            if (gameFile == null)
                return null;

            var value = ImcFile.GetEntry(gameFile, slot, key, out var exists);
            return exists ? value : null;
        }

        static ImcEntry HideParts(ImcEntry value)
            => value with { AttributeMask = 0 };
    }

    /// <summary> Parts with a custom attribute. Penumbra shows them unless a mod says otherwise. </summary>
    private JObject? CreateAttributeGroup(string name, PrimaryId id, EquipSlot slot, ItemParts parts, MetaDictionary defaults,
        bool showAll)
    {
        var options = new JArray();
        var defaultSettings = 0ul;
        foreach (var (attribute, materials) in parts.Attributes.Take(MaximumOptionCount))
        {
            if (!ShapeAttributeString.TryRead(attribute, out var key))
                continue;

            var entries = new ShapeAttributeHashSet();
            foreach (var (identifier, entry) in state.Atr.Where(change => change.Key.Attribute == key))
                entries.TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);

            var visible = GetModelSlots(slot).All(modelSlot => entries.CheckEntry(modelSlot, id, race) != false);
            if (visible || showAll)
                defaultSettings |= 1ul << options.Count;

            foreach (var identifier in defaults.Atr.Keys
                         .Where(identifier => identifier.Attribute == key && identifier.Id == id
                                                                          && GetModelSlots(slot).Contains(identifier.Slot)).ToArray())
                defaults.Remove(identifier);

            var option = CreateOption(GetReadableName(attribute, AttributePrefix), visible, materials);
            var manipulations = new JArray();
            foreach (var modelSlot in GetModelSlots(slot))
            {
                var identifier = new AtrIdentifier(modelSlot, id, key, GenderRace.Unknown);
                defaults.TryAdd(identifier, AtrEntry.False);
                manipulations.Add(MetaDictionary.Serialize(identifier, AtrEntry.True));
            }

            AddContainer(option, manipulations);
            options.Add(option);
        }

        return options.Count == 0 ? null : CreateGroup($"{name} - Extra Parts", "Multi", defaultSettings, options);
    }

    /// <summary> Custom shapes, for example different sizes. Penumbra does not use them unless a mod says otherwise. </summary>
    private JObject? CreateShapeGroup(string name, PrimaryId id, EquipSlot slot, ItemParts parts, MetaDictionary defaults)
    {
        var options = new JArray();
        var defaultSettings = 0ul;
        foreach (var shape in parts.Shapes)
        {
            if (options.Count == MaximumOptionCount)
                break;
            if (!ShapeAttributeString.TryRead(shape, out var key))
                continue;

            // Shapes that depend on what else is worn keep working on their own.
            var changes = state.Shp.Where(change => change.Key.Shape == key).ToArray();
            if (changes.Any(change => change.Key.ConnectorCondition != ShapeConnectorCondition.None))
                continue;

            var enabled = IsEnabled(changes);
            if (enabled)
                defaultSettings |= 1ul << options.Count;

            foreach (var identifier in defaults.Shp.Keys
                         .Where(identifier => identifier.Shape == key && identifier.Id == id
                                                                      && GetModelSlots(slot).Contains(identifier.Slot)).ToArray())
                defaults.Remove(identifier);

            // Only turned off if the mod itself turns it on for all items, so that other mods can still use the shape.
            var needsReset = defaults.Shp.Any(change => change.Key.Shape == key && change.Value.Value);
            var option = new JObject
            {
                ["Name"] = GetReadableName(shape, ShapePrefix),
                ["Description"] = $"Changes the shape of the model ({shape})."
            };
            var manipulations = new JArray();
            foreach (var modelSlot in GetModelSlots(slot))
            {
                var identifier = new ShpIdentifier(modelSlot, id, key, ShapeConnectorCondition.None, GenderRace.Unknown);
                if (needsReset)
                    defaults.TryAdd(identifier, ShpEntry.False);
                manipulations.Add(MetaDictionary.Serialize(identifier, ShpEntry.True));
            }

            AddContainer(option, manipulations);
            options.Add(option);
        }

        return options.Count == 0 ? null : CreateGroup($"{name} - Shapes", "Multi", defaultSettings, options);

        bool IsEnabled(IEnumerable<KeyValuePair<ShpIdentifier, ShpEntry>> changes)
        {
            var entries = new ShapeAttributeHashSet();
            foreach (var (identifier, entry) in changes)
                entries.TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);
            return GetModelSlots(slot).Any(modelSlot => entries.CheckEntry(modelSlot, id, race) == true);
        }
    }

    private static JObject CreateGroup(string name, string type, ulong defaultSettings, JArray options)
        => new()
        {
            ["Version"] = 0,
            ["Name"] = name,
            ["Description"] = "Recreated by Dellow from the parts of the model. The original names are not part of a snapshot.",
            ["Priority"] = 0,
            ["Type"] = type,
            ["DefaultSettings"] = defaultSettings,
            ["Options"] = options
        };

    private static JObject CreateOption(string name, bool visible, IReadOnlyCollection<string> materials)
    {
        var description = visible
            ? "This part was visible when the snapshot was saved."
            : "This part was hidden when the snapshot was saved.";
        if (materials.Count > 0)
            description += $"\nMaterials: {string.Join(", ", materials)}";
        return new JObject
        {
            ["Name"] = visible ? name : $"{name} (was hidden)",
            ["Description"] = description
        };
    }

    private static void AddContainer(JObject option, JArray manipulations)
    {
        option["Priority"] = 0;
        option["Files"] = new JObject();
        option["FileSwaps"] = new JObject();
        option["Manipulations"] = manipulations;
    }

    private static bool IsCustomName(string name, string prefix)
        => name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal);

    /// <summary> Shapes that Penumbra turns on by itself when two pieces of gear fit together. </summary>
    private static bool IsConnector(string shape)
        => ShapeAttributeString.TryRead(shape, out var key) && (key.IsWrist() || key.IsWaist() || key.IsAnkle());

    private static string GetReadableName(string name, string prefix)
    {
        var words = name[prefix.Length..].Replace('_', ' ').Trim();
        return words.Length == 0 ? name : char.ToUpperInvariant(words[0]) + words[1..];
    }

    // Glasses use the same kind of model as head gear.
    private static HumanSlot[] GetModelSlots(EquipSlot slot)
        => slot == EquipSlot.Head ? [HumanSlot.Head, HumanSlot.Glasses] : [slot.ToHumanSlot()];

    private static string GetSlotName(EquipSlot slot)
        => slot switch
        {
            EquipSlot.RFinger => "Right Ring",
            EquipSlot.LFinger => "Left Ring",
            _ => slot.ToString()
        };

    private static string GetVariantPrefix(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head => "atr_mv_",
            EquipSlot.Body => "atr_tv_",
            EquipSlot.Hands => "atr_gv_",
            EquipSlot.Legs => "atr_dv_",
            EquipSlot.Feet => "atr_sv_",
            EquipSlot.Ears => "atr_ev_",
            EquipSlot.Neck => "atr_nv_",
            EquipSlot.Wrists => "atr_wv_",
            _ => "atr_rv_"
        };

    [GeneratedRegex(@"^chara/(equipment/e|accessory/a)(?<id>\d{4})/model/c\d{4}[ea]\k<id>_(?<slot>[a-z]{3})\.mdl$",
        RegexOptions.IgnoreCase)]
    private static partial Regex GearModelRegex();
}
