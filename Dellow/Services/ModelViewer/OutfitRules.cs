using Dellow.Services.RaceConversion;
using Newtonsoft.Json.Linq;
using Penumbra.Collections.Cache;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using Penumbra.Meta;
using Penumbra.Meta.Manipulations;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Which parts of an outfit and of the character make room for each other. For example, a helmet can hide the hair, and
/// long gloves hide sleeves. The settings for that come from the game and from the mods of the look.
/// </summary>
internal sealed class OutfitRules
{
    private const string CustomShapePrefix = "shpx_";
    private const string WristConnectorPrefix = CustomShapePrefix + "wr_";
    private const string WaistConnectorPrefix = CustomShapePrefix + "wa_";
    private const string AnkleConnectorPrefix = CustomShapePrefix + "an_";

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly ModelRace _modelRace;
    private readonly IReadOnlyDictionary<HumanSlot, PrimaryId> _worn;
    private readonly EqpEntry _entry;
    private readonly HashSet<HumanSlot> _hiddenSlots = [];
    private readonly HashSet<(HumanSlot Slot, string Attribute)> _hiddenAttributes = [];
    private readonly HashSet<(HumanSlot Slot, string Shape)> _gameShapes = [];
    private readonly Dictionary<string, ShapeAttributeHashSet> _customAttributes = [];
    private readonly Dictionary<ShapeConnectorCondition, Dictionary<string, ShapeAttributeHashSet>> _customShapes = [];

    /// <param name="files"> The files and settings of the look. </param>
    /// <param name="race"> The race and gender of the character. </param>
    /// <param name="worn"> The models of the slots that are shown. Slots that are missing or zero have nothing in them. </param>
    public OutfitRules(LookFiles files, GenderRace race, IReadOnlyDictionary<HumanSlot, PrimaryId> worn)
    {
        _files = files;
        _race = race;
        _modelRace = race.Split().Item2;
        _worn = worn;
        _entry = Combine();

        FindHiddenSlots();
        ApplyHead();
        ApplyHands();
        ApplyLegsAndFeet();
        ReadCustomEntries();
    }

    /// <summary> Whether the ring of skin between the head and the body is hidden. </summary>
    public bool IsNeckHidden
        => _hiddenAttributes.Contains((HumanSlot.Body, "atr_nek"));

    public bool IsTailHidden
        => !Has(EqpEntry.BodyShowTail) || !Has(EqpEntry.LegsShowTail);

    /// <summary> The settings of all pieces together, for the report. </summary>
    public string Describe()
        => $"gear settings {(ulong)_entry:X16}, hidden [{string.Join(' ', _hiddenSlots)}]";

    /// <summary> Whether the whole model in a slot is not shown. </summary>
    public bool IsHidden(HumanSlot slot)
        => _hiddenSlots.Contains(slot);

    /// <summary> Whether the parts of a model with an attribute are not shown. Does not know about the variants of items. </summary>
    public bool IsHidden(HumanSlot slot, string attribute)
        => _hiddenAttributes.Contains((slot, attribute))
           || IsTurnedOff(slot, attribute);

    /// <summary> The same without what the pieces do to each other, for one that is shown on its own. </summary>
    public bool IsTurnedOff(HumanSlot slot, string attribute)
        => attribute == (HasTail ? "atr_tlh" : "atr_tls")
           || (_customAttributes.TryGetValue(attribute, out var entries) && Check(entries, slot) == false);

    /// <summary> The shapes that mods turn on, for a piece that is shown on its own. </summary>
    public IReadOnlySet<string> GetCustomShapes(HumanSlot slot, IEnumerable<string> available)
    {
        var general = GetCustomShapes(ShapeConnectorCondition.None);
        return available.Where(shape => general.TryGetValue(shape, out var entries) && Check(entries, slot) == true).ToHashSet();
    }

