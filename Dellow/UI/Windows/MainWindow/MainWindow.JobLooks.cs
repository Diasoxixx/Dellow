using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dellow.Services;
using Dellow.Services.SnapshotManager;
using ECommons.GameHelpers;
using Lumina.Excel.Sheets;

namespace Dellow.UI.Windows;

/// <summary> Looks that the own character puts on by itself with a job or at a place. </summary>
public partial class MainWindow
{
    private sealed record GameJob(uint Id, string Name, string ShortName);

    private const string JobPopupId = "LookJobs";
    private const int JobsPerRow = 6;
    private const int TagsPerRow = 3;

    // It waits for longer than that anyway until a change counts.
    private const long JobLookCheckMs = 100;
    private long _nextJobLookCheck;

    private readonly JobWatch _jobWatch = new();
    private IReadOnlyList<GameJob>? _gameJobs;
    // The zone in which the character is, and what can have a look there.
    private (uint Territory, IReadOnlyList<string> Ids) _place = (0, []);
    private readonly Dictionary<uint, string> _zoneNames = [];
    // Only a look that was put on for a job or a place is taken off with it.
    private string? _wornJobLook;
    // The kept outfit that it was made from, if it is one.
    private string? _wornJobOutfit;
    private long _jobLookSince;
    // Whether the same job or place should get another look now.
    private bool _changesJobLook;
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
        if (looks.Count == 0 || _dellow.Configuration.PausesJobLooks || !CanWearOutsideGpose || _snapshotList.Length == 0)
            return;

        var now = Environment.TickCount64;
        if (now < _nextJobLookCheck)
            return;

        _nextJobLookCheck = now + JobLookCheckMs;
        var isLoading = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        // The character is gone for a moment between two places, which is not the same as logging out.
        if (isLoading && Svc.ClientState.IsLoggedIn)
            return;

        var own = Player.Object as IPlayerCharacter;
        var isReady = CanChangeJobLook() && !_dellow.ModelViewerWindow.IsSavingLook;
        // Another zone or job only matters if it has a look.
        string[] keys = own == null || !own.IsValid() || own.ClassJob.RowId == 0 ? [] : [.. GetLookKeys(own).Where(looks.ContainsKey)];
        var current = own == null || !own.IsValid() || own.ClassJob.RowId == 0 ? null : keys.FirstOrDefault() ?? GetJobKey(own, own.ClassJob.RowId);
        if (isReady && own != null && IsJobLookOver(own))
        {
            _changesJobLook = true;
            _jobWatch.Forget();
        }

        if (_jobWatch.Update(current, isReady, Environment.TickCount64) == null || own == null)
            return;

        var worn = _activeSnapshotManager.GetSnapshotForCharacter(own)?.GlamourerSnapshotPath;
        // One of them can be in the recycle bin, and comes back with its job then.
        var found = keys.Select(key => (Looks: Array.FindAll(_snapshotList, item => JobLookNames.IsOneOf(looks[key], item.Value.Name, item.Value.Note)),
                Outfits: _dellow.Configuration.KeptOutfits.FindAll(outfit => JobLookNames.Contains(looks[key], JobLookNames.FromOutfit(outfit.Name))
                                                                             && _dellow.ModelViewerWindow.CanPutOn(outfit))))
            .FirstOrDefault(items => items.Looks.Length + items.Outfits.Count > 0);
        var wearsJobLook = _wornJobLook != null && string.Equals(worn, _wornJobLook, StringComparison.OrdinalIgnoreCase);
        if (found.Looks == null)
        {
            if (keys.Length > 0)
                PluginLog.Information($"The looks '{string.Join(", ", keys.Select(key => looks[key]))}' for this job or place are not in the album.");
            if (wearsJobLook)
                _activeSnapshotManager.RevertSnapshotForCharacter(own);
            _wornJobLook = _wornJobOutfit = null;
            return;
        }

