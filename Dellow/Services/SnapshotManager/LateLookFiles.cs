using System.Collections.Concurrent;
using System.Threading;

namespace Dellow.Services.SnapshotManager;

/// <summary> Completes looks whose mod files were still being downloaded by a sync plugin when they were saved. </summary>
/// <param name="onCompleted"> Gets the path of a look that has all files now. Not called on the main thread. </param>
public sealed class LateLookFiles(ISnapshotFileService snapshotFileService, Action<string> onCompleted) : IDisposable
{
    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(5);
    // The files of someone who paused sounds or animations never arrive.
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(45);

    private readonly CancellationTokenSource _cancellation = new();
    // Only the last save of a look counts.
    private readonly ConcurrentDictionary<string, MissingLookFiles> _waiting = new(StringComparer.OrdinalIgnoreCase);

    public async Task WaitForAsync(MissingLookFiles missing)
    {
        var start = Environment.TickCount64;
        var pause = FirstPause;
        _waiting[missing.SnapshotPath] = missing;
        try
        {
            while (Environment.TickCount64 - start < LongestWait.TotalMilliseconds)
            {
                await Task.Delay(pause, _cancellation.Token).ConfigureAwait(false);
                if (!_waiting.TryGetValue(missing.SnapshotPath, out var current) || !ReferenceEquals(current, missing))
                    return;

                var rest = await snapshotFileService.AddMissingFilesAsync(missing).ConfigureAwait(false);
                if (rest == null)
                    return;

                if (rest.Files.Count == 0)
                {
                    PluginLog.Information($"[Save] '{missing.SnapshotPath}' has all files now.");
                    onCompleted(missing.SnapshotPath);
                    return;
                }

                // Something arrived, so the rest is probably close.
                pause = rest.Files.Count < missing.Files.Count ? FirstPause : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LongestPause.Ticks));
                if (!_waiting.TryUpdate(missing.SnapshotPath, rest, missing))
                    return;

                missing = rest;
            }

            PluginLog.Information($"[Save] '{missing.SnapshotPath}' still misses {missing.Files.Count} files, and Dellow does not wait any longer.");
        }
        catch (OperationCanceledException)
        {
            // The plugin is unloading.
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Save] The missing files of '{missing.SnapshotPath}' could not be added: {ex}");
        }
        finally
        {
            _waiting.TryRemove(new KeyValuePair<string, MissingLookFiles>(missing.SnapshotPath, missing));
        }
    }

    public void Dispose()
        => _cancellation.Cancel();
}
