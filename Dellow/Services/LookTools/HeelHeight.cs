using Dellow.Services.ModelViewer;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace Dellow.Services.LookTools;

/// <param name="ModelPath"> The model that the feet stand on. </param>
/// <param name="Measured"> How far its sole is below the floor, in meters. Below zero, it is above the floor. </param>
/// <param name="Saved"> What the model says already, or null if it says nothing that can be read. </param>
public sealed record HeelInfo(string ModelPath, float Measured, float? Saved);

/// <summary>
/// Models can have the height of their heels in the name of an attribute, which the plugin Simple Heels lifts the character by.
/// The game itself lets high heels sink into the floor.
/// </summary>
public static class HeelHeight
{
    // Simple Heels also knows another way to write it, with letters instead of numbers.
    private const string Prefix = "heels_offset";
    private const char Separator = '=';
    // Every attribute has a bit, and there are no more than this.
    private const int MaximumAttributeCount = 32;

    /// <summary> Finds what the character stands on and measures it. </summary>
    /// <param name="reader"> Nothing else may use it at the same time. </param>
    /// <returns> Null if the character wears nothing that has soles. </returns>
    public static HeelInfo? Measure(SnapshotModelReader reader)
    {
        var model = reader.ReadCharacter(reader.Parts.Where(part => part is ViewerPart.Body or ViewerPart.Legs or ViewerPart.Feet).ToHashSet());
        // Boots can be a part of trousers or of a whole suit. The feet are the last one in the list.
        foreach (var piece in reader.WornClothes.Reverse())
        {
            if (piece.Slot is not (EquipSlot.Feet or EquipSlot.Legs or EquipSlot.Body))
                continue;

            var points = model.Meshes.Where(mesh => mesh.ModelPath == piece.ModelPath)
                .SelectMany(mesh => mesh.Indices, (mesh, index) => mesh.Vertices[index].Position.Y).ToArray();
            if (points.Length == 0)
                continue;

            return new HeelInfo(piece.ModelPath, -points.Min(), Read(reader.ReadOriginalModel(piece.ModelPath).Model));
        }

        return null;
    }

    public static float? Read(MdlFile model)
        => model.Attributes.Where(name => name.StartsWith(Prefix + Separator, StringComparison.Ordinal))
            .Select(name => float.TryParse(name.AsSpan(Prefix.Length + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : (float?)null)
            .FirstOrDefault(value => value != null);

    /// <returns> False if the model has no room for it. </returns>
    public static bool TryWrite(MdlFile model, float height)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Separator}{height:0.####}");
        // The parts of a model refer to attributes by their place in the list, so nothing may be removed from it.
        var isWritten = false;
        for (var i = 0; i < model.Attributes.Length; ++i)
            if (model.Attributes[i].StartsWith(Prefix, StringComparison.Ordinal))
            {
                model.Attributes[i] = name;
                isWritten = true;
            }

        if (isWritten)
            return true;
        if (model.Attributes.Length >= MaximumAttributeCount)
            return false;

        model.Attributes = [.. model.Attributes, name];
        return true;
    }
}
