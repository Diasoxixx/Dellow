using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

/// <summary> A short text that someone wrote about a look. It is in the folder of the look, so it goes along with copies and backups. </summary>
public static class LookNotes
{
    public const int MaximumLength = 200;

    /// <summary> Empty if there is none, or if it cannot be read. </summary>
    public static string Read(string snapshotPath)
    {
        try
        {
            return ReadOrThrow(snapshotPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PluginLog.Warning($"The note of '{snapshotPath}' could not be read: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary> For a note that is written again afterwards. What was in it would be lost if it only seemed to be empty. </summary>
    public static string ReadOrThrow(string snapshotPath)
    {
        var file = SnapshotPaths.From(snapshotPath).NoteFile;
        return File.Exists(file) ? Clean(File.ReadAllText(file)) : string.Empty;
    }

    /// <param name="note"> An empty text removes the note. </param>
    public static void Write(string snapshotPath, string note)
    {
        var file = SnapshotPaths.From(snapshotPath).NoteFile;
        note = Clean(note);
        if (note.Length == 0)
        {
            File.Delete(file);
            return;
        }

        var temporaryPath = AtomicFileUtil.CreateTemporaryOutputPath(file);
        try
        {
            File.WriteAllText(temporaryPath, note);
            AtomicFileUtil.Complete(temporaryPath, file);
        }
        finally
        {
            AtomicFileUtil.TryDelete(temporaryPath);
        }
    }

    /// <summary> One line, also if someone changed the file by hand. </summary>
    private static string Clean(string note)
    {
        var line = string.Join(' ', note.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaximumLength ? line : line[..MaximumLength];
    }
}
