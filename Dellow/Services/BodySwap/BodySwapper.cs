using System.Threading;
using Dellow.Services.Bodies;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Penumbra.GameData.Enums;

namespace Dellow.Services.BodySwap;

/// <param name="Look"> The changed look, or the same one if nothing could be changed. </param>
/// <param name="ChangedPieces"> The names of the pieces that were reshaped. </param>
/// <param name="Problems"> Full sentences for the user about what could not be changed, and why. </param>
internal sealed record BodySwapResult(OutfitLabLook Look, IReadOnlyList<string> ChangedPieces, IReadOnlyList<string> Problems);

/// <summary> Reshapes gear that was made for one body mod, or one size of it, for another one. </summary>
internal static class BodySwapper
{
    /// <summary> The bodies that a part can get: same part, race and layout of the skin texture as it has now. </summary>
    /// <returns> Nothing if the body there is not known. </returns>
    public static IReadOnlyList<KnownBody> GetChoices(LookBody body, EquipSlot slot, IReadOnlyList<KnownBody> shapes)
    {
        if (body.FindPart(slot) is not { IsKnown: true } part)
            return [];

        var current = part.Shapes[0];
        return shapes.Where(shape => shape.Slot == slot && shape.Race == current.Race && shape.Kind == current.Kind).ToArray();
    }

    /// <param name="reader"> A reader for this look. Nothing else may use it at the same time. </param>
    /// <param name="shapes"> All bodies that are known, including installed ones. </param>
    public static BodySwapResult Apply(OutfitLabLook look, SnapshotModelReader reader, IReadOnlyList<BodyTarget> targets,
        IReadOnlyList<KnownBody> shapes, CancellationToken cancellation = default)
        => new(look, [], ["Reshaping is not there yet."]);
}
