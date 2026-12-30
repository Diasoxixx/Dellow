using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Penumbra.Collections.Cache;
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
/// <param name="Body"> The second number of the model of weapons, otherwise zero. </param>
public readonly record struct WornItem(PrimaryId Id, Variant Variant, string Name, SecondaryId Body = default)
{
    /// <summary> Glasses have no slot of their own in Penumbra, but can be worn together with a hat. </summary>
    public const EquipSlot GlassesSlot = EquipSlot.All;
}

/// <summary>
/// Recreates the options of a mod that show and hide parts of a model. A snapshot has the whole model, and separately the
/// information which of its parts were visible. This turns that information back into options that can be changed.
/// Options that replace files cannot be recreated, since a snapshot only has the files that were in use.
/// </summary>
/// <param name="state"> Everything the mods had changed when the look was saved. </param>
/// <param name="race"> The race of the character, or unknown. </param>
/// <param name="worn"> The items that the character wore, as far as they are known. </param>
/// <param name="readGameFile"> Reads a file of the unmodded game. </param>
public sealed partial class PmpToggleBuilder(MetaDictionary state, GenderRace race,
    IReadOnlyDictionary<EquipSlot, WornItem> worn, Func<string, byte[]?> readGameFile)
{
    private const string AttributePrefix = "atrx_";
    private const string ShapePrefix = "shpx_";
    private const int MaximumOptionCount = 32;

    /// <summary> Sorts "part 10" after "part 9". </summary>
    private static readonly Comparer<string> NaturalComparer = Comparer<string>.Create((left, right) =>
    {
        var result = string.CompareOrdinal(PadNumbers(left), PadNumbers(right));
        return result != 0 ? result : string.CompareOrdinal(left, right);

        static string PadNumbers(string text)
            => NumberRegex().Replace(text, number => number.Value.PadLeft(10, '0'));
    });

    /// <summary> What all models of an item have in common, since there may be one for each race. </summary>
    private sealed class ItemParts
    {
        public readonly SortedDictionary<int, ModelPart> Variants = [];
        public readonly SortedDictionary<string, ModelPart> Attributes = new(NaturalComparer);

        /// <summary> The pieces that have no toggle in the original mod. </summary>
        public readonly SortedDictionary<string, ModelPart> Pieces = new(StringComparer.Ordinal);
        public readonly SortedSet<string> Shapes = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Adds the option groups for all exported gear, except for parts that other options already control.
    /// </summary>
    /// <param name="showAll"> Show every part unless the user turns it off, instead of only those that were visible. </param>
    /// <returns> How many pieces of gear have no option at all. </returns>
    public int AddTo(PmpExportPlan plan, bool showAll)
    {
        var defaults = plan.Manipulations;
        var claimedVariants = plan.ClaimedManipulations.OfType<ImcIdentifier>()
            .Select(GearModel.From).ToHashSet();
        var claimedAttributes = plan.ClaimedManipulations.OfType<AtrIdentifier>()
            .Select(identifier => identifier.Attribute.ToString()).ToHashSet();
        var claimedShapes = plan.ClaimedManipulations.OfType<ShpIdentifier>()
            .Select(identifier => identifier.Shape.ToString()).ToHashSet();
        var claimedGear = plan.ClaimedPaths.Select(GearModel.Parse).ToHashSet();
        var withoutOptions = 0;
        foreach (var (gear, parts) in ReadGear(plan.GetModels()))
        {
            var groupCount = plan.Groups.Count;
            if (claimedVariants.Contains(gear))
                parts.Variants.Clear();
            foreach (var attribute in claimedAttributes)
                parts.Attributes.Remove(attribute);
            parts.Shapes.ExceptWith(claimedShapes);

            var name = gear.GetName(worn);
            AddGroup(CreateVariantGroup(name, gear, parts, showAll));
            // Penumbra has custom attributes and shapes only for what is worn on the body.
            if (gear.IsWeapon)
                continue;

            AddGroup(CreateAttributeGroup($"{name} - Extra Parts", gear.Id, gear.Slot, parts.Attributes, defaults, showAll,
                attribute => GetReadableName(attribute, AttributePrefix)));
            AddGroup(CreateAttributeGroup($"{name} - Pieces", gear.Id, gear.Slot, parts.Pieces, defaults, showAll,
                _ => null));
            AddGroup(CreateShapeGroup(name, gear.Id, gear.Slot, parts, defaults));
            if (plan.Groups.Count == groupCount && !claimedVariants.Contains(gear) && !claimedGear.Contains(gear))
                ++withoutOptions;
        }

        return withoutOptions;

        void AddGroup(JObject? group)
        {
            if (group != null)
                plan.Groups.Add(group);
        }
    }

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

        // The same name can be used by gear that is not exported, which would then be listed for the mod.
        var ids = plan.Files.Keys.Concat(plan.Swaps.Keys).Select(GearModel.Parse).OfType<GearModel>().Select(gear => gear.Id).ToHashSet();
        foreach (var (identifier, entry) in state.Shp)
            if (IsExported(identifier.Id) && names.Contains(identifier.Shape.ToString()))
                plan.Manipulations.TryAdd(identifier, entry);
        foreach (var (identifier, entry) in state.Atr)
            if (IsExported(identifier.Id) && names.Contains(identifier.Attribute.ToString()))
                plan.Manipulations.TryAdd(identifier, entry);
        return names;

        bool IsExported(PrimaryId? id)
            => id is not { Id: > 0 } number || ids.Contains(number);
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

    private static SortedDictionary<GearModel, ItemParts> ReadGear(IEnumerable<(string GamePath, string FilePath)> models)
    {
        var result = new SortedDictionary<GearModel, ItemParts>(Comparer<GearModel>.Create((left, right)
            => (left.IsWeapon, left.Slot, left.Id.Id, left.Body.Id).CompareTo((right.IsWeapon, right.Slot, right.Id.Id, right.Body.Id))));
        foreach (var (gamePath, model) in ReadModels(models.Where(model => GearModel.Parse(model.GamePath) != null)))
        {
            var gear = GearModel.Parse(gamePath)!.Value.GetPartOwner();
            if (!result.TryGetValue(gear, out var parts))
                result[gear] = parts = new ItemParts();
            ReadParts(model, gear.Slot, parts);
        }

        return result;
    }

    private static void ReadParts(MdlFile model, EquipSlot slot, ItemParts parts)
    {
        var variantPrefixes = GetVariantPrefixes(slot);
        foreach (var (meshIndex, mesh) in model.Meshes.Index())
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
                    if (variantPrefixes.Any(prefix => attribute.Length == prefix.Length + 1
                                                      && attribute.StartsWith(prefix, StringComparison.Ordinal))
                        && attribute[^1] - 'a' is >= 0 and < ImcEntry.NumAttributes)
                        AddPart(parts.Variants, attribute[^1] - 'a');
                    else if (IsCustomName(attribute, ModelPieceMarker.AttributePrefix))
                        AddPart(parts.Pieces, attribute);
                    else if (IsCustomName(attribute, AttributePrefix))
                        AddPart(parts.Attributes, attribute);
                }

                continue;

                void AddPart<TKey>(SortedDictionary<TKey, ModelPart> known, TKey key) where TKey : notnull
                {
                    if (!known.TryGetValue(key, out var part))
                        known[key] = part = new ModelPart();
                    if (material.Length > 0)
                        part.Materials.Add(material);
                    part.Location.Add(model, meshIndex, subMesh);
                }
            }
        }

        foreach (var shape in model.Shapes)
            if (IsCustomName(shape.ShapeName, ShapePrefix) && !IsConnector(shape.ShapeName))
                parts.Shapes.Add(shape.ShapeName);
    }

    /// <summary> The parts that belong to a variant of the item. This is what most mods use for their options. </summary>
    private JObject? CreateVariantGroup(string name, GearModel gear, ItemParts parts, bool showAll)
    {
        if (parts.Variants.Count == 0)
            return null;

        var changed = state.Imc
            .Where(change => GearModel.From(change.Key) == gear)
            .ToDictionary(change => change.Key.Variant, change => change.Value);
        var gameFile = readGameFile(gear.ToImc((Variant)1).GamePathString());
        var wornVariant = gear.FindWorn(worn)?.Variant;
        var variant = wornVariant
                      ?? changed.Keys.Where(key => key.Id > 0).OrderBy(key => key.Id).FirstOrDefault((Variant)1);
        if (GetEntry(variant) is not { } entry)
            return null;

        // Penumbra can apply the options to all variants, but then it uses the same settings or those of the game for all.
        var variants = Enumerable.Range(1, gameFile == null ? 0 : BitConverter.ToUInt16(gameFile)).Select(i => (Variant)i)
            .Union(changed.Keys.Where(key => key.Id > 0)).ToArray();
        var onlyAttributes = variants.All(key => GetGameEntry(key) is { } original
                                                 && HideParts(GetEntry(key)!.Value) == HideParts(original));
        var allVariants = onlyAttributes || variants.All(key => GetEntry(key) is { } other && HideParts(other) == HideParts(entry));
        // All variants get the parts of this one, which can only be right if it is the one that was worn.
        var toggles = parts.Variants.Keys.Aggregate(0, (mask, index) => mask | (1 << index));
        if (wornVariant == null && variants.Any(key => ((GetEntry(key)!.Value.AttributeMask ^ entry.AttributeMask) & toggles) != 0))
            allVariants = false;

        // Penumbra does not accept groups without a material.
        if (entry.MaterialId == 0)
        {
            if (!onlyAttributes)
                return null;
            entry = entry with { MaterialId = 1 };
        }

        var options = new JArray();
        var defaultSettings = 0ul;
        var names = PartNames.Create(parts.Variants.Values, false);
        foreach (var (index, part) in parts.Variants)
        {
            var mask = 1 << index;
            var visible = (entry.AttributeMask & mask) != 0;
            if (visible || showAll)
                defaultSettings |= 1ul << options.Count;
            var option = CreateOption(null, $"Part {(char)('A' + index)}", visible, part, names);
            option["AttributeMask"] = mask;
            options.Add(option);
        }

        // The options turn parts on, so the group itself must not show them.
        var identifier = gear.ToImc(variant);
        var serialized = MetaDictionary.Serialize(identifier,
            entry with { AttributeMask = (ushort)(entry.AttributeMask & ~toggles) })["Manipulation"]!;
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

            var value = ImcFile.GetEntry(gameFile, gear.Slot, key, out var exists);
            return exists ? value : null;
        }

        static ImcEntry HideParts(ImcEntry value)
            => value with { AttributeMask = 0 };
    }

    /// <summary> Parts with a custom attribute. Penumbra shows them unless a mod says otherwise. </summary>
    private JObject? CreateAttributeGroup(string name, PrimaryId id, EquipSlot slot,
        SortedDictionary<string, ModelPart> parts, MetaDictionary defaults, bool showAll, Func<string, string?> getName)
    {
        var options = new JArray();
        var defaultSettings = 0ul;
        var names = PartNames.Create(parts.Values, parts.Keys.Any(attribute => getName(attribute) != null));
        foreach (var (attribute, part) in parts.Take(MaximumOptionCount))
        {
            if (!ShapeAttributeString.TryRead(attribute, out var key))
                continue;

            var entries = new ShapeAttributeHashSet();
            foreach (var (identifier, entry) in state.Atr.Where(change => change.Key.Attribute == key))
                entries.TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);

            // Nobody knows which one is right if it is shown as a hat, but not as glasses. Then it stays as the mod had it.
            var shown = GetWornSlots(id, slot).Select(modelSlot => entries.CheckEntry(modelSlot, id, race) != false).Distinct().ToArray();
            if (shown.Length > 1)
                continue;

            var visible = shown[0];
            if (visible || showAll)
                defaultSettings |= 1ul << options.Count;

            foreach (var identifier in defaults.Atr.Keys
                         .Where(identifier => identifier.Attribute == key && identifier.Id == id
                                                                          && GetModelSlots(slot).Contains(identifier.Slot)).ToArray())
                defaults.Remove(identifier);

            var option = CreateOption(getName(attribute), $"Piece {options.Count + 1}", visible, part, names);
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

        return options.Count == 0 ? null : CreateGroup(name, "Multi", defaultSettings, options);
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

            if (IsEnabled(changes) is not { } enabled)
                continue;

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

        // Null if it is not the same for hats and glasses, and nobody knows what this was worn as.
        bool? IsEnabled(IEnumerable<KeyValuePair<ShpIdentifier, ShpEntry>> changes)
        {
            var entries = new ShapeAttributeHashSet();
            foreach (var (identifier, entry) in changes)
                entries.TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);
            var shown = GetWornSlots(id, slot).Select(modelSlot => entries.CheckEntry(modelSlot, id, race) == true).Distinct().ToArray();
            return shown.Length == 1 ? shown[0] : null;
        }
    }

    private static JObject CreateGroup(string name, string type, ulong defaultSettings, JArray options)
        => new()
        {
            ["Version"] = 0,
            ["Name"] = name,
            ["Description"] = "Recreated by Dellow from the parts of the model. The original names are not part of a look.",
            ["Priority"] = 0,
            ["Type"] = type,
            ["DefaultSettings"] = defaultSettings,
            ["Options"] = options
        };

    /// <param name="name"> What the creator of the mod called the part, if that is known. </param>
    /// <param name="number"> What to call it if nothing else tells it apart from the others. </param>
    /// <param name="visible"> Whether the character showed it. </param>
    /// <param name="part"> The part itself. </param>
    /// <param name="names"> What all parts of the group look like. </param>
    private static JObject CreateOption(string? name, string number, bool visible, ModelPart part, IReadOnlyDictionary<ModelPart, string?> names)
    {
        var look = names[part];
        if (name != null)
            name = look == null ? name : $"{name} - {look}";
        else if (look == null)
            name = number;
        else
            name = char.ToUpperInvariant(look[0]) + look[1..] + (names.Values.Count(other => other == look) > 1 ? $" ({number})" : string.Empty);
        var description = visible
            ? "This part was visible when the look was saved."
            : "This part was hidden when the look was saved.";
        description += $"\n{number}";
        if (part.Materials.Count > 0)
            description += $"\nMaterials: {string.Join(", ", part.Materials)}";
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

    /// <summary> Where the character wore the item. It can be shown as glasses while it is hidden as a hat, or the other way around. </summary>
    private HumanSlot[] GetWornSlots(PrimaryId id, EquipSlot slot)
    {
        if (slot != EquipSlot.Head)
            return GetModelSlots(slot);

        var isHat = worn.TryGetValue(EquipSlot.Head, out var hat) && hat.Id == id;
        var isGlasses = worn.TryGetValue(WornItem.GlassesSlot, out var glasses) && glasses.Id == id;
        return isHat == isGlasses ? GetModelSlots(slot) : [isHat ? HumanSlot.Head : HumanSlot.Glasses];
    }

    internal static string[] GetVariantPrefixes(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Head => ["atr_mv_"],
            EquipSlot.Body => ["atr_tv_"],
            EquipSlot.Hands => ["atr_gv_"],
            EquipSlot.Legs => ["atr_dv_"],
            EquipSlot.Feet => ["atr_sv_"],
            EquipSlot.Ears => ["atr_ev_"],
            EquipSlot.Neck => ["atr_nv_"],
            EquipSlot.Wrists => ["atr_wv_"],
            EquipSlot.Unknown => ["atr_parts_", "atr_bv_"],
            _ => ["atr_rv_"]
        };

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
