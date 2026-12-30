namespace Dellow.Services;

/// <summary> Where an exported mod goes: into a file that the user chose, into the folder for mods, or straight into Penumbra. </summary>
public sealed class ModTarget : IDisposable
{
    public const string Extension = ".pmp";

    /// <summary> Longer names do not fit into every path, and files get something added while they are written. </summary>
    public const int MaximumNameLength = 100;

    // Windows keeps these for devices, also with something behind a dot.
    private static readonly string[] DeviceNames =
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(0, 10).SelectMany(number => new[] { $"COM{number}", $"LPT{number}" })];

    // Files that are not there yet, but that an export will write. Also the lock for them.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase);

    private readonly IIpcManager? _ipcManager;
    private readonly string? _temporaryFolder;
    private bool _isTaken;
    // Where the mod is saved if Penumbra does not take it, or empty.
    private string _otherFolder = string.Empty;
    // Nobody chose the name of the file or saw the folder just now.
    private bool _namesFolder;

    private ModTarget(string path, string? temporaryFolder = null, IIpcManager? ipcManager = null)
        => (Path, _temporaryFolder, _ipcManager) = (path, temporaryFolder, ipcManager);

    /// <summary> Where the export writes the mod. The folder may not be there yet. </summary>
    public string Path { get; }

    /// <summary> Whether the mod ends up in Penumbra, and not in a file. </summary>
    public bool IsPenumbra
        => _ipcManager != null;

    /// <summary> Makes the name of a file out of any text. </summary>
    public static string GetFileName(string name, string fallback)
    {
        name = name.Trim();
        if (name.Length > MaximumNameLength)
            name = name[..(char.IsHighSurrogate(name[MaximumNameLength - 1]) ? MaximumNameLength - 1 : MaximumNameLength)];
        name = PathSanitizer.SanitizeFileSystemName(name, fallback);
        return DeviceNames.Contains(name.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase) ? $"_{name}" : name;
    }

    public static ModTarget ToFile(string path)
        => new(path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? path : path + Extension);

    /// <summary> A new file in a folder. Asks the disk, so it is not for the main thread. </summary>
    /// <param name="name"> The name of the mod, which can be the name of a file. </param>
    public static ModTarget ToFolder(string folder, string name)
    {
        // Two exports with the same name can run at once.
        lock (Reserved)
        {
            var path = GetFreeFile(folder, name, Extension);
            Reserved.Add(path);
            return new ModTarget(path) { _namesFolder = true };
        }
    }

    /// <summary> Nobody was asked about files that are there already, so they stay. </summary>
    public static string GetFreeFile(string folder, string name, string extension)
    {
        lock (Reserved)
        {
            var path = System.IO.Path.Combine(folder, name + extension);
            for (var number = 2; System.IO.Path.Exists(path) || Reserved.Contains(path); ++number)
                path = System.IO.Path.Combine(folder, $"{name} ({number}){extension}");
            return path;
        }
    }

    /// <param name="name"> The name of the mod, which can be the name of a file. </param>
    /// <param name="otherFolder"> Where the mod is saved if Penumbra does not take it, or empty. </param>
    public static ModTarget ToPenumbra(IIpcManager ipcManager, string name, string otherFolder = "")
    {
        // Folders like this are cleaned up some days later if the game closes before that.
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Dellow-{Guid.NewGuid():N}");
        return new ModTarget(System.IO.Path.Combine(folder, name + Extension), folder, ipcManager) { _otherFolder = otherFolder };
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
        if (_isTaken)
            return $"Penumbra is adding '{name}' to your mods.";

        // It can have been closed in the meantime, and making the mod can take long.
        if (_otherFolder.Length == 0 || !Directory.Exists(_otherFolder))
            throw new InvalidOperationException("Penumbra did not take the mod. Save it as a file instead.");

        using var other = ToFolder(_otherFolder, name);
        File.Move(Path, other.Path);
        return $"Penumbra did not take the mod. {await other.CompleteAsync().ConfigureAwait(false)}";
    }

    public void Dispose()
    {
        if (_namesFolder)
            lock (Reserved)
                Reserved.Remove(Path);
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
