using Dellow.Services.LookTools;

namespace Dellow.UI.Windows;

/// <summary> Changes all looks that are chosen in the album in the same way, one after the other. </summary>
public partial class MainWindow
{
    private const string ChangingLooksText = "Dellow is still changing other looks...";
    private const int MaximumListedProblems = 6;

    private bool _isChangingLooks;

    /// <param name="label"> What is done, such as "Dyeing". </param>
    /// <param name="done"> What was done, such as "Dyed". </param>
    /// <param name="change"> Makes the new version of the look at this path. </param>
    private void ChangeLooks(Snapshot[] sources, string label, string done, Func<string, Task<ChangedLook>> change)
    {
        var looks = Array.ConvertAll(sources, source => (source.FullName, source.Name));
        _isChangingLooks = true;
        _dellow.ExecuteTrackedTask($"{label} {looks.Length} looks", async task =>
        {
            var problems = new List<string>();
            var (changed, skipped) = (0, 0);
            foreach (var (index, (path, name)) in looks.Index())
            {
                task.Report((float)index / looks.Length);
                try
                {
                    var result = await change(path).ConfigureAwait(false);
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
                    PluginLog.Error($"[Album] '{path}' could not be changed: {ex}");
                    problems.Add($"{name}: {ex.Message}");
                }
            }

            _dellow.QueueAction(() => _isChangingLooks = false);
            if (changed > 0)
                _dellow.InvokeSnapshotsUpdated();
            NotifyChanged($"{done} {changed} look(s)." + (skipped > 0 ? $" {skipped} had nothing to change." : string.Empty), changed, problems);
        });
    }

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