    /// <summary> The shapes that are turned on in each model. </summary>
    /// <param name="available"> The names of all shapes of each model that is shown. </param>
    public IReadOnlyDictionary<HumanSlot, IReadOnlySet<string>> GetShapes(
        IReadOnlyDictionary<HumanSlot, IReadOnlyList<string>> available)
    {
        var general = GetCustomShapes(ShapeConnectorCondition.None);
        var result = available.ToDictionary(item => item.Key, item => item.Value
            .Where(shape => _gameShapes.Contains((item.Key, shape))
                            || (IsCustom(shape) && general.TryGetValue(shape, out var entries)
                                                && Check(entries, item.Key) == true))
            .ToHashSet());

        Connect(HumanSlot.Body, HumanSlot.Hands, WristConnectorPrefix, ShapeConnectorCondition.Wrists);
        Connect(HumanSlot.Body, HumanSlot.Legs, WaistConnectorPrefix, ShapeConnectorCondition.Waist);
        Connect(HumanSlot.Legs, HumanSlot.Feet, AnkleConnectorPrefix, ShapeConnectorCondition.Ankles);
        return result.ToDictionary(item => item.Key, IReadOnlySet<string> (item) => item.Value);

        // Two neighbors that both have a shape for the same seam use it, unless a mod says otherwise.
        void Connect(HumanSlot first, HumanSlot second, string prefix, ShapeConnectorCondition condition)
        {
            if (!available.TryGetValue(first, out var firstShapes) || !available.TryGetValue(second, out var secondShapes))
                return;

            var shared = firstShapes.Intersect(secondShapes)
                .Where(shape => shape.Length > prefix.Length && shape.StartsWith(prefix, StringComparison.Ordinal)
                                                             && !IsTurnedOff(shape, first) && !IsTurnedOff(shape, second))
                .ToArray();
            if (shared.Length == 0)
                return;

            result[first].UnionWith(shared);
            result[second].UnionWith(shared);
            foreach (var (shape, entries) in GetCustomShapes(condition))
            {
                if (firstShapes.Contains(shape) && Check(entries, first) == true)
                    result[first].Add(shape);
                if (secondShapes.Contains(shape) && Check(entries, second) == true)
                    result[second].Add(shape);
            }
        }

        bool IsTurnedOff(string shape, HumanSlot slot)
            => general.TryGetValue(shape, out var entries) && Check(entries, slot) == false;
    }

    /// <summary> Whether mods turn a shape on, and not the game. </summary>
    public static bool IsCustom(string shape)
        => shape.Length > CustomShapePrefix.Length && shape.StartsWith(CustomShapePrefix, StringComparison.Ordinal);

    private bool HasTail
        => _modelRace is ModelRace.Miqote or ModelRace.AuRa or ModelRace.Hrothgar;

    private bool Has(EqpEntry flag)
        => (_entry & flag) != 0;

    private PrimaryId GetId(HumanSlot slot)
        => _worn.GetValueOrDefault(slot);

    private bool? Check(ShapeAttributeHashSet entries, HumanSlot slot)
        => entries.CheckEntry(slot, GetId(slot), _race);

    /// <summary> The settings of all pieces together. Pieces that cover other slots also decide for these. </summary>
    private EqpEntry Combine()
    {
        var bodyId = GetId(HumanSlot.Body);
        var body = _files.GetEqp(bodyId, EquipSlot.Body);
        var head = _files.GetEqp(body.HasFlag(EqpEntry.BodyShowHead) ? GetId(HumanSlot.Head) : bodyId, EquipSlot.Head);
        var hands = _files.GetEqp(body.HasFlag(EqpEntry.BodyShowHand) ? GetId(HumanSlot.Hands) : bodyId, EquipSlot.Hands);
        var legsId = body.HasFlag(EqpEntry.BodyShowLeg) ? GetId(HumanSlot.Legs) : bodyId;
        var legs = _files.GetEqp(legsId, EquipSlot.Legs);
        var feet = _files.GetEqp(legs.HasFlag(EqpEntry.LegsShowFoot) ? GetId(HumanSlot.Feet) : legsId, EquipSlot.Feet);

        // Hats that do not fit a race are not shown on it, so they should not hide anything either.
        if (body.HasFlag(EqpEntry.BodyShowHead) && !IsHatShown(ApplyGlobalEntries(head)))
        {
            _hiddenSlots.Add(HumanSlot.Head);
            head = _files.GetEqp(default, EquipSlot.Head);
        }

        return ApplyGlobalEntries(PreferLongerFeet(PreferLongerHands(body | head | hands | legs | feet)));
    }

