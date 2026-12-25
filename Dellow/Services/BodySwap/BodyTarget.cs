using Dellow.Services.Bodies;
using Penumbra.GameData.Enums;

namespace Dellow.Services.BodySwap;

/// <summary> The body that a part of the character shall get. Every piece of gear that shows this part is reshaped for it. </summary>
/// <param name="Slot"> The part of the body, such as the chest or the legs. A dress has both. </param>
/// <param name="Name"> The body mod, such as Rue+. </param>
/// <param name="Size"> One of its sizes, or nothing if there is only one. </param>
public sealed record BodyTarget(EquipSlot Slot, string Name, string Size)
{
    internal bool Matches(KnownBody body)
        => body.Slot == Slot && body.Name == Name && body.Size == Size;
}
