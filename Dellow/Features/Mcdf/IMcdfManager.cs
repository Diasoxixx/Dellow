namespace Dellow.Features.Mcdf;

public interface IMcdfManager
{
    void ImportMcdf(string filePath, Action<float>? progress = null);
    Task ExportMcdf(string snapshotPath, string outputPath, GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize, Action<float>? progress = null);
}
