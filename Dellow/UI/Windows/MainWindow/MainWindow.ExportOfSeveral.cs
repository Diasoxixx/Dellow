namespace Dellow.UI.Windows;

/// <summary> Saves all looks that are chosen in the album as files. </summary>
public partial class MainWindow
{
    private const string ExportChosenPopupId = "ExportChosenLooks";
    private const int MaximumListedExportProblems = 6;

    private bool _isExportingLooks;

    private void DrawExportChosenPopup(Snapshot[] looks)
    {
        using var popup = ImRaii.Popup(ExportChosenPopupId);
        if (!popup)
            return;

        if (ImGui.Selectable("One backup of all looks (.zip)"))
            _dellow.ConfigWindow.AskWhereToBackUp(looks.Select(look => look.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));
        Im.Tooltip.OnHover("With all versions and pictures, for example to move them to another computer with Dellow.");
        if (ImGui.Selectable("A character file for each look (.mcdf)"))
            AskWhereToExport(looks, ".mcdf", (path, file, progress) => _mcdfManager.WriteMcdfAsync(path, file, null, null, progress));
        Im.Tooltip.OnHover("The newest version of each look, for example for Brio or a sync plugin.");
        if (ImGui.Selectable("A Penumbra character pack for each look (.pcp)"))
            AskWhereToExport(looks, ".pcp", _pcpManager.WritePcpAsync);
        Im.Tooltip.OnHover("The newest version of each look, to import in Penumbra.");
    }

    private void AskWhereToExport(Snapshot[] looks, string extension, Func<string, string, Action<float>, Task<string?>> write)
        => _dellow.FileDialogManager.OpenFolderDialog($"Where do you want to save the {looks.Length} files?", (isChosen, folder) =>
        {
            if (isChosen && !string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                ExportLooks(looks, folder, extension, write);
        });

    private void ExportLooks(Snapshot[] looks, string folder, string extension, Func<string, string, Action<float>, Task<string?>> write)
    {
        if (_isExportingLooks)
            return;

        _isExportingLooks = true;
        _dellow.ExecuteTrackedTask($"Exporting {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var count = 0;
            foreach (var (index, look) in looks.Index())
                try
                {
                    var missingFiles = await write(look.FullName, GetFreeFile(folder, look.Name, extension),
                        progress => task.Report((index + progress) / looks.Length)).ConfigureAwait(false);
                    ++count;
                    if (missingFiles != null)
                        problems.Add($"{look.Name}: {missingFiles}");
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"Could not export '{look.FullName}': {ex}");
                    problems.Add($"{look.Name}: {ex.Message}");
                }

            _dellow.QueueAction(() => _isExportingLooks = false);
            var text = $"Saved {count} of {looks.Length} looks in {folder}.";
            if (problems.Count == 0)
                Notify.Success(text);
            else
                Notify.Warning($"{text}\n{string.Join('\n', problems.Take(MaximumListedExportProblems))}"
                               + (problems.Count > MaximumListedExportProblems ? $"\nand {problems.Count - MaximumListedExportProblems} more" : string.Empty));
        });
    }

    /// <summary> Nobody was asked about files that are there already, so they stay. </summary>
    private static string GetFreeFile(string folder, string name, string extension)
    {
        var path = Path.Combine(folder, name + extension);
        for (var number = 2; File.Exists(path); ++number)
            path = Path.Combine(folder, $"{name} ({number}){extension}");
        return path;
    }
}
