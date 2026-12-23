namespace Dellow.Services;

/// <summary>
/// Takes over settings and files that were written before the plugin was renamed. The old name must stay here,
/// because that is what the files on disk are called.
/// </summary>
public static class LegacyData
{
    private const string OldName = "Snappy";
    private const string OldAutomaticBackupPrefix = OldName + " Auto Backup ";

    /// <summary>
    /// Copies the old settings on the first start and returns whether it did. The originals are left alone.
    /// </summary>
    /// <param name="settingsFile"> Where the current settings are stored, inside the plugin's own folder. </param>
    /// <param name="dalamudSettingsFile"> The older location next to that folder, which is converted afterwards. </param>
    public static bool ImportSettings(string settingsFile, string dalamudSettingsFile)
    {
        if (File.Exists(settingsFile) || File.Exists(dalamudSettingsFile))
            return false;

        var root = Path.GetDirectoryName(dalamudSettingsFile)!;
        var oldSettingsFile = Path.Combine(root, OldName, Path.GetFileName(settingsFile));
        var oldDalamudSettingsFile = Path.Combine(root, OldName + ".json");
        if (File.Exists(oldSettingsFile))
            File.Copy(oldSettingsFile, settingsFile);
        else if (File.Exists(oldDalamudSettingsFile))
            File.Copy(oldDalamudSettingsFile, dalamudSettingsFile);
        else
            return false;

        return true;
    }

    /// <summary> Renames the recycle bin and the default backup folder, unless the new ones already exist. </summary>
    public static void RenameFolders(string workingDirectory, params string[] newNames)
    {
        foreach (var newName in newNames)
        {
            var oldPath = Path.Combine(workingDirectory,
                newName.Replace("dellow", OldName.ToLowerInvariant(), StringComparison.Ordinal));
            var newPath = Path.Combine(workingDirectory, newName);
            if (Directory.Exists(oldPath) && !Directory.Exists(newPath))
                Directory.Move(oldPath, newPath);
        }
    }

    /// <summary> Renames automatic backups, so that they still count towards the number of copies to keep. </summary>
    public static void RenameAutomaticBackups(string backupDirectory, string newPrefix)
    {
        if (!Directory.Exists(backupDirectory))
            return;

        foreach (var oldPath in Directory.GetFiles(backupDirectory, OldAutomaticBackupPrefix + "*.zip"))
        {
            var newPath = Path.Combine(backupDirectory,
                newPrefix + Path.GetFileName(oldPath)[OldAutomaticBackupPrefix.Length..]);
            if (!File.Exists(newPath))
                File.Move(oldPath, newPath);
        }
    }
}
