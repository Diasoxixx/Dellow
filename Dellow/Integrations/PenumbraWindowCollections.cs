using System.Reflection;

namespace Dellow.Integrations;

/// <summary> Gives the characters in windows of the game a temporary collection of their own. </summary>
/// <remarks>
/// The interface of Penumbra refuses these characters, because it names every assignment after its character and they have
/// no name. The rest of Penumbra looks them up like any other one, so only the name has to be given.
/// </remarks>
internal static class PenumbraWindowCollections
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // Where the game keeps the characters that are only in windows (ScreenActor of Penumbra).
    private const int First = 440;
    private const int Last = 447;

    public static bool IsWindowCharacter(int objectIndex)
        => objectIndex is >= First and <= Last;

    /// <summary> Deleting the collection removes the assignment as well. </summary>
    /// <param name="temporaryCollections"> The TempCollectionManager of Penumbra. </param>
    /// <param name="collection"> A temporary ModCollection of Penumbra. </param>
    /// <exception cref="MissingMemberException"> This version of Penumbra is not known. </exception>
    public static bool Assign(object temporaryCollections, object collection, int objectIndex)
    {
        if (!IsWindowCharacter(objectIndex))
            return false;

        var assignments = GetField(temporaryCollections, "Collections");
        var actors = GetField(temporaryCollections, "_actors");
        var createIdentifier = FindMethod(actors, "CreateSpecial", 1);
        var place = Enum.ToObject(createIdentifier.GetParameters()[0].ParameterType, objectIndex);
        var identifier = createIdentifier.Invoke(actors, [place])!;
        var identifiers = Array.CreateInstance(identifier.GetType(), 1);
        identifiers.SetValue(identifier, 0);

        var name = $"Dellow 3D viewer {objectIndex}";
        var delete = assignments.GetType().GetMethod("Delete", Any, [typeof(string)])
                     ?? throw new MissingMethodException(assignments.GetType().FullName, "Delete");
        // One can be left if Dellow was closed the hard way.
        delete.Invoke(assignments, [name]);
        return FindMethod(assignments, "Add", 3).Invoke(assignments, [name, identifiers, collection]) is true;
    }

    private static object GetField(object holder, string name)
        => holder.GetType().GetField(name, Any)?.GetValue(holder)
           ?? throw new MissingFieldException(holder.GetType().FullName, name);

    private static MethodInfo FindMethod(object holder, string name, int parameters)
        => holder.GetType().GetMethods(Any).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == parameters)
           ?? throw new MissingMethodException(holder.GetType().FullName, name);
}
