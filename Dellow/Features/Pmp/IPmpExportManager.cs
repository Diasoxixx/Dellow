namespace Dellow.Features.Pmp;

public interface IPmpExportManager
{
    bool IsExporting { get; }
    Task SnapshotToPMPAsync(string snapshotPath, string? outputPath = null, string? fileMapId = null,
        string? glamourer = null, Action<float>? progress = null);
    Task SnapshotToPMPAsync(string snapshotPath, string? outputPath, string? fileMapId,
        IReadOnlyDictionary<string, string>? fileMapOverride,
        IReadOnlyDictionary<string, string>? fileSwapOverride, string? manipulationOverride,
        bool useReadableArchivePaths = false, string? glamourer = null, Action<float>? progress = null, string? note = null);
}
