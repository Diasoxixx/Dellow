using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;
using Lumina.Excel.Sheets;

namespace Dellow.UI.Windows;

/// <summary> Looks that the own character puts on by itself with a job. </summary>
public partial class MainWindow
{
    private sealed record GameJob(uint Id, string Name, string ShortName);

    private const string JobPopupId = "LookJobs";
    private const int JobsPerRow = 6;

    private readonly JobWatch _jobWatch = new();
    private IReadOnlyList<GameJob>? _gameJobs;
    // Only a look that was put on for a job is taken off with it.
    private string? _wornJobLook;
    private bool _openJobPopup;
    // Whether the jobs are chosen for all looks with a tag, and not for a single one.
    private string? _jobTag;

    private bool CanWearOutsideGpose
        => _dellow.Configuration is { DisableAutomaticRevert: true, AllowOutsideGpose: true };

    /// <summary> Called every frame, also while the window is closed. </summary>
    internal void UpdateJobLook()
    {
        var looks = _dellow.Configuration.JobLooks;
        // Without an album, it is not known yet which looks there are.
        if (looks.Count == 0 || !CanWearOutsideGpose || _snapshotList.Length == 0)
            return;

        var isLoading = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        // The character is gone for a moment between two places, which is not the same as logging out.
        if (isLoading && Svc.ClientState.IsLoggedIn)
            return;

        var own = Player.Object as IPlayerCharacter;
        var isReady = !_isSnapshotLoadInProgress && !PluginUtil.IsInGpose() && !Svc.Condition[ConditionFlag.InCombat]
                      && !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] && !Svc.Condition[ConditionFlag.WatchingCutscene];
        if (_jobWatch.Update(own == null || !own.IsValid() || own.ClassJob.RowId == 0 ? null : GetJobKey(own, own.ClassJob.RowId), isReady,
                Environment.TickCount64) is not { } job || own == null)
            return;

        var worn = _activeSnapshotManager.GetSnapshotForCharacter(own)?.GlamourerSnapshotPath;
        // One of them can be in the recycle bin, and comes back with its job then.
        var found = looks.TryGetValue(job, out var names)
            ? Array.FindAll(_snapshotList, item => JobLookNames.IsOneOf(names, item.Value.Name, item.Value.Note))
            : [];
        if (found.Length == 0)
        {
            if (names != null)
                PluginLog.Information($"The looks '{names}' for this job are not in the album.");
            if (_wornJobLook != null && string.Equals(worn, _wornJobLook, StringComparison.OrdinalIgnoreCase))
                _activeSnapshotManager.RevertSnapshotForCharacter(own);
            _wornJobLook = null;
            return;
        }

