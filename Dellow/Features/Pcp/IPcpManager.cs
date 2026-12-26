namespace Dellow.Features.Pcp;

public interface IPcpManager
{
    /// <returns> The folder of the new look, or null if there is none. </returns>
    string? ImportPcp(string filePath, Action<float>? progress = null);

    Task ExportPcp(
        string snapshotPath,
        string outputPath,
        GlamourerHistoryEntry? selectedGlamourer,
        CustomizeHistoryEntry? selectedCustomize,
        string? playerNameOverride,
        int? homeWorldIdOverride,
        Action<float>? progress = null
    );

    /// <summary> Exports the newest version, but leaves it to the caller to tell the user about it. </summary>
    /// <returns> Which files are missing, or null if everything is there. </returns>
    Task<string?> WritePcpAsync(string snapshotPath, string outputPath, Action<float>? progress = null);
}
