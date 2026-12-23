namespace Dellow.Features.Packaging;

public static class ModMetadataBuilder
{
    public const string ExportAuthor = "Dellow Export";

    public static ModMetadata BuildSnapshotMetadata(string snapshotName)
    {
        return new ModMetadata
        {
            Name = snapshotName,
            Author = ExportAuthor,
            Description = $"Exported from Dellow on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
        };
    }
}