        if (_changesJobLook && wearsJobLook && found.Looks.Length + found.Outfits.Count > 1)
            found = (Array.FindAll(found.Looks, item => !string.Equals(item.Value.FullName, worn, StringComparison.OrdinalIgnoreCase)),
                found.Outfits.FindAll(outfit => outfit.Name != _wornJobOutfit));
        _changesJobLook = false;
        _jobLookSince = Environment.TickCount64;
        var index = Random.Shared.Next(found.Looks.Length + found.Outfits.Count);
        if (index < found.Outfits.Count)
        {
            var outfit = found.Outfits[index];
            if (!wearsJobLook || _wornJobOutfit != outfit.Name)
                _dellow.ModelViewerWindow.PutOnKeptOutfit(outfit, path => WearJobOutfit(outfit.Name, path));
            return;
        }

        _wornJobOutfit = null;
        _wornJobLook = LookWearTimes.PickRandom(Array.ConvertAll(found.Looks, item => item.Value), Random.Shared).FullName;
        if (!string.Equals(worn, _wornJobLook, StringComparison.OrdinalIgnoreCase))
            LoadSnapshotOnto(own, own.ObjectIndex, _wornJobLook, null, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    /// <summary> Whether it was worn for as long as the user wants. Something else that was put on since then stays. </summary>
    private bool IsJobLookOver(ICharacter own)
    {
        if (_dellow.Configuration.JobLookMinutes is not (> 0 and var minutes) || _wornJobLook == null
            || Environment.TickCount64 - _jobLookSince < minutes * 60_000L)
            return false;

        // The next try is after the same time again.
        _jobLookSince = Environment.TickCount64;
        return string.Equals(_activeSnapshotManager.GetSnapshotForCharacter(own)?.GlamourerSnapshotPath, _wornJobLook, StringComparison.OrdinalIgnoreCase);
    }

    private bool CanChangeJobLook()
        => !_isSnapshotLoadInProgress && !PluginUtil.IsInGpose() && !Svc.Condition[ConditionFlag.InCombat]
           && !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] && !Svc.Condition[ConditionFlag.WatchingCutscene];

    /// <param name="path"> The look that was made of the outfit, which is not in the album. </param>
    private void WearJobOutfit(string outfit, string path)
    {
        // It took a moment to make it. It is put on later if something else began since then.
        if (!CanChangeJobLook() || !CanWearOutsideGpose || Player.Object is not { } own || !own.IsValid())
        {
            _jobWatch.Forget();
            return;
        }

        (_wornJobLook, _wornJobOutfit) = (path, outfit);
        LoadSnapshotOnto(own, own.ObjectIndex, path, null, SnapshotLoadComponents.All, SnapshotLookPart.All);
    }

    /// <summary> Every character has its own looks, as others would not fit to them. </summary>
    private static string GetLookKey(IPlayerCharacter own, string id)
        => string.Create(CultureInfo.InvariantCulture, $"{own.Name.TextValue}@{own.HomeWorld.RowId}/{id}");

    private static string GetJobKey(IPlayerCharacter own, uint job)
        => GetLookKey(own, job.ToString(CultureInfo.InvariantCulture));

    /// <summary> What can have a look for the character right now. A place comes before the job, as it is chosen more on purpose. </summary>
    private IEnumerable<string> GetLookKeys(IPlayerCharacter own)
        => GetPlaceIds().Select(id => GetLookKey(own, id)).Append(GetJobKey(own, own.ClassJob.RowId));

    private IReadOnlyList<string> GetPlaceIds()
    {
        uint territory = Svc.ClientState.TerritoryType;
        if (_place.Territory != territory)
            _place = (territory, LookPlaces.GetIds(territory, GetZone(territory)?.TerritoryIntendedUse.RowId));
        return _place.Ids;
    }

