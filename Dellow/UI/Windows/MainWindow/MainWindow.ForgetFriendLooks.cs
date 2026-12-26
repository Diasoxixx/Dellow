using Dellow.Services.SyncedLooks;

namespace Dellow.UI.Windows;

public partial class MainWindow
{
    private const int MaximumMissingFriendFiles = 100;

    private static readonly int[] ForgetMinutes = [5, 10, 15, 30, 60, 120, 360, 720, 1440, 4320, 10080];

    private void DrawForgetSettings()
    {
        var configuration = _dellow.Configuration;
        DellowTheme.DrawTitle("Incomplete looks");
        var isOn = configuration.ForgetIncompleteSyncedLooks;
        if (Im.Checkbox("Forget looks when their files do not come", ref isOn))
        {
            configuration.ForgetIncompleteSyncedLooks = isOn;
            // Nothing that is incomplete already goes away right now.
            configuration.ForgetIncompleteSyncedLooksSinceUtc = DateTime.UtcNow;
            configuration.Save();
        }

        Im.Tooltip.OnHover("Removes them from the list by itself. The files in the sync folders and your album stay as they are.\n"
                           + "Looks with a heart or a name of your own always stay, and so does what a friend near you has on.");
        if (!isOn)
            return;

        var width = 140f * ImGuiHelpers.GlobalScale;
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("Time to wait", FormatTime(TimeSpan.FromMinutes(configuration.ForgetIncompleteSyncedLooksMinutes))))
        {
            if (combo)
                foreach (var minutes in ForgetMinutes)
                {
                    if (!ImGui.Selectable(FormatTime(TimeSpan.FromMinutes(minutes)), minutes == configuration.ForgetIncompleteSyncedLooksMinutes))
                        continue;

                    configuration.ForgetIncompleteSyncedLooksMinutes = minutes;
                    configuration.Save();
                }
        }

        Im.Tooltip.OnHover("Starts when files are missing, and again each time you see your friend in this look.");
        var files = configuration.ForgetIncompleteSyncedLooksFiles;
        ImGui.SetNextItemWidth(width);
        if (ImGui.SliderInt("Missing files", ref files, 1, MaximumMissingFriendFiles, "%d or more", ImGuiSliderFlags.AlwaysClamp))
            configuration.ForgetIncompleteSyncedLooksFiles = files;
        if (ImGui.IsItemDeactivatedAfterEdit())
            configuration.Save();
        Im.Tooltip.OnHover("A look with fewer missing files stays. Only files that you can see count, not sounds, animations and effects.");

        if (GetForgetProblem() is { } problem)
        {
            AlbumUi.DrawMessage(problem);
            return;
        }

        var count = _dellow.SyncedLooks.Entries.Count(entry => GetForgetEnd(entry) != null);
        AlbumUi.DrawMessage(count == 0 ? "No look is waiting for that many files. Dellow checks this every minute."
            : $"{(count == 1 ? "1 look is" : $"{count} looks are")} waiting for files. Their photos show how long.");
    }

    /// <summary> Why it is not known for now what is missing, or null. Otherwise, looks would be lost that are fine. </summary>
    private string? GetForgetProblem()
    {
        var folders = _dellow.Configuration.SyncFolders;
        return folders.Count == 0 ? "Add your sync folders above first. Until then, no look is forgotten."
            : folders.FirstOrDefault(folder => !Directory.Exists(folder)) is { } missing ? $"'{missing}' is not there, so no look is forgotten for now."
            : !_dellow.IpcManager.GetMarePluginStatus().Values.Any(isRunning => isRunning) ? "No sync plugin is running, so no look is forgotten for now."
            : null;
    }

    /// <summary> Only on the main thread, like everything that <see cref="SyncedLookForgetter"/> asks for. </summary>
    internal bool CanCheckFriendLooks()
        => _dellow.Configuration.ForgetIncompleteSyncedLooks && GetForgetProblem() == null;

    internal ForgetSettings? GetForgetSettings()
    {
        var configuration = _dellow.Configuration;
        return configuration.ForgetIncompleteSyncedLooks
            ? new ForgetSettings(TimeSpan.FromMinutes(Math.Max(configuration.ForgetIncompleteSyncedLooksMinutes, ForgetMinutes[0])),
                Math.Max(configuration.ForgetIncompleteSyncedLooksFiles, 1), configuration.ForgetIncompleteSyncedLooksSinceUtc)
            : null;
    }

    internal IReadOnlyCollection<SyncedLookEntry> GetForgettableFriendLooks(IReadOnlyCollection<SyncedLookEntry> entries)
        // The settings can have changed while the files were looked for.
        => _isUsingFriendLook || !CanCheckFriendLooks() ? [] : entries.Where(entry => !StaysAnyway(entry)).ToArray();

    private bool StaysAnyway(SyncedLookEntry look)
        => IsFavorite(look) || GetOwnName(look) != null || _dellow.SyncedLookRecorder.IsWorn(look.Folder);

    internal void OnFriendLooksForgotten(IReadOnlyList<SyncedLookEntry> entries)
    {
        foreach (var entry in entries)
        {
            _previewCache.Invalidate(entry.Folder);
            _friendFiles.Remove(entry.Folder);
        }

        Notify.Info(entries.Count == 1 ? $"Forgot a look of {entries[0].FullName}, because its files did not come."
            : $"Forgot {entries.Count} looks of friends, because their files did not come.");
    }

    /// <summary> When a look is forgotten if nothing changes, or null if it stays. </summary>
    private DateTime? GetForgetEnd(SyncedLookEntry look)
        => look.IncompleteSinceUtc != null && GetForgetSettings() is { } settings && !StaysAnyway(look)
            ? SyncedLookForgetter.GetEnd(look, settings)
            : null;

    private string? GetForgetTime(SyncedLookEntry look)
        => GetForgetEnd(look) is { } end
            ? $"Dellow forgets this look in {FormatTimeLeft(end)} if the files do not come. Give it a heart or a name to keep it."
            : null;

    private static string FormatTimeLeft(DateTime end)
        => FormatTime(end - DateTime.UtcNow);

    private static string FormatTime(TimeSpan time)
        => time.TotalMinutes < 1 ? "1 min"
            : time.TotalHours < 1 ? $"{(int)Math.Ceiling(time.TotalMinutes)} min"
            : time.TotalDays < 1 ? time.Minutes == 0 ? $"{(int)time.TotalHours} h" : $"{(int)time.TotalHours} h {time.Minutes} min"
            : time.Hours == 0 ? $"{(int)time.TotalDays} d" : $"{(int)time.TotalDays} d {time.Hours} h";
}
