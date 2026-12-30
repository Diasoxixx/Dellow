using Newtonsoft.Json.Linq;

namespace Dellow.Features.Pmp;

/// <summary> Makes mods for Penumbra. An export waits until the one before it is done. </summary>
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

    /// <summary> Makes a mod of everything in the newest version of a look, without any messages. </summary>
    /// <returns> What is missing in it, or null. </returns>
    Task<string?> WritePmpAsync(string snapshotPath, string outputPath, Action<float>? progress = null);

    /// <summary>
    /// Makes a mod of only these files and changes, without any messages. It gets no options of installed mods or of other looks,
    /// for example because these are for another race.
    /// </summary>
    /// <param name="groups"> Options that it has to have, in the format of Penumbra, but with full paths to their files. </param>
    Task<PmpExportPlan> WritePartsAsync(string snapshotPath, string outputPath, IReadOnlyDictionary<string, string> files,
        IReadOnlyDictionary<string, string> swaps, string manipulations, string? glamourer, Action<float>? progress = null,
        IReadOnlyList<JObject>? groups = null);
}
