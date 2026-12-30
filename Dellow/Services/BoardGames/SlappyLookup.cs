using System.Collections.Concurrent;
using System.Reflection;

namespace Dellow.Services.BoardGames;

/// <summary>
/// Finds things in the plugin Slappy and Grabby by their names. That plugin changes often, so this also finds what was moved to
/// another part, written a bit differently, or made larger. Nothing about its types is kept, because it could not be unloaded then.
/// </summary>
public static class SlappyLookup
{
    internal const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    internal const BindingFlags AllMembers = Members | BindingFlags.Static;

    /// <summary> How far away from where it used to be something is searched, and how many parts are looked at. </summary>
    private const int MaximumDepth = 4;
    private const int MaximumParts = 2_000;
    private const long RetryMs = 10_000;

    /// <summary> The ways to things that were moved, as names. Null if there is none. </summary>
    private static readonly ConcurrentDictionary<string, (string[]? Way, long Found)> Ways = [];

    internal static T Get<T>(object owner, string name)
        => TryConvert<T>(Find(owner, name), out var value) ? value : throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");

    internal static object? Find(object owner, string name)
        => TryFind(owner, name, out var value) ? value : throw new InvalidDataException($"{owner.GetType().Name} has no {name}.");

    /// <summary> For what is not needed. </summary>
    internal static T GetOr<T>(object owner, string name, T other)
        => TryFind(owner, name, out var value) && TryConvert<T>(value, out var found) ? found : other;

    internal static bool TryFind(object owner, string name, out object? value)
    {
        value = null;
        if (FindMember(owner.GetType(), name) is not { } member)
            return false;

        value = Read(owner, member);
        return true;
    }

    /// <summary> Changes a value of the plugin. In newer versions many of them are properties. </summary>
    /// <exception cref="InvalidDataException"> There is none with this name and kind. </exception>
    internal static void Set(object owner, string name, object value)
    {
        var member = FindMember(owner.GetType(), name);
        if (member is FieldInfo field && field.FieldType == value.GetType())
            field.SetValue(owner, value);
        else if (member is PropertyInfo { CanWrite: true } property && property.PropertyType == value.GetType())
            property.SetValue(owner, value);
        else
            throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");
    }

    /// <summary> Part of the plugin that belongs to a game. The name of the key tells it even if it is called something else now. </summary>
    /// <param name="key"> Something that only this part has. </param>
    /// <exception cref="InvalidDataException"> There is none. </exception>
    internal static SlappyPart FindTables(object plugin, string name, string key)
    {
        if (TryFind(plugin, "games", out var games) && games != null)
        {
            if (TryFind(games, name, out var tables) && tables != null && FindExact(tables.GetType(), key) != null)
                return new SlappyPart(tables, tables);
            if (FindElsewhere(games, key, HasMember(key)) is { } moved)
                return new SlappyPart(moved, moved);
        }

        return FindElsewhere(plugin, key, HasMember(key)) is { } found
            ? new SlappyPart(found, found)
            : throw new InvalidDataException($"The plugin has no {name}.");
    }

    internal static Func<Type, bool> HasMember(string name)
        => type => FindExact(type, name) != null;

    /// <summary> Searches the parts of the plugin around this one, the nearest first. Never looks into lists, or at anything that has to be worked out. </summary>
    /// <returns> Null if there is none, or if it is not clear which one is meant. </returns>
    internal static object? FindElsewhere(object start, string name, Func<Type, bool> isWanted)
    {
        var type = start.GetType();
        // Another version may have it somewhere else.
        var key = $"{type.Module.ModuleVersionId}|{type.FullName}|{name}";
        if (Ways.TryGetValue(key, out var known))
        {
            if (known.Way != null && Follow(start, known.Way) is { } there && isWanted(there.GetType()))
                return there;
            if (known.Way == null && Environment.TickCount64 - known.Found < RetryMs)
                return null;
        }

        var (found, way) = Search(start, isWanted);
        Ways[key] = (way, Environment.TickCount64);
        return found;
    }

