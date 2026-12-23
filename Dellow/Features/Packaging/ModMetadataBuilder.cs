namespace Dellow.Features.Packaging;

public static class ModMetadataBuilder
{
    public static ModMetadata BuildSnapshotMetadata(string snapshotName)
    {
        return new ModMetadata
        {
            Name = snapshotName,
            Author = "Dellow Export",
            Description = $"Exported from Dellow on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
        };
    }
}