    private bool IsHatShown(EqpEntry entry)
        => _modelRace switch
        {
            ModelRace.Hrothgar => entry.HasFlag(EqpEntry.HeadShowHrothgarHat),
            ModelRace.Viera => entry.HasFlag(EqpEntry.HeadShowVieraHat),
            _ => true
        };

    // The same as in Penumbra's EqpCache, which has it from the game.
    private static EqpEntry PreferLongerHands(EqpEntry entry)
    {
        if (!entry.HasFlag(EqpEntry.HandsHideForearm))
            return entry;

        return entry.HasFlag(entry.HasFlag(EqpEntry.HandsHideElbow) ? EqpEntry.BodyHideGlovesL : EqpEntry.BodyHideGlovesM)
            ? (entry | EqpEntry.BodyHideGloveCuffs) & ~EqpEntry.BodyHideGlovesS
            : entry & ~(EqpEntry.BodyHideGloveCuffs | EqpEntry.BodyHideGlovesS);
    }

    private static EqpEntry PreferLongerFeet(EqpEntry entry)
    {
        if (!entry.HasFlag(EqpEntry.FeetHideCalf))
            return entry;

        return entry.HasFlag(EqpEntry.FeetHideKnee) || !entry.HasFlag(EqpEntry._20)
            ? entry & ~(EqpEntry.LegsHideBootsS | EqpEntry.LegsHideBootsM)
            : (entry | EqpEntry.LegsHideBootsM) & ~EqpEntry.LegsHideBootsS;
    }

    /// <summary> Settings of mods that are not about one piece of gear. </summary>
    private EqpEntry ApplyGlobalEntries(EqpEntry entry)
    {
        foreach (var item in _files.Look.Manipulations.GlobalEqp)
            entry = item.Type switch
            {
                GlobalEqpType.DoNotHideEarrings when item.Condition == GetId(HumanSlot.Ears)
                    => entry | EqpEntry.HeadShowEarringsHyurRoe | EqpEntry.HeadShowEarringsLalaElezen
                       | EqpEntry.HeadShowEarringsMiqoHrothViera | EqpEntry.HeadShowEarringsAura,
                GlobalEqpType.DoNotHideNecklace when item.Condition == GetId(HumanSlot.Neck)
                    => entry | EqpEntry.BodyShowNecklace | EqpEntry.HeadShowNecklace,
                GlobalEqpType.DoNotHideBracelets when item.Condition == GetId(HumanSlot.Wrists)
                    => entry | EqpEntry.BodyShowBracelet | EqpEntry.HandShowBracelet,
                GlobalEqpType.DoNotHideRingR when item.Condition == GetId(HumanSlot.RFinger) => entry | EqpEntry.HandShowRingR,
                GlobalEqpType.DoNotHideRingL when item.Condition == GetId(HumanSlot.LFinger) => entry | EqpEntry.HandShowRingL,
                GlobalEqpType.DoNotHideHrothgarHats => entry | EqpEntry.HeadShowHrothgarHat,
                GlobalEqpType.DoNotHideVieraHats => entry | EqpEntry.HeadShowVieraHat,
                GlobalEqpType.HideHorns => entry & ~EqpEntry.HeadShowEarAuRa,
                GlobalEqpType.HideMiqoteEars => entry & ~EqpEntry.HeadShowEarMiqote,
                GlobalEqpType.HideVieraEars => entry & ~EqpEntry.HeadShowEarViera,
                _ => entry
            };
        return entry;
    }

