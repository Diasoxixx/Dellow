using Dellow.Services.LookTools;
using Dellow.Services.OutfitLab;

namespace Dellow.UI.Windows;

/// <summary> Fixes the clipping of several looks, one after the other. </summary>
public sealed partial class ModelViewerWindow
{
    private const string ClippingVersionName = "Clipping fixed";

    /// <summary> Shows the looks and saves each with fixed gear as a new version. Those without clipping stay as they are. </summary>
    internal void FixClippingOf(IReadOnlyList<string> paths)
    {
        // What was chosen for one look says nothing about the others.
        _unfixedSlots.Clear();
        // Shows how far it is.
        _isClippingOpen = true;
        StartRound(new LookRound(paths.Select(path => new RoundTarget(path, null)).ToArray()) { Work = RoundWork.FixClipping });
    }

    /// <summary> Starts the search, and saves what comes out of it. </summary>
    private void UpdateClippingRound(LookRound round)
    {
        var target = round.Targets[round.Index];
        if (!round.IsBusy)
        {
            if (_reader == null || _animator == null)
            {
                round.Problems.Add($"{target.Name}: Its poses could not be read.");
                ShowNextOfRound(round);
                return;
            }

            round.IsBusy = true;
            StartClipping(_reader, _animator);
            return;
        }

        // Either the search goes on, or the new version is being saved.
        if (_clippingReader != null || round.IsSaving)
            return;

        if (_clippingError != null || _clippingFix is not { } fix)
        {
            round.Problems.Add($"{target.Name}: {_clippingError ?? "The search was stopped."}");
            ShowNextOfRound(round);
        }
        else if (fix.Look == null)
        {
            ++round.UnchangedCount;
            ShowNextOfRound(round);
        }
        else
        {
            round.IsSaving = true;
            SaveClippingOfRound(round, target, fix.Look);
        }
    }

    private void SaveClippingOfRound(LookRound round, RoundTarget target, OutfitLabLook look)
        => _dellow.ExecuteBackgroundTask(async () =>
        {
            Exception? error = null;
            try
            {
                await LookVersionWriter.SaveAsync(_dellow.SnapshotFileService, look, ClippingVersionName).ConfigureAwait(false);
                _dellow.InvokeSnapshotsUpdated();
            }
            catch (Exception ex)
            {
                error = ex;
                PluginLog.Error($"[Clipping] '{target.Name}' could not be saved: {ex}");
            }

            _dellow.QueueAction(() =>
            {
                if (error == null)
                    ++round.SavedCount;
                else
                    round.Problems.Add($"{target.Name}: {error.Message}");
                // It can be over by now.
                if (_round == round)
                    ShowNextOfRound(round);
            });
        });

    private static string DescribeClippingRound(LookRound round)
        => $"Fixed the clipping of {round.SavedCount} look(s)."
           + (round.UnchangedCount > 0 ? $" {round.UnchangedCount} had nothing to fix." : string.Empty);
}
