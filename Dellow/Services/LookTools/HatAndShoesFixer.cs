using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.Services.LookTools;

/// <summary> Keeps the hair of a saved look under its hat and writes the height into its shoes, without showing it. </summary>
internal static class HatAndShoesFixer
{
    // Nobody can see a smaller difference. In meters.
    private const float SmallestHeight = 0.002f;

    public static async Task<ChangedLook> CreateAsync(GameRaceData game, ISnapshotChangedItemService changedItemService, string snapshotPath,
        bool fitsHair, bool setsHeels)
    {
        var reader = await SnapshotModelReader.OpenAsync(game, changedItemService, snapshotPath).ConfigureAwait(false);
        var parts = new List<string>();
        var problems = new List<string>();
        var look = new OutfitLabLook(reader.Files.Look, new NewFiles(), []);
        if (setsHeels && FindHeight(reader) is { } height)
            await ChangeAsync(LookAdjustments.None with { HeelHeight = height }, "height of the shoes").ConfigureAwait(false);
        if (fitsHair)
            await ChangeAsync(LookAdjustments.None with { FitsHair = true }, "hair under the hat").ConfigureAwait(false);
        if (parts.Count == 0)
            return ChangedLook.Unchanged with { Problems = problems };

        var text = string.Join(", ", parts);
        return new ChangedLook(look, char.ToUpperInvariant(text[0]) + text[1..], problems);

        async Task ChangeAsync(LookAdjustments adjustments, string name)
        {
            var result = await LookAdjuster.ApplyAsync(look, adjustments, source
                => SnapshotModelReader.OpenAsync(game, changedItemService, source, reader.Looks, reader.ShownLook)).ConfigureAwait(false);
            if (result.HeelNote != null)
                problems.Add(result.HeelNote);
            // A look without a hat, or with hair that fits already, comes back as it was.
            if (ReferenceEquals(result.Look, look))
                return;

            look = result.Look;
            parts.Add(name);
        }
    }

    /// <summary> The height that the shoes should have, or null if they say it already or do not need one. </summary>
    private static float? FindHeight(SnapshotModelReader reader)
    {
        if (HeelHeight.Measure(reader) is not { } info)
            return null;

        // The soles of flat shoes are a bit higher than the floor in a model, but not while the character stands on it.
        var height = Math.Max(0f, info.Measured);
        return MathF.Abs(height - (info.Saved ?? 0f)) < SmallestHeight ? null : height;
    }
}
