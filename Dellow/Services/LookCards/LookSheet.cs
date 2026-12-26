namespace Dellow.Services.LookCards;

/// <summary> A picture with the photos of several looks next to each other. </summary>
/// <param name="Title"> The line above all of them, or empty. </param>
public sealed record LookSheet(string Title, IReadOnlyList<LookSheetPhoto> Photos, LookCardStyle Style)
{
    public const int MaximumPhotos = 40;

    // Wide enough for a chat, but not a strip.
    private const float BestShape = 1.4f;
    private const float EmptyPlaceCost = 0.8f;
    private const int MaximumColumns = 10;

    /// <summary> How many photos fit best beside each other. </summary>
    /// <param name="photoShape"> The width of a photo with its name, compared to the height. </param>
    public static int GetColumns(int count, float photoShape)
        => Enumerable.Range(1, Math.Clamp(count, 1, MaximumColumns)).MinBy(columns =>
        {
            var rows = (count + columns - 1) / columns;
            var shape = columns * photoShape / rows;
            return MathF.Abs(MathF.Log(shape / BestShape)) + EmptyPlaceCost * (rows * columns - count) / columns;
        });
}

/// <param name="Name"> Below the photo, or empty. </param>
/// <param name="PhotoFile"> Null without a photo. </param>
public sealed record LookSheetPhoto(string Name, string? PhotoFile);
