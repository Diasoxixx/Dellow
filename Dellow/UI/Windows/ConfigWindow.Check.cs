using Dalamud.Interface.Colors;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

public sealed partial class ConfigWindow
{
    // More would not help anyone, and long lists of paths make the tooltip larger than the screen.
    private const int ShownFileCount = 12;

    private LookCheckResult? _lookCheck;
    private int _repairedCount;
    private bool _isRepaired;

    private void DrawCheckSection()
    {
        Im.Text("Check My Looks"u8);
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
            Im.TextWrapped("Finds looks with missing or damaged files, and gets the same files back from other places on this computer. "
                           + "Also finds files that no look needs anymore.");
        ImGui.Spacing();

        var check = _lookCheck;
        var isBusy = _storageTask != null;
        var buttonSize = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f, 0);
        if (UiHelpers.ButtonEx("Check All Looks", isBusy
                ? "Wait until Dellow is finished with the current backup, restore or check."
                : "Reads every file of all looks. This can take some minutes with many looks. Nothing is changed.", buttonSize, isBusy))
            CheckLooks();

        ImGui.SameLine();
        var problem = check == null || check.Entries.All(entry => entry.Files.Count == 0) ? "Check your looks first. This is for looks with missing or damaged files."
            : _isRepaired ? "Dellow has already looked everywhere. Check again if you got the files back, for example by installing the mod again."
            : isBusy ? "Wait until Dellow is finished with the current backup, restore or check." : null;
        if (UiHelpers.ButtonEx("Repair", problem
                                         ?? "Looks for exactly the same files in your other looks, the recycle bin, the folders of your sync plugins, "
                                         + "your automatic backups and your installed mods, and copies them into the looks.", buttonSize, problem != null))
            RepairLooks(check!);

