namespace Dellow.Services.ModelViewer;

/// <summary>
/// A small file that is only there while something runs that could take the game down. If it is still there at the next start,
/// the game went down in the meantime. Much quicker than saving all settings for that.
/// </summary>
internal sealed class CrashNote(string path) : IDisposable
{
    private FileStream? _file;

    /// <summary> The file is on the disk afterwards. </summary>
    public void Write()
    {
        try
        {
            // Stays open, so that a second game can tell that this one still runs.
            _file ??= new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Verbose($"The note '{path}' could not be written: {ex.Message}");
        }
    }

    public void Remove()
    {
        if (_file == null)
            return;

        _file.Dispose();
        _file = null;
        TryDelete();
    }

    /// <summary> Whether the file was left behind. It is gone afterwards. </summary>
    public bool TakeLeftover()
        => _file == null && File.Exists(path) && TryDelete();

    public void Dispose()
        => Remove();

    private bool TryDelete()
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Verbose($"The note '{path}' could not be deleted: {ex.Message}");
            return false;
        }
    }
}
