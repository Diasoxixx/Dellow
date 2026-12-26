using Dellow.Services.OutfitLab;

namespace Dellow.Services.LookTools;

/// <param name="Look"> The new look, or null if nothing changed. </param>
/// <param name="Description"> The name for the new version. </param>
/// <param name="Problems"> What could not be changed, and why. Empty if there was nothing to do. </param>
internal sealed record ChangedLook(OutfitLabLook? Look, string Description, IReadOnlyList<string> Problems)
{
    public static readonly ChangedLook Unchanged = new(null, string.Empty, []);
}
