using Newtonsoft.Json.Linq;

namespace Dellow.Features.Pmp;

/// <summary>
/// The conditions that make a group or option of a mod depend on other options, in the format of Penumbra.
/// </summary>
public static class ModConditions
{
    /// <summary> Finds all options that a group or its options depend on, or null if there is a condition that cannot be used. </summary>
    public static HashSet<Guid>? GetReferences(JObject group)
    {
        var result = new HashSet<Guid>();
        return GetOptions(group).Prepend(group).All(item => Collect(item["Condition"], result)) ? result : null;
    }

    /// <summary> Whether a group or its options depend on others, or belong below another one. </summary>
    public static bool IsDependent(JObject group)
        => group["ParentSetting"] is { Type: not JTokenType.Null }
           || GetOptions(group).Prepend(group).Any(item => item["Condition"] is { Type: not JTokenType.Null });

    public static bool Evaluate(JToken? condition, IReadOnlySet<Guid> enabled)
        => condition is not JObject value
           || value["Type"]?.ToString() switch
           {
               "True" => true,
               "And" => GetConditions(value).All(item => Evaluate(item, enabled)),
               "Or" => GetConditions(value).Any(item => Evaluate(item, enabled)),
               "Not" => !Evaluate(value["Condition"], enabled),
               "Setting" => GetId(value, "Setting") is { } id && enabled.Contains(id),
               _ => false
           };

    /// <summary> The options to turn on for a condition. Finds one way at most, and none for conditions that need an option to be off. </summary>
    public static IEnumerable<Guid> GetRequired(JToken? condition)
        => condition is not JObject value
            ? []
            : value["Type"]?.ToString() switch
            {
                "And" => GetConditions(value).SelectMany(GetRequired),
                "Or" => GetConditions(value).Take(1).SelectMany(GetRequired),
                "Setting" when GetId(value, "Setting") is { } id => [id],
                _ => []
            };

    /// <summary> Gives a group and everything that it refers to new identifiers, since two mods may use the same ones. </summary>
    /// <param name="group"> The group to change. </param>
    /// <param name="ids"> The new identifiers of all groups and options that are exported. </param>
    public static void ReplaceIds(JObject group, IReadOnlyDictionary<Guid, Guid> ids)
    {
        foreach (var item in GetOptions(group).Prepend(group))
        {
            Replace(item, "Id");
            foreach (var condition in (item["Condition"] as JObject)?.DescendantsAndSelf().OfType<JObject>() ?? [])
                Replace(condition, "Setting");
        }

        // Only decides where Penumbra shows the group, so it does not matter if the parent is not exported.
        Replace(group, "ParentSetting");
        return;

        void Replace(JObject item, string name)
        {
            if (GetId(item, name) is { } id && ids.TryGetValue(id, out var replacement))
                item[name] = replacement.ToString();
            else
                item.Remove(name);
        }
    }

    public static IEnumerable<JObject> GetOptions(JObject group)
        => (group["Options"] as JArray ?? []).OfType<JObject>();

    public static Guid? GetId(JObject item, string name = "Id")
        => Guid.TryParse(item[name]?.ToString(), out var id) ? id : null;

    private static IEnumerable<JToken> GetConditions(JObject condition)
        => condition["Conditions"] as JArray ?? [];

    private static bool Collect(JToken? condition, HashSet<Guid> references)
    {
        if (condition is null or { Type: JTokenType.Null })
            return true;
        if (condition is not JObject value)
            return false;

        switch (value["Type"]?.ToString())
        {
            case "True":
                return true;
            case "And":
            case "Or":
                return value["Conditions"] is JArray { Count: > 0 } conditions
                       && conditions.All(item => item is JObject && Collect(item, references));
            // Penumbra ignores or fails on conditions that are always false, and on the opposite of a combination.
            case "Not":
                return value["Condition"] is JObject inner && inner["Type"]?.ToString() == "Setting" && Collect(inner, references);
            case "Setting" when GetId(value, "Setting") is { } id:
                references.Add(id);
                return true;
            default:
                return false;
        }
    }
}