    private void FindHiddenSlots()
    {
        HideSlotUnless(HumanSlot.Head, EqpEntry.BodyShowHead);
        HideSlotUnless(HumanSlot.Hands, EqpEntry.BodyShowHand);
        HideSlotUnless(HumanSlot.Legs, EqpEntry.BodyShowLeg);
        HideSlotUnless(HumanSlot.Feet, EqpEntry.LegsShowFoot);
        HideSlotUnless(HumanSlot.Ears, _modelRace switch
        {
            ModelRace.Elezen or ModelRace.Lalafell => EqpEntry.HeadShowEarringsLalaElezen,
            ModelRace.Miqote or ModelRace.Hrothgar or ModelRace.Viera => EqpEntry.HeadShowEarringsMiqoHrothViera,
            ModelRace.AuRa => EqpEntry.HeadShowEarringsAura,
            _ => EqpEntry.HeadShowEarringsHyurRoe
        });
        HideSlotUnless(HumanSlot.Neck, EqpEntry.BodyShowNecklace, EqpEntry.HeadShowNecklace);
        HideSlotUnless(HumanSlot.Wrists, EqpEntry.BodyShowBracelet, EqpEntry.HandShowBracelet);
        HideSlotUnless(HumanSlot.RFinger, EqpEntry.HandShowRingR);
        HideSlotUnless(HumanSlot.LFinger, EqpEntry.HandShowRingL);
        if (_modelRace == ModelRace.Viera)
        {
            HideSlotUnless(HumanSlot.Ear, EqpEntry.HeadShowEarViera);
            // Players can also choose to have no ears below what they wear on the head.
            if (GetId(HumanSlot.Head).Id != 0 && !IsHidden(HumanSlot.Head)
                                              && _files.Look.Design["Equipment"]?["VieraEars"]?["Show"] is JValue { Value: false })
                _hiddenSlots.Add(HumanSlot.Ear);
        }

        if (Has(EqpEntry.HeadHideHair) && !Has(EqpEntry.HeadShowHairOverride))
            _hiddenSlots.Add(HumanSlot.Hair);

        void HideSlotUnless(HumanSlot slot, params ReadOnlySpan<EqpEntry> flags)
        {
            foreach (var flag in flags)
                if (!Has(flag))
                    _hiddenSlots.Add(slot);
        }
    }

    private void ApplyHead()
    {
        if (Has(EqpEntry.HeadHideScalp))
        {
            _hiddenAttributes.Add((HumanSlot.Hair, "atr_kam"));
            _gameShapes.Add((HumanSlot.Hair, "shp_hib"));
        }

        if (Has(EqpEntry.HeadHideNeck))
        {
            _hiddenAttributes.Add((HumanSlot.Body, "atr_nek"));
            _gameShapes.Add((HumanSlot.Body, "shp_nek"));
        }

        if (Has(EqpEntry.BodyHideGorget))
            _hiddenAttributes.Add((HumanSlot.Head, "atr_inr"));

        // The ears of Viera are a model of their own.
        var (flag, attribute) = _modelRace switch
        {
            ModelRace.Miqote => (EqpEntry.HeadShowEarMiqote, "atr_top"),
            ModelRace.AuRa => (EqpEntry.HeadShowEarAuRa, "atr_hrn"),
            ModelRace.Midlander or ModelRace.Highlander or ModelRace.Elezen or ModelRace.Lalafell or ModelRace.Roegadyn
                => (EqpEntry.HeadShowEarHuman, "atr_mim"),
            _ => default
        };
        if (attribute != null && !Has(flag))
            foreach (var slot in new[] { HumanSlot.Face, HumanSlot.Hair })
                _hiddenAttributes.Add((slot, attribute));
    }