    private static (object? Found, string[]? Way) Search(object start, Func<Type, bool> isWanted)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { start };
        var level = new List<(object Part, string[] Way)> { (start, []) };
        for (var depth = 0; depth < MaximumDepth && level.Count > 0; depth++)
        {
            var next = new List<(object Part, string[] Way)>();
            foreach (var (part, way) in level)
            {
                foreach (var field in FieldsOf(part.GetType()))
                {
                    if (!IsPart(field.FieldType, start.GetType().Assembly) || field.GetValue(part) is not { } value
                        || value.GetType().Assembly != start.GetType().Assembly || !seen.Add(value))
                        continue;

                    next.Add((value, [.. way, field.Name]));
                    if (seen.Count > MaximumParts)
                        return (null, null);
                }
            }

            var wanted = next.Where(entry => isWanted(entry.Part.GetType())).ToArray();
            if (wanted.Length > 0)
                return wanted.Length == 1 ? wanted[0] : (null, null);
            level = next;
        }

        return (null, null);
    }

    private static object? Follow(object start, string[] way)
    {
        object? part = start;
        foreach (var name in way)
        {
            if (part == null)
                return null;
            part = FieldsOf(part.GetType()).FirstOrDefault(field => field.Name == name)?.GetValue(part);
        }

        return part;
    }

    private static bool IsPart(Type type, Assembly assembly)
        => type is { IsClass: true, IsArray: false } && type.Assembly == assembly && !type.IsSubclassOf(typeof(Delegate));

    private static IEnumerable<FieldInfo> FieldsOf(Type type)
    {
        for (var current = type; current != null && current != typeof(object); current = current.BaseType)
            foreach (var field in current.GetFields(Members))
                yield return field;
    }

    /// <summary> A field or property. Takes one that is only written differently if there is exactly one. </summary>
    private static MemberInfo? FindMember(Type type, string name)
    {
        if (FindExact(type, name) is { } exact)
            return exact;

        var similar = new List<MemberInfo>();
        for (var current = type; current != null && current != typeof(object); current = current.BaseType)
            similar.AddRange(current.GetMembers(Members).Where(member => member is FieldInfo or PropertyInfo { CanRead: true }
                && Simplify(member.Name).Equals(Simplify(name), StringComparison.OrdinalIgnoreCase)));
        // A field and the property that shows it have the same value.
        return similar.Count == 1 ? similar[0]
            : similar is [_, _] && similar[0].MemberType != similar[1].MemberType ? similar.Find(member => member is FieldInfo) : null;
    }

    internal static MemberInfo? FindExact(Type type, string name)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current.GetField(name, Members) is { } field)
                return field;
            if (current.GetProperty(name, Members) is { CanRead: true } property)
                return property;
        }

        return null;
    }

    private static string Simplify(string name)
        => name.Replace("_", string.Empty);

    private static object? Read(object owner, MemberInfo member)
        => member is FieldInfo field ? field.GetValue(owner) : ((PropertyInfo)member).GetValue(owner);

    /// <summary> Whole numbers can become larger or smaller kinds, as long as the value fits. </summary>
    internal static bool TryConvert<T>(object? value, out T result)
    {
        if (value is T same)
        {
            result = same;
            return true;
        }

        result = default!;
        if (value == null || !IsWhole(typeof(T)) && typeof(T) != typeof(float) && typeof(T) != typeof(double))
            return false;

        var isNumber = value.GetType().IsEnum || IsWhole(value.GetType());
        if (!isNumber && (IsWhole(typeof(T)) || value is not (float or double)))
            return false;

        try
        {
            result = (T)Convert.ChangeType(value, typeof(T));
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool IsWhole(Type type)
        => !type.IsEnum && Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64;

    /// <exception cref="InvalidDataException"> The plugin has none with this name, or several. </exception>
    internal static Type FindType(Assembly assembly, string nameSpace, string name)
        => assembly.GetType($"{nameSpace}.{name}")
           ?? (assembly.GetTypes().Where(type => type.Name == name).ToArray() is [var only] ? only : throw new InvalidDataException($"The plugin has no {name}."));

    /// <param name="type"> Where the method is. </param>
    /// <param name="arguments"> What it will get. Null fits to everything that can be null. </param>
    /// <returns> Null if there is none that works with these. </returns>
    internal static SlappyMethod? FindMethod(Type type, string name, params Type?[] arguments)
    {
        for (var current = type; current != null && current != typeof(object); current = current.BaseType)
        {
            var methods = current.GetMethods(AllMembers).Where(method => method.Name == name && Fits(method.GetParameters(), arguments)).ToArray();
            // One that takes exactly this is better than one that takes even more.
            if (methods.OrderBy(method => method.GetParameters().Length).FirstOrDefault() is { } found)
                return new SlappyMethod(found, RestOf(found, arguments.Length));
        }

        return null;
    }

    internal static object?[] RestOf(MethodBase method, int count)
        => [.. method.GetParameters().Skip(count).Select(parameter => parameter.DefaultValue)];

    internal static bool Fits(ParameterInfo[] parameters, Type?[] arguments)
        => parameters.Length >= arguments.Length && parameters.Skip(arguments.Length).All(parameter => parameter.HasDefaultValue)
           && parameters.Zip(arguments).All(pair => pair.Second == null
               ? !pair.First.ParameterType.IsValueType || Nullable.GetUnderlyingType(pair.First.ParameterType) != null
               : ValueOf(pair.First.ParameterType).IsAssignableFrom(pair.Second));

    /// <summary> What is given with "in" is the same for the caller. </summary>
    private static Type ValueOf(Type type)
        => type.IsByRef ? type.GetElementType()! : type;

    internal static object? Call(object owner, string name, params object?[] arguments)
    {
        var type = owner as Type ?? owner.GetType();
        return (FindMethod(type, name, [.. arguments.Select(argument => argument?.GetType())])
                ?? throw new InvalidDataException($"{type.Name} has no {name} that can be used.")).Invoke(owner is Type ? null : owner, arguments);
    }

    internal static T Call<T>(object owner, string name, params object?[] arguments)
        => Call(owner, name, arguments) is var result && TryConvert<T>(result, out var value) ? value
            : result is null && default(T) is null ? default! : throw new InvalidDataException($"{name} does not give what was expected.");
}

/// <param name="Rest"> For what newer versions want to know as well, but do not need. </param>
internal readonly record struct SlappyMethod(MethodInfo Method, object?[] Rest)
{
    public object? Invoke(object? owner, params object?[] arguments)
        => Method.Invoke(Method.IsStatic ? null : owner, Rest.Length == 0 ? arguments : [.. arguments, .. Rest]);
}

/// <summary>
/// A part of the plugin. What it does not have itself is searched in the parts around it, because the author likes to split large ones.
/// </summary>
/// <param name="Tables"> Where the search starts. Has all other parts of the same game. </param>
internal readonly record struct SlappyPart(object Tables, object Itself)
{
    /// <summary> A part that has its own class in newer versions of the plugin. In older ones, the tables did it all. </summary>
    public SlappyPart Part(string name)
        => SlappyLookup.TryFind(Tables, name, out var part) && part != null ? new SlappyPart(Tables, part) : this;

    public T Get<T>(string name)
        => SlappyLookup.Get<T>(OwnerOf(name), name);

    public object? Find(string name)
        => SlappyLookup.Find(OwnerOf(name), name);

    public void Set(string name, object value)
        => SlappyLookup.Set(OwnerOf(name), name, value);

    public object? Call(string name, params object?[] arguments)
    {
        Type?[] types = [.. arguments.Select(argument => argument?.GetType())];
        var owner = Has(Itself.GetType()) ? Itself : Has(Tables.GetType()) ? Tables : SlappyLookup.FindElsewhere(Tables, name + "()", Has);
        return owner != null ? SlappyLookup.Call(owner, name, arguments) : throw new InvalidDataException($"The plugin has no {name} that can be used.");

        bool Has(Type type)
            => SlappyLookup.FindMethod(type, name, types) != null;
    }

    public T Call<T>(string name, params object?[] arguments)
        => Call(name, arguments) is var result && SlappyLookup.TryConvert<T>(result, out var value) ? value
            : result is null && default(T) is null ? default! : throw new InvalidDataException($"{name} does not give what was expected.");

    /// <summary> Itself if it is nowhere, so that what is only written differently is found as well. </summary>
    public object OwnerOf(string name)
        => SlappyLookup.FindExact(Itself.GetType(), name) != null ? Itself
            : SlappyLookup.FindExact(Tables.GetType(), name) != null ? Tables
            : SlappyLookup.FindElsewhere(Tables, name, SlappyLookup.HasMember(name)) ?? Itself;
}