        _wornJobLook = LookWearTimes.PickRandom(Array.ConvertAll(found, item => item.Value), Random.Shared).FullName;
        if (!string.Equals(worn, _wornJobLook, StringComparison.OrdinalIgnoreCase))
            LoadSnapshotOnto(own, own.ObjectIndex, _wornJobLook, null, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    /// <summary> Every character has its own looks, as others would not fit to them. </summary>
    private static string GetJobKey(IPlayerCharacter own, uint job)
        => string.Create(CultureInfo.InvariantCulture, $"{own.Name.TextValue}@{own.HomeWorld.RowId}/{job}");

    private void RenameJobLooks(string oldName, string newName)
    {
        // Otherwise it would stay on with a job that has no look.
        if (_wornJobLook != null && string.Equals(Path.GetFileName(_wornJobLook), oldName, StringComparison.OrdinalIgnoreCase))
            _wornJobLook = Path.Combine(Path.GetDirectoryName(_wornJobLook)!, newName);

        var looks = _dellow.Configuration.JobLooks;
        var jobs = looks.Where(look => JobLookNames.Contains(look.Value, oldName)).Select(look => look.Key).ToArray();
        if (jobs.Length == 0)
            return;

        foreach (var job in jobs)
            looks[job] = JobLookNames.Rename(looks[job], oldName, newName);
        _dellow.Configuration.Save();
    }

    private IReadOnlyList<GameJob> GetGameJobs()
    {
        try
        {
            // Without the classes that become a job later. The game writes the names in small letters.
            return _gameJobs ??= Svc.Data.GetExcelSheet<ClassJob>().Where(job => job.JobIndex > 0 || job.DohDolJobIndex >= 0)
                .Where(job => job.RowId > 0 && job.Abbreviation.ExtractText().Length > 0).OrderBy(job => job.UIPriority)
                .Select(job => new GameJob(job.RowId, CultureInfo.InvariantCulture.TextInfo.ToTitleCase(job.Name.ExtractText()), job.Abbreviation.ExtractText())).ToArray();
        }
        catch (Exception ex)
        {
            PluginLog.Error($"The jobs of the game could not be read: {ex}");
            return _gameJobs = [];
        }
    }

    private void DrawJobPopup(Snapshot snapshot)
    {
        if (_openJobPopup)
        {
            _openJobPopup = false;
            _jobTag = null;
            ImGui.OpenPopup(JobPopupId);
        }

        using var popup = ImRaii.Popup(JobPopupId);
        if (!popup)
            return;

        Im.Text($"Wear '{snapshot.Name}' with these jobs");
        var tags = LookTags.Read(snapshot.Note);
        if (tags.Count > 0)
        {
            if (ImGui.RadioButton("Only this look", _jobTag == null))
                _jobTag = null;
            foreach (var tag in tags.Take(3))
            {
                ImGui.SameLine();
                if (ImGui.RadioButton($"Any with #{tag}", _jobTag == tag))
                    _jobTag = tag;
                Im.Tooltip.OnHover("Each time, a random look with this tag is put on. Looks that get the tag later are among them, too.");
            }
        }

        var name = _jobTag == null ? snapshot.Name : JobLookNames.FromTag(_jobTag);
        if (Player.Object is not IPlayerCharacter own || !own.IsValid())
        {
            ImGui.TextDisabled("Log in with the character that should wear it.");
            return;
        }

        var configuration = _dellow.Configuration;
        ImGui.TextDisabled($"When {own.Name.TextValue} changes to one of them, Dellow puts {(_jobTag == null ? "this look" : $"a random look with #{_jobTag}")} on.");
        if (!CanWearOutsideGpose)
        {
            ImGui.TextDisabled("This needs looks to stay on outside of GPose, which is turned off in the settings.");
            if (Im.Button("Turn it on"))
            {
                configuration.DisableAutomaticRevert = configuration.AllowOutsideGpose = true;
                configuration.Save();
            }
        }

        ImGui.Spacing();
        var size = new Vector2(58f, 30f) * ImGuiHelpers.GlobalScale;
        foreach (var (index, job) in GetGameJobs().Index())
        {
            if (index % JobsPerRow > 0)
                ImGui.SameLine();
            var key = GetJobKey(own, job.Id);
            var current = configuration.JobLooks.GetValueOrDefault(key);
            var isThis = JobLookNames.Contains(current, name);
            var others = JobLookNames.Read(JobLookNames.Remove(current, name));
            var tooltip = others.Length == 0 ? job.Name
                : isThis ? $"{job.Name}\nA random one of these: {string.Join(", ", others.Prepend(name))}."
                : $"{job.Name}\nNow: {string.Join(", ", others)}. Click to wear {(_jobTag == null ? "this look" : name)} instead.\nHold Ctrl to keep both. Each time, a random one is put on.";
            if (!AlbumUi.Button($"{job.ShortName}##Job{job.Id}", null,
                    tooltip, size,
                    isThis ? AlbumButton.Primary : AlbumButton.Normal))
                continue;

            if (isThis && JobLookNames.Remove(current, name) is { } left)
                configuration.JobLooks[key] = left;
            else if (isThis)
                configuration.JobLooks.Remove(key);
            else
            {
                configuration.JobLooks[key] = ImGui.GetIO().KeyCtrl ? JobLookNames.Add(current, name) : name;
                if (job.Id == own.ClassJob.RowId)
                    _jobWatch.Forget();
            }

            configuration.Save();
        }

        ImGui.Spacing();
        ImGui.TextDisabled("With a job that has no look, Dellow takes it off again.");
    }
}