    /// <summary> Either the gloves go over the sleeves, or the sleeves over the gloves. </summary>
    private void ApplyHands()
    {
        var isMedium = Has(EqpEntry.HandsHideForearm);
        var isLong = isMedium && Has(EqpEntry.HandsHideElbow);
        if (Has(isMedium ? EqpEntry.BodyHideGloveCuffs : EqpEntry.BodyHideGlovesS))
        {
            _hiddenAttributes.Add((HumanSlot.Hands, "atr_arm"));
            _gameShapes.Add((HumanSlot.Hands, "shp_glv"));
            return;
        }

        if (isMedium)
            _hiddenAttributes.Add((HumanSlot.Body, "atr_hij"));
        if (isLong)
            _hiddenAttributes.Add((HumanSlot.Body, "atr_ude"));

        // The sleeve gets thinner up to where the gloves end.
        if (isLong)
            _gameShapes.Add((HumanSlot.Body, "shp_kat"));
        else if (isMedium)
            _gameShapes.Add((HumanSlot.Body, "shp_ude"));
        else if (GetId(HumanSlot.Hands).Id != 0)
            _gameShapes.Add((HumanSlot.Body, "shp_hij"));
    }

    /// <summary> Either the boots go over the trousers, or the trousers over the boots. </summary>
    private void ApplyLegsAndFeet()
    {
        if (Has(EqpEntry.BodyHideWaist))
        {
            _hiddenAttributes.Add((HumanSlot.Legs, "atr_kod"));
            _gameShapes.Add((HumanSlot.Legs, "shp_kos"));
        }

        if (Has(EqpEntry.LegsHideKneePads))
        {
            _hiddenAttributes.Add((HumanSlot.Feet, "atr_lpd"));
            _gameShapes.Add((HumanSlot.Feet, "shp_lpd"));
        }

        // Many short boots only have the setting for the knee, which does nothing without the one for the calf.
        var isMedium = Has(EqpEntry.FeetHideCalf);
        var isLong = isMedium && Has(EqpEntry.FeetHideKnee);
        if (Has(isMedium ? EqpEntry.LegsHideBootsM : EqpEntry.LegsHideBootsS))
        {
            _hiddenAttributes.Add((HumanSlot.Feet, "atr_leg"));
            _gameShapes.Add((HumanSlot.Feet, "shp_leg"));
            return;
        }

        if (isMedium)
            _hiddenAttributes.Add((HumanSlot.Legs, "atr_sne"));
        if (isLong)
            _hiddenAttributes.Add((HumanSlot.Legs, "atr_hiz"));

        if (isLong)
            _gameShapes.Add((HumanSlot.Legs, "shp_mom"));
        else if (isMedium)
            _gameShapes.Add((HumanSlot.Legs, "shp_hiz"));
        else if (Has(EqpEntry.FeetHideAnkle) || Has(EqpEntry.FeetHideKnee))
            _gameShapes.Add((HumanSlot.Legs, "shp_sne"));
    }

    private void ReadCustomEntries()
    {
        foreach (var (identifier, entry) in _files.Look.Manipulations.Atr)
            GetEntries(_customAttributes, identifier.Attribute.ToString())
                .TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);

        foreach (var (identifier, entry) in _files.Look.Manipulations.Shp)
        {
            if (!_customShapes.TryGetValue(identifier.ConnectorCondition, out var shapes))
                _customShapes[identifier.ConnectorCondition] = shapes = [];
            GetEntries(shapes, identifier.Shape.ToString())
                .TrySet(identifier.Slot, identifier.Id, identifier.GenderRaceCondition, entry.Value, out _);
        }

        static ShapeAttributeHashSet GetEntries(Dictionary<string, ShapeAttributeHashSet> all, string name)
        {
            if (!all.TryGetValue(name, out var entries))
                all[name] = entries = new ShapeAttributeHashSet();
            return entries;
        }
    }

    private IReadOnlyDictionary<string, ShapeAttributeHashSet> GetCustomShapes(ShapeConnectorCondition condition)
        => _customShapes.TryGetValue(condition, out var shapes) ? shapes : new Dictionary<string, ShapeAttributeHashSet>();
}
