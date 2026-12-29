namespace Dellow.Services;

/// <summary> Where an exported mod goes: into a file that the user chose, into the folder for mods, or straight into Penumbra. </summary>
public sealed class ModTarget : IDisposable
{
    public const string Extension = ".pmp";

    private readonly IIpcManager? _ipcManager;
    private readonly string? _temporaryFolder;
    private bool _isTaken;
    // Nobody chose the name of the file or saw the folder just now.
    private bool _namesFolder;

    private ModTarget(string path, string? temporaryFolder = null, IIpcManager? ipcManager = null)
        => (Path, _temporaryFolder, _ipcManager) = (path, temporaryFolder, ipcManager);

    /// <summary> Where the export writes the mod. The folder may not be there yet. </summary>
    public string Path { get; }

    /// <summary> Whether the mod ends up in Penumbra, and not in a file. </summary>
    public bool IsPenumbra
        => _ipcManager != null;

    public static ModTarget ToFile(string path)
        => new(path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? path : path + Extension);

    /// <summary> A new file in a folder. Asks the disk, so it is not for the main thread. </summary>
    /// <param name="name"> The name of the mod, which can be the name of a file. </param>
    public static ModTarget ToFolder(string folder, string name)
        => new(GetFreeFile(folder, name, Extension)) { _namesFolder = true };

    /// <summary> Nobody was asked about files that are there already, so they stay. </summary>
    public static string GetFreeFile(string folder, string name, string extension)
    {
        var path = System.IO.Path.Combine(folder, name + extension);
        for (var number = 2; System.IO.Path.Exists(path); ++number)
            path = System.IO.Path.Combine(folder, $"{name} ({number}){extension}");
        return path;
    }

    /// <param name="name"> The name of the mod, which can be the name of a file. </param>
    public static ModTarget ToPenumbra(IIpcManager ipcManager, string name)
    {
        // Folders like this are cleaned up some days later if the game closes before that.
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        return new ModTarget(System.IO.Path.Combine(folder, name + Extension), folder, ipcManager);
    }

    /// <summary> Is called once the file is written. </summary>
    /// <returns> What to tell the user. </returns>
    public async Task<string> CompleteAsync()
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(Path);
        if (_ipcManager is not { } ipcManager)
            return _namesFolder
                ? $"Saved '{System.IO.Path.GetFileName(Path)}' in {System.IO.Path.GetDirectoryName(Path)}."
                : $"Saved '{System.IO.Path.GetFileName(Path)}'.";

        // Penumbra only notes it down here, and reads the file later.
        _isTaken = await Svc.Framework.RunOnFrameworkThread(() => ipcManager.PenumbraInstallMod(Path, name, DeleteTemporaryFolder)).ConfigureAwait(false);
        return _isTaken
            ? $"Penumbra is adding '{name}' to your mods."
            : throw new InvalidOperationException("Penumbra did not take the mod. Save it as a file instead, with 'Straight into Penumbra' turned off.");
    }

    public void Dispose()
    {
        if (!_isTaken)
            DeleteTemporaryFolder();
    }

    private void DeleteTemporaryFolder()
    {
        try
        {
            if (_temporaryFolder != null && Directory.Exists(_temporaryFolder))
                Directory.Delete(_temporaryFolder, true);
        }
        catch (Exception ex)
        {
            PluginLog.Debug($"The temporary copy of a mod could not be deleted yet: {ex.Message}");
        }
    }
}
