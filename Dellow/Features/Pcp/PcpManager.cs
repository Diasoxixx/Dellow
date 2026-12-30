using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.LookTools;
using Dellow.Services.SnapshotManager;

namespace Dellow.Features.Pcp;

public class PcpManager : IPcpManager
{
    private readonly PcpImportService _importService;
    private readonly PcpExportService _exportService;

    public PcpManager(Configuration configuration, ISnapshotFileService snapshotFileService,
        ISnapshotChangedItemService changedItemService, Action snapshotsUpdatedCallback, LookCompleter? completer = null)
    {
        _importService = new PcpImportService(configuration, snapshotFileService, snapshotsUpdatedCallback);
        _exportService = new PcpExportService(changedItemService, completer);
    }

    public string? ImportPcp(string filePath, Action<float>? progress = null)
        => _importService.ImportPcp(filePath, progress);

    public Task ExportPcp(
        string snapshotPath,
        string outputPath,
        GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize,
        string? playerNameOverride,
        int? homeWorldIdOverride,
        Action<float>? progress = null)
    {
        return _exportService.ExportPcp(snapshotPath, outputPath, selectedGlamourer, selectedCustomize,
            playerNameOverride, homeWorldIdOverride, progress);
    }

    public Task<string?> WritePcpAsync(string snapshotPath, string outputPath, Action<float>? progress = null)
        => _exportService.WritePcpAsync(snapshotPath, outputPath, null, null, null, null, progress);
}
