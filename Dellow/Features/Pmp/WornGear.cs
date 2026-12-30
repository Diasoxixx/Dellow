using Penumbra.GameData.Enums;

namespace Dellow.Features.Pmp;

/// <summary> Everything that a look wears, also where that is only bare skin. </summary>
/// <param name="Items"> The models of all slots that are known. Empty slots have the model zero. </param>
/// <param name="Unknown"> The slots with something in them that nobody can name, such as an item of a newer version of the game. </param>
public sealed record WornGear(IReadOnlyDictionary<EquipSlot, WornItem> Items, IReadOnlySet<EquipSlot> Unknown);