        if (check != null)
        {
            DrawCheckResult(check);
            DrawUnusedFiles(check);
        }
    }

    private void DrawUnusedFiles(LookCheckResult check)
    {
        if (check.Unused.Count == 0)
            return;

        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        Im.Text($"{GetSizeText(check.Unused.Sum(look => look.Size))} of files that no version needs");
        Im.Tooltip.OnHover("They are left over from versions that you deleted.\n"
            + string.Join('\n', check.Unused.OrderByDescending(look => look.Size).Take(ShownFileCount)
                .Select(look => $"{Path.GetFileName(look.SnapshotPath)}: {look.Count} file(s), {GetSizeText(look.Size)}"))
            + (check.Unused.Count > ShownFileCount ? $"\nand {check.Unused.Count - ShownFileCount} more" : string.Empty));
        ImGui.SameLine();
        if (UiHelpers.ButtonEx("Delete Them", _storageTask != null
                ? "Wait until Dellow is finished with the current backup, restore or check."
                : "Frees the disk space. Your looks and all their versions stay as they are.\nThis cannot be undone. Hold Ctrl and click.",
                default, _storageTask != null || !ImGui.GetIO().KeyCtrl))
            DeleteUnusedFiles(check);
    }

    private void DeleteUnusedFiles(LookCheckResult check)
        => RunStorageTask("Deleting unused files", "delete the unused files", task =>
        {
            var (deleted, kept) = (0, 0);
            for (var i = 0; i < check.Unused.Count; ++i)
            {
                _storageCancellation.Token.ThrowIfCancellationRequested();
                task.Report(i / (float)check.Unused.Count);
                // It may have been deleted or renamed since the check.
                if (!Directory.Exists(check.Unused[i].SnapshotPath))
                    continue;

                var result = _dellow.SnapshotFileService.DeleteUnusedFilesAsync(check.Unused[i].SnapshotPath).GetAwaiter().GetResult();
                deleted += result.DeletedFileCount;
                kept += result.KeptFileCount + result.FailedFileCount;
            }

            _dellow.QueueAction(() => _lookCheck = _lookCheck is { } current ? current with { Unused = [] } : null);
            if (kept == 0)
                Notify.Success($"Deleted {deleted} unused file(s).");
            else
                Notify.Warning($"Deleted {deleted} unused file(s). {kept} are still in use.");
        });

    private void DrawCheckResult(LookCheckResult check)
    {
        ImGui.Spacing();
        if (_repairedCount > 0)
            Im.TextWrapped($"Got {_repairedCount} file(s) back.");
        if (check.Entries.Count == 0)
        {
            Im.TextWrapped(check.LookCount == 0 ? "There are no looks to check." : $"All {check.LookCount} looks are complete ({check.FileCount} files).");
            return;
        }

        Im.TextWrapped(_isRepaired
            ? $"{check.Entries.Count} of {check.LookCount} looks still have problems. The files are nowhere else on this computer."
            : $"{check.Entries.Count} of {check.LookCount} looks have problems.");
        using var table = ImRaii.Table("DellowLookCheck", 2,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersOuter,
            new Vector2(0f, ImGui.GetTextLineHeightWithSpacing() * (Math.Min(check.Entries.Count, 6) + 0.5f)));
        if (!table)
            return;

        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Problem", ImGuiTableColumnFlags.WidthFixed);
        foreach (var entry in check.Entries)
        {
            ImGui.TableNextColumn();
            Im.Text(entry.Name);
            Im.Tooltip.OnHover(entry.Name);
            ImGui.TableNextColumn();
            Im.Text(GetProblemText(entry));
            Im.Tooltip.OnHover(GetProblemTooltip(entry));
        }
    }

    private static string GetProblemText(LookCheckEntry entry)
    {
        if (entry.Error != null)
            return "Cannot be read";

        var damaged = entry.Files.Count(file => file.IsDamaged);
        var missing = entry.Files.Count - damaged;
        var text = missing == 0 ? $"{damaged} damaged" : damaged == 0 ? $"{missing} missing" : $"{missing} missing, {damaged} damaged";
        return entry.Files.Any(file => file.IsInNewest) ? text : $"{text} (old versions)";
    }

    private static string GetProblemTooltip(LookCheckEntry entry)
    {
        if (entry.Error != null)
            return $"{entry.Error}\nDelete this look and restore it from a backup, if you have one.";

        var lines = entry.Files.Take(ShownFileCount).Select(file => $"{(file.IsDamaged ? "Damaged" : "Missing")}: {file.GamePaths[0]}");
        var text = string.Join('\n', lines);
        return entry.Files.Count <= ShownFileCount ? text : $"{text}\nand {entry.Files.Count - ShownFileCount} more";
    }

    private void CheckLooks()
    {
        var workingDirectory = _configuration.WorkingDirectory;
        RunStorageTask("Checking looks", "check the looks", task =>
        {
            var result = LookFileChecker.Check(workingDirectory, SnapshotFileService.ReadUsedFiles,
                _dellow.SnapshotFileService.BlockChanges, task.Report, _storageCancellation.Token);
            _dellow.QueueAction(() => (_lookCheck, _repairedCount, _isRepaired) = (result, 0, false));
            if (result.Entries.Count == 0)
                Notify.Success("All looks are complete.");
            else
                Notify.Warning($"{result.Entries.Count} look(s) have missing or damaged files.");
        });
    }

    private void RepairLooks(LookCheckResult check)
    {
        var sources = new LookFileSources(_configuration.WorkingDirectory, _dellow.IpcManager.PenumbraGetModDirectory(),
            GetAutomaticBackupDirectory(), _configuration.SyncFolders.ToArray());
        RunStorageTask("Repairing looks", "repair the looks", task =>
        {
            var result = LookFileChecker.Repair(check, sources, _dellow.SnapshotFileService.BlockChanges, task.Report,
                _storageCancellation.Token);
            var count = check.Entries.Sum(entry => entry.Files.Count) - result.Entries.Sum(entry => entry.Files.Count);
            _dellow.QueueAction(() => (_lookCheck, _repairedCount, _isRepaired) = (result, count, true));
            if (count > 0)
            {
                Notify.Success($"Got {count} file(s) back.");
                _dellow.InvokeSnapshotsUpdated();
            }
            else
            {
                Notify.Warning("The files are nowhere else on this computer.");
            }
        });
    }
}
