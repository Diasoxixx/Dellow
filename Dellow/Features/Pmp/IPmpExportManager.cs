namespace Dellow.Features.Pmp;

public interface IPmpExportManager
{
    bool IsExporting { get; }
    /// <param name="complete"> Is called once the file is there, and says where the mod is now. </param>
    Task SnapshotToPMPAsync(string snapshotPath, string? outputPath = null, string? fileMapId = null,
        string? glamourer = null, Action<float>? progress = null, Func<Task<string>>? complete = null);
    Task SnapshotToPMPAsync(string snapshotPath, string? outputPath, string? fileMapId,
        IReadOnlyDictionary<string, string>? fileMapOverride,
        IReadOnlyDictionary<string, string>? fileSwapOverride, string? manipulationOverride,
        bool useReadableArchivePaths = false, string? glamourer = null, Action<float>? progress = null, string? note = null,
        Func<Task<string>>? complete = null);
}
