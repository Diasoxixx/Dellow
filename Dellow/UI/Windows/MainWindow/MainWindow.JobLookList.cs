using Dellow.Services;
using ECommons.GameHelpers;

namespace Dellow.UI.Windows;

/// <summary> The list of everything that has a look, for all jobs, places and characters. </summary>
public partial class MainWindow
{
    private const float JobLookListWidth = 460f;
    private const int MaximumJobLookRows = 14;
    private static readonly int[] JobLookTimes = [0, 5, 10, 15, 30, 60];

    // Whether the popup shows this list, and not the choices for one look.
    private bool _showsAllJobLooks;

    private void DrawAllJobLooks()
    {
        var configuration = _dellow.Configuration;
        DellowTheme.DrawTitle("All jobs and places with a look");
        var isOn = !configuration.PausesJobLooks;
        if (ImGui.Checkbox("Put them on by themselves", ref isOn))
            SetJobLooks(isOn);
        Im.Tooltip.OnHover("Turn this off to keep on what you wear now, without losing the list. '/dellow auto' does the same.");

        DrawJobLookTime();
        var width = JobLookListWidth * ImGuiHelpers.GlobalScale;
        var keys = LookPlaces.Sort(configuration.JobLooks.Keys, Player.Name);
        if (keys.Count == 0)
            ImGui.TextDisabled("There are none yet.");
        else
            DrawJobLookRows(keys, width);

        ImGui.Spacing();
        if (Im.Button("Back"))
            _showsAllJobLooks = false;
    }

    /// <summary> How long one of several looks stays on. </summary>
    private void DrawJobLookTime()
    {
        var configuration = _dellow.Configuration;
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("##JobLookTime", DescribeJobLookTime(configuration.JobLookMinutes)))
            if (combo)
                foreach (var minutes in JobLookTimes)
                    if (ImGui.Selectable(DescribeJobLookTime(minutes), minutes == configuration.JobLookMinutes))
                    {
                        configuration.JobLookMinutes = minutes;
                        configuration.Save();
                    }

        Im.Tooltip.OnHover("For jobs and places with several looks or a tag. Dellow then goes on to another one of them by itself.\n"
                           + "It waits while you fight, watch a cutscene or are in GPose. What you put on yourself stays.");
    }

    private static string DescribeJobLookTime(int minutes)
        => minutes switch
        {
            <= 0 => "Keep the same look on",
            60 => "Another look every hour",
            _ => $"Another look every {minutes} minutes"
        };

    private void DrawJobLookRows(IReadOnlyList<LookPlaceKey> keys, float width)
    {
        var headings = keys.Select(key => key.Character).Distinct().Count();
        var rows = Math.Min(keys.Count + headings, MaximumJobLookRows);
        using var list = ImRaii.Child("##JobLooks", new Vector2(width, rows * ImGui.GetFrameHeightWithSpacing()), false);
        if (!list)
            return;

        var configuration = _dellow.Configuration;
        string? character = null;
        foreach (var key in keys)
        {
            if (key.Character != character)
            {
                character = key.Character;
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(character.Split('@')[0]);
            }

            using var id = ImRaii.PushId(key.Text);
            if (AlbumUi.IconButton(FontAwesomeIcon.Times, "Wear nothing by itself here anymore. The looks stay in your album."))
                configuration.JobLooks.Remove(key.Text, out _);
            // It can be gone since the click.
            if (!configuration.JobLooks.TryGetValue(key.Text, out var names))
            {
                configuration.Save();
                continue;
            }

            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            Im.Text(AlbumUi.Shorten(DescribeLookPlace(key.Id), width * 0.35f));
            ImGui.SameLine(width * 0.45f);
            var looks = JobLookNames.Read(names).Select(name => JobLookNames.Describe(name, !name.StartsWith('#')
                && !configuration.KeptOutfits.Exists(outfit => string.Equals(JobLookNames.FromOutfit(outfit.Name), name, StringComparison.OrdinalIgnoreCase))
                && !Array.Exists(_snapshotList, item => string.Equals(item.Value.Name, name, StringComparison.OrdinalIgnoreCase)))).ToArray();
            Im.Text(AlbumUi.Shorten(string.Join(", ", looks), ImGui.GetContentRegionAvail().X));
            Im.Tooltip.OnHover(string.Join('\n', looks.Length > 1 ? looks.Prepend("A random one of these:") : looks));
        }
    }

    private string DescribeLookPlace(string id)
        => LookPlaces.ReadZone(id) is { } zone ? GetZoneName(zone)
            : LookPlaces.Kinds.FirstOrDefault(kind => kind.Id == id)?.Name
              ?? GetGameJobs().FirstOrDefault(job => job.Id.ToString(CultureInfo.InvariantCulture) == id)?.Name
              ?? $"Job {id}";

    private void SetJobLooks(bool isOn)
    {
        _dellow.Configuration.PausesJobLooks = !isOn;
        _dellow.Configuration.Save();
        // What fits to the job and place of now is put on right away.
        if (isOn)
            _jobWatch.Forget();
    }

    /// <param name="text"> "on", "off", or nothing to change it. </param>
    private void SetJobLooksByCommand(string text)
    {
        var configuration = _dellow.Configuration;
        bool? isOn = text.ToLowerInvariant() switch
        {
            "" => configuration.PausesJobLooks,
            "on" => true,
            "off" => false,
            _ => null
        };
        if (isOn is not { } value)
        {
            Notify.Error("Write 'auto on', 'auto off', or only 'auto' to change it.");
            return;
        }

        SetJobLooks(value);
        Notify.Info(!value ? "Looks for jobs and places are not put on anymore."
            : configuration.JobLooks.Count == 0 ? "Looks for jobs and places are on, but there are none yet."
            : "Looks for jobs and places are put on again.");
    }
}
