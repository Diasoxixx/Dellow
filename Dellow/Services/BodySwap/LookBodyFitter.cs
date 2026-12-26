using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.Bodies;
using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.Services.BodySwap;

/// <param name="Look"> The reshaped look, or null if nothing changed. </param>
/// <param name="Description"> The name for the new version. </param>
/// <param name="Problems"> What could not be changed, and why. Empty if there was nothing to do. </param>
internal sealed record FittedLook(OutfitLabLook? Look, string Description, IReadOnlyList<string> Problems);

/// <summary> Reshapes the gear of a saved look for the body of somebody else, without showing it. </summary>
internal static class LookBodyFitter
{
    /// <param name="shapes"> All bodies that are known, including installed ones. </param>
    public static async Task<FittedLook> CreateAsync(GameRaceData game, ISnapshotChangedItemService changedItemService, string snapshotPath,
        LookBody wearer, IReadOnlyList<KnownBody> shapes)
    {
        var reader = await SnapshotModelReader.OpenAsync(game, changedItemService, snapshotPath).ConfigureAwait(false);
        var body = reader.ReadBody(new BodyRecognizer(shapes));
        if (BodyChoices.FitsAlready(body, wearer))
            return new FittedLook(null, string.Empty, []);
        if (BodyChoices.GetFitProblem(body, wearer) is { } problem)
            return new FittedLook(null, string.Empty, [problem]);

        var targets = BodyChoices.Create(body, shapes).GetTargetsFor(wearer);
        if (targets.Count == 0)
            return new FittedLook(null, string.Empty, ["Dellow cannot reshape its gear for this body."]);

        var result = BodySwapper.Apply(new OutfitLabLook(reader.Files.Look, new NewFiles(), []), reader, targets, shapes);
        return result.ChangedPieces.Count == 0
            ? new FittedLook(null, string.Empty, result.Problems.Count > 0 ? result.Problems : ["No gear had to be reshaped."])
            : new FittedLook(result.Look, Describe(targets), result.Problems);
    }

    /// <summary> The bodies in a few words, for the name of a version. </summary>
    public static string Describe(IEnumerable<BodyTarget> targets)
        => string.Join(", ", targets.GroupBy(target => target.Name).Select(group =>
        {
            var sizes = string.Join(", ", group.Select(target => target.Size).Where(size => size.Length > 0).Distinct());
            return sizes.Length > 0 ? $"Gear for {group.Key} ({sizes})" : $"Gear for {group.Key}";
        }));
}
