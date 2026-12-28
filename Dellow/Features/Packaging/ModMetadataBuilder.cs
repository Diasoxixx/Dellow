namespace Dellow.Features.Packaging;

public static class ModMetadataBuilder
{
    /// <summary> The author of all files that were exported before 0.54.3.0. </summary>
    private const string OldExportAuthor = "Dellow Export";
    private const string DescriptionStart = "Exported from Dellow on ";

    public static ModMetadata BuildSnapshotMetadata(string snapshotName)
    {
        return new ModMetadata
        {
            Name = snapshotName,
            Author = RandomAuthor.Create(),
            Description = $"{DescriptionStart}{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
        };
    }

    /// <summary> Whether a mod is an export of Dellow, whose author is not the one who made what is in it. </summary>
    public static bool IsExport(string? author, string? description)
        => author == OldExportAuthor || description?.StartsWith(DescriptionStart, StringComparison.Ordinal) == true;
}

