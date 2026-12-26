namespace Dellow.Features.Mcdf;

public interface IMcdfManager
{
    void ImportMcdf(string filePath, Action<float>? progress = null);
    Task ExportMcdf(string snapshotPath, string outputPath, GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize, Action<float>? progress = null);

    /// <summary> Like the export, but leaves it to the caller to tell the user about it. </summary>
    /// <returns> Which files are missing, or null if everything is there. </returns>
    Task<string?> WriteMcdfAsync(string snapshotPath, string outputPath, GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize, Action<float>? progress = null);
}
