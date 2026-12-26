using Dellow.Services.LookTools;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Dellow.Services.RaceConversion;
using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Dyes all looks that are chosen in the album with the same color set. </summary>
public partial class MainWindow
{
    private const string DyeChosenPopupId = "DyeChosenLooks";

    private ColorSetList? _colorSetList;
    private ColorSet? _chosenColorSet;
    private bool _isDyeingLooks;

    private void DrawDyeChosenPopup(Snapshot[] looks)
    {
        _colorSetList ??= new ColorSetList(_dellow.Configuration);
        _colorSetList.Update();
        using var popup = ImRaii.Popup(DyeChosenPopupId);
        if (!popup)
            return;

        var width = ColorSetList.Width * ImGuiHelpers.GlobalScale;
        DellowTheme.DrawTitle($"Color {looks.Length} looks");
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + width);
        var sets = _dellow.Configuration.ColorSets;
        if (_chosenColorSet != null && !sets.Contains(_chosenColorSet))
            _chosenColorSet = null;
        if (sets.Count == 0)
        {
            ImGui.TextUnformatted("You do not keep any colors yet.");
            ImGui.TextDisabled("Open a look on the 3D page, and press \"Color sets...\" below its dyes to keep them.");
            return;
        }

        if (_colorSetList.Draw(_dellow.ModelViewerWindow.GameDyes, _chosenColorSet) is { } clicked)
            _chosenColorSet = clicked;
        ImGui.TextDisabled("Each look gets a new version. The old one stays in Versions. Pieces that the colors were not made for stay the same.");
        var problem = _isDyeingLooks ? "Other looks are being dyed..." : _chosenColorSet == null ? "Choose the colors first." : null;
        if (!AlbumUi.Button("Use them", FontAwesomeIcon.PaintBrush, problem ?? $"Dyes all {looks.Length} looks like this.",
                new Vector2(width, 34f * ImGuiHelpers.GlobalScale), AlbumButton.Primary, problem != null))
            return;

        DyeLooks(looks, _chosenColorSet!);
        ImGui.CloseCurrentPopup();
    }

    private void DyeLooks(Snapshot[] sources, ColorSet set)
    {
        var looks = Array.ConvertAll(sources, source => (source.FullName, source.Name));
        // The user can rename or change it in the meantime.
        var description = $"Colors: {set.ShownName}";
        _isDyeingLooks = true;
        _dellow.ExecuteTrackedTask($"Dyeing {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var (changed, skipped) = (0, 0);
            foreach (var (index, (path, name)) in looks.Index())
            {
                task.Report((float)index / looks.Length);
                try
                {
                    var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), _snapshotChangedItemService, path).ConfigureAwait(false);
                    var look = reader.Files.Look;
                    var choices = set.GetChoices(look.Design, LookDyer.GetWornSlots(reader.WornItems));
                    if (choices.Count == 0)
                    {
                        ++skipped;
                        continue;
                    }

                    await LookVersionWriter.SaveAsync(_snapshotFileService,
                        new OutfitLabLook(look with { Design = LookDyer.Apply(look.Design, choices) }, new NewFiles(), []), description).ConfigureAwait(false);
                    ++changed;
                }
                catch (Exception ex)
                {
                    PluginLog.Error($"[Dyes] '{path}' could not be dyed: {ex}");
                    problems.Add($"{name}: {ex.Message}");
                }
            }

            _dellow.QueueAction(() => _isDyeingLooks = false);
            if (changed > 0)
                _dellow.InvokeSnapshotsUpdated();
            NotifyChanged($"Dyed {changed} look(s)." + (skipped > 0 ? $" {skipped} had nothing to change." : string.Empty), changed, problems);
        });
    }
}
