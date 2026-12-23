namespace Dellow.Features.Pcp;

public interface IPcpManager
{
    void ImportPcp(string filePath, Action<float>? progress = null);

    Task ExportPcp(
        string snapshotPath,
        string outputPath,
        GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize,
        string? playerNameOverride,
        int? homeWorldIdOverride,
        Action<float>? progress = null
    );
}
