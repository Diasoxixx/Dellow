using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.LookTools;
using Dellow.Services.RaceConversion;

namespace Dellow.UI.Windows;

/// <summary> Reshapes all looks that are chosen in the album for the same body, one after the other. </summary>
public partial class MainWindow
{
    private const string FitChosenPopupId = "FitChosenLooks";
    private const int MaximumListedProblems = 6;
    private const int ListedFitLooks = 8;

    private bool _isFittingLooks;

    private void OpenFitChosenPopup()
    {
        ImGui.OpenPopup(FitChosenPopupId);
        // The own character may have changed since the last time.
        ReadOwnBody();
    }

    private void DrawFitChosenPopup(Snapshot[] looks)
    {
        using var popup = ImRaii.Popup(FitChosenPopupId);
        if (!popup)
            return;

        if (_bodyWearerPath != null && !Array.Exists(_snapshotList, item => item.Value.FullName == _bodyWearerPath))
            _bodyWearerPath = null;
        var width = 400f * ImGuiHelpers.GlobalScale;
        // The size of a popup comes from what is in it, so everything needs a width of its own.
        using var child = ImRaii.Child("##Fit", new Vector2(width, GetFitPopupHeight(looks.Length)), false);
        if (!child)
            return;

        DellowTheme.DrawTitle($"Fit {looks.Length} looks to a body");
        DrawBodyWearerCombo("Body of");
        var wearer = _bodyWearerPath is { } path ? _dellow.LookBodies.Get(path) : _ownBody;
        var wearerProblem = _bodyWearerPath is { } other ? _dellow.LookBodies.GetProblem(other) : _ownBodyProblem;
        ImGui.PushTextWrapPos(0f);
        if (wearer != null)
            ImGui.TextDisabled($"This is {wearer.Description}.");
        else if (wearerProblem != null)
            ImGui.TextDisabled(wearerProblem);
        else
            UiHelpers.DrawLoadingText("Reading the body...");
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        var canChange = false;
        using (var list = ImRaii.Child("##Looks", new Vector2(0f, ImGui.GetTextLineHeightWithSpacing() * Math.Min(looks.Length, ListedFitLooks)), false))
        {
            foreach (var look in looks)
                canChange |= DrawFitRow(look, wearer, list);
        }

        ImGui.Spacing();
        ImGui.PushTextWrapPos(0f);
        ImGui.TextDisabled("Each look gets a new version. The old one stays in Versions. Loose skirts and thick armor can need Fix clipping on the 3D page after this.");
        ImGui.PopTextWrapPos();
        var problem = _isFittingLooks ? "Other looks are being reshaped..."
            : wearer == null ? "The body is not known yet."
            : !canChange ? "None of these looks can be changed for this body."
            : null;
        if (!AlbumUi.Button("Fit them", FontAwesomeIcon.Magic, problem ?? "Reshapes the gear of all looks that do not fit yet.",
                new Vector2(ImGui.GetContentRegionAvail().X, 34f * ImGuiHelpers.GlobalScale), AlbumButton.Primary, problem != null))
            return;

        FitLooks(looks, wearer!);
        ImGui.CloseCurrentPopup();
    }

    private static float GetFitPopupHeight(int count)
        => ImGui.GetTextLineHeightWithSpacing() * (Math.Min(count, ListedFitLooks) + 7) + ImGui.GetFrameHeightWithSpacing() + 50f * ImGuiHelpers.GlobalScale;

    /// <returns> Whether this look may change. True as long as that is not known. </returns>
    private bool DrawFitRow(Snapshot look, LookBody? wearer, bool isVisible)
    {
        var body = _dellow.LookBodies.Get(look.FullName);
        var problem = _dellow.LookBodies.GetProblem(look.FullName);
        var fits = body != null && wearer != null && BodyChoices.FitsAlready(body, wearer);
        if (body != null && wearer != null && !fits)
            problem = BodyChoices.GetFitProblem(body, wearer);
        if (!isVisible)
            return !fits && problem == null;

        var state = problem != null ? "Can't change"
            : body == null ? "Reading..."
            : wearer == null ? string.Empty
            : fits ? "Fits already"
            : "Will change";
        var right = ImGui.GetContentRegionMax().X;
        var stateWidth = ImGui.CalcTextSize("Can't change").X;
        ImGui.TextUnformatted(AlbumUi.Shorten(look.Name, right - stateWidth - ImGui.GetStyle().ItemSpacing.X));
        Im.Tooltip.OnHover(body == null ? look.Name : $"{look.Name}\nMade for {body.Description}");
        ImGui.SameLine(right - stateWidth);
        ImGui.TextDisabled(state);
        if (problem != null)
            Im.Tooltip.OnHover(problem);
        return !fits && problem == null;
    }

    private void FitLooks(Snapshot[] sources, LookBody wearer)
    {
        var looks = Array.ConvertAll(sources, source => (source.FullName, source.Name));
        var shapes = _dellow.LookBodies.GetShapes();
        _isFittingLooks = true;
        _dellow.ExecuteTrackedTask($"Reshaping {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var (changed, skipped) = (0, 0);
            foreach (var (index, (path, name)) in looks.Index())
            {
                task.Report((float)index / looks.Length);
                try
                {
                    var result = await LookBodyFitter.CreateAsync(GameRaceData.FromGame(), _snapshotChangedItemService, path, wearer, shapes.Value)
                        .ConfigureAwait(false);
                    if (result.Look != null)
                    {
                        await LookVersionWriter.SaveAsync(_snapshotFileService, result.Look, result.Description).ConfigureAwait(false);
                        ++changed;
                    }
                    else if (result.Problems.Count == 0)
                    {
                        ++skipped;
                    }

                    if (result.Problems.Count > 0)
                        problems.Add($"{name}: {string.Join(' ', result.Problems)}");
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Body] '{path}' could not be reshaped: {ex}");
                    problems.Add($"{name}: {ex.Message}");
                }
            }

            _dellow.QueueAction(() => _isFittingLooks = false);
            if (changed > 0)
                _dellow.InvokeSnapshotsUpdated();
            NotifyChanged($"Reshaped {changed} look(s)." + (skipped > 0 ? $" {skipped} fit already." : string.Empty), changed, problems);
        });
    }

    /// <summary> Says how it went after several looks were changed. </summary>
    private static void NotifyChanged(string text, int changed, IReadOnlyList<string> problems)
    {
        if (problems.Count > 0)
            Notify.Warning($"{text}\n{string.Join('\n', problems.Take(MaximumListedProblems))}"
                           + (problems.Count > MaximumListedProblems ? $"\nand {problems.Count - MaximumListedProblems} more" : string.Empty));
        else if (changed > 0)
            Notify.Success(text);
        else
            Notify.Info(text);
    }
}