    private static TerritoryType? GetZone(uint territory)
    {
        try
        {
            return Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"The zone {territory} could not be read: {ex}");
            return null;
        }
    }

    private string GetZoneName(uint territory)
        => _zoneNames.TryGetValue(territory, out var known) ? known : _zoneNames[territory] = GetZone(territory)?.PlaceName.ValueNullable?.Name.ExtractText() is { Length: > 0 } name ? name : $"Zone {territory}";

    /// <summary> Follows a kept outfit that got another name. The settings have to be saved after this. </summary>
    internal void RenameOutfitJobs(string oldName, string newName)
    {
        if (_wornJobOutfit == oldName)
            _wornJobOutfit = newName;
        var looks = _dellow.Configuration.JobLooks;
        var (from, to) = (JobLookNames.FromOutfit(oldName), JobLookNames.FromOutfit(newName));
        foreach (var key in looks.Where(look => JobLookNames.Contains(look.Value, from)).Select(look => look.Key).ToArray())
            looks[key] = JobLookNames.Rename(looks[key], from, to);
    }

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
            _showsAllJobLooks = false;
            ImGui.OpenPopup(JobPopupId);
        }

        using var popup = ImRaii.Popup(JobPopupId);
        if (!popup)
            return;

        if (_showsAllJobLooks)
        {
            DrawAllJobLooks();
            return;
        }

        ImGui.AlignTextToFramePadding();
        Im.Text($"Wear '{snapshot.Name}' with a job or at a place");
        ImGui.SameLine();
        if (Im.Button("Show all"))
            _showsAllJobLooks = true;
        Im.Tooltip.OnHover("Shows which looks your jobs and places have, for all of your characters.");
        var tags = LookTags.Read(snapshot.Note);
        if (tags.Count > 0)
        {
            if (ImGui.RadioButton("Only this look", _jobTag == null))
                _jobTag = null;
            foreach (var (index, tag) in tags.Index())
            {
                if (index % TagsPerRow < TagsPerRow - 1 || index == 0)
                    ImGui.SameLine();
                if (ImGui.RadioButton($"Any with #{tag}", _jobTag == tag))
                    _jobTag = tag;
                Im.Tooltip.OnHover("Each time, a random look with this tag is put on. Looks that get the tag later are among them, too.");
            }
        }

        DrawJobChoices(_jobTag == null ? snapshot.Name : JobLookNames.FromTag(_jobTag), _jobTag == null ? "this look" : $"a random look with #{_jobTag}");
    }

    /// <summary> The jobs and places for an outfit that is kept on the Mix page. </summary>
    internal void DrawOutfitJobs(string outfit)
    {
        Im.Text(AlbumUi.Shorten($"Wear '{outfit}' with a job or at a place", 440f * ImGuiHelpers.GlobalScale));
        DrawJobChoices(JobLookNames.FromOutfit(outfit), "this outfit");
    }

    /// <summary> Whether an outfit that is kept on the Mix page belongs to a job or place. </summary>
    internal bool HasJob(string outfit)
        => _dellow.Configuration.JobLooks.Values.Any(names => JobLookNames.Contains(names, JobLookNames.FromOutfit(outfit)));

    /// <summary> Takes an outfit that is not kept anymore from its jobs and places. The settings have to be saved after this. </summary>
    internal void ForgetJobs(string outfit)
    {
        var looks = _dellow.Configuration.JobLooks;
        var name = JobLookNames.FromOutfit(outfit);
        foreach (var key in looks.Where(look => JobLookNames.Contains(look.Value, name)).Select(look => look.Key).ToArray())
            if (JobLookNames.Remove(looks[key], name) is { } left)
                looks[key] = left;
            else
                looks.Remove(key);
    }

    /// <param name="name"> What is written into the settings. </param>
    /// <param name="description"> What is put on, for the text. </param>
    private void DrawJobChoices(string name, string description)
    {
        if (Player.Object is not IPlayerCharacter own || !own.IsValid())
        {
            ImGui.TextDisabled("Log in with the character that should wear it.");
            return;
        }

        var configuration = _dellow.Configuration;
        ImGui.TextDisabled($"When {own.Name.TextValue} changes to one of these jobs or comes to one of these places, Dellow puts {description} on.");
        if (!CanWearOutsideGpose)
        {
            ImGui.TextDisabled("This needs looks to stay on outside of GPose, which is turned off in the settings.");
            if (Im.Button("Turn it on"))
            {
                configuration.DisableAutomaticRevert = configuration.AllowOutsideGpose = true;
                configuration.Save();
            }
        }

        if (_dellow.Configuration.PausesJobLooks)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Looks for jobs and places are turned off right now.");
            ImGui.SameLine();
            if (Im.Button("Turn them on"))
                SetJobLooks(true);
        }

        ImGui.Spacing();
        var size = new Vector2(58f, 30f) * ImGuiHelpers.GlobalScale;
        foreach (var (index, job) in GetGameJobs().Index())
        {
            if (index % JobsPerRow > 0)
                ImGui.SameLine();
            DrawLookKeyButton(GetJobKey(own, job.Id), job.ShortName, job.Name, name, description, size, job.Id == own.ClassJob.RowId);
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Places");
        DrawPlaceButtons(own, name, description, size.Y);

        ImGui.Spacing();
        ImGui.TextDisabled("The look of a place is worn there with every job. Without a look for the place or job, Dellow takes it off again.");
    }

    private void DrawPlaceButtons(IPlayerCharacter own, string name, string wornText, float height)
    {
        var here = GetPlaceIds();
        foreach (var (index, kind) in LookPlaces.Kinds.Index())
        {
            if (index > 0)
                ImGui.SameLine();
            DrawLookKeyButton(GetLookKey(own, kind.Id), kind.Name, kind.Description, name, wornText,
                new Vector2(AlbumUi.GetButtonWidth(kind.Name, null), height), here.Contains(kind.Id));
        }

        // The zone where the character is, and all others that have this look already.
        var configuration = _dellow.Configuration;
        var prefix = GetLookKey(own, string.Empty);
        var current = here.Count > 0 ? LookPlaces.ReadZone(here[0]) : null;
        var zones = configuration.JobLooks.Where(look => look.Key.StartsWith(prefix, StringComparison.Ordinal) && JobLookNames.Contains(look.Value, name))
            .Select(look => LookPlaces.ReadZone(look.Key[prefix.Length..])).Where(zone => zone != null && zone != current).ToArray();
        foreach (var zone in zones.Prepend(current).OfType<uint>())
        {
            var label = zone == current ? $"Here: {GetZoneName(zone)}" : GetZoneName(zone);
            DrawLookKeyButton(GetLookKey(own, LookPlaces.GetZone(zone)), label,
                zone == current ? "Only the zone where you are now" : "Only this zone", name, wornText,
                new Vector2(AlbumUi.GetButtonWidth(label, null), height), zone == current);
        }
    }

    /// <summary> Gives the look to a job or place, or takes it away again. </summary>
    /// <param name="name"> The look, or the tag of several ones. </param>
    /// <param name="wornText"> What is put on, for the tooltip. </param>
    /// <param name="isNow"> Whether the character has this job or is at this place right now. </param>
    private void DrawLookKeyButton(string key, string label, string description, string name, string wornText, Vector2 size, bool isNow)
    {
        var configuration = _dellow.Configuration;
        var current = configuration.JobLooks.GetValueOrDefault(key);
        var isThis = JobLookNames.Contains(current, name);
        var others = JobLookNames.Read(JobLookNames.Remove(current, name));
        var tooltip = others.Length == 0 ? description
            : isThis ? $"{description}\nA random one of these: {string.Join(", ", others.Prepend(name).Select(other => JobLookNames.Describe(other)))}."
            : $"{description}\nNow: {string.Join(", ", others.Select(other => JobLookNames.Describe(other)))}. Click to wear {wornText} instead.\nHold Ctrl to keep both. Each time, a random one is put on.";
        if (!AlbumUi.Button($"{label}##{key}", null, tooltip, size, isThis ? AlbumButton.Primary : AlbumButton.Normal))
            return;

        if (isThis && JobLookNames.Remove(current, name) is { } left)
            configuration.JobLooks[key] = left;
        else if (isThis)
            configuration.JobLooks.Remove(key);
        else
        {
            configuration.JobLooks[key] = ImGui.GetIO().KeyCtrl ? JobLookNames.Add(current, name) : name;
            if (isNow)
                _jobWatch.Forget();
        }

        configuration.Save();
    }
}
