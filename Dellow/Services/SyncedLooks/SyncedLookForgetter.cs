using System.Threading;

namespace Dellow.Services.SyncedLooks;

/// <param name="After"> How long the files of a look may be missing. </param>
/// <param name="MissingFiles"> From how many missing files on a look counts as incomplete. </param>
/// <param name="SinceUtc"> When the player turned this on. No time from before that counts. </param>
internal readonly record struct ForgetSettings(TimeSpan After, int MissingFiles, DateTime SinceUtc);

/// <summary> Forgets remembered looks that stay incomplete. Their files in the sync folders are not touched. </summary>
/// <param name="getSettings"> Null if this is turned off, or if files cannot be found for now. </param>
/// <param name="canForget"> False for looks that someone has on, or that the player wants to keep. </param>
/// <param name="onForgotten"> Gets the looks that are gone now. </param>
internal sealed class SyncedLookForgetter(SyncedLookStore store, SyncedFileFinder finder, Func<Task<ForgetSettings?>> getSettings,
    Func<IReadOnlyCollection<SyncedLookEntry>, Task<IReadOnlyCollection<SyncedLookEntry>>> canForget,
    Action<IReadOnlyList<SyncedLookEntry>> onForgotten) : IDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    // The sync plugins need a moment to start as well.
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(2);
    // Complete looks only become incomplete when the sync plugin makes room.
    private static readonly TimeSpan CompleteLifetime = TimeSpan.FromMinutes(10);

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Dictionary<string, (DateTime Time, DateTime LastSeen, int MissingFiles)> _complete = new(StringComparer.OrdinalIgnoreCase);

    public async Task RunAsync()
    {
        try
        {
            await Task.Delay(FirstCheck, _cancellation.Token).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    if (await getSettings().ConfigureAwait(false) is { } settings)
                        await CheckAsync(settings, DateTime.UtcNow).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PluginLog.Warning($"Could not check for remembered looks that are incomplete: {ex}");
                }

                await Task.Delay(CheckInterval, _cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The plugin closes.
        }
    }

    public void Dispose()
        => _cancellation.Cancel();

    /// <summary> When a look is forgotten if nothing comes, or null if it is not incomplete. </summary>
    /// <remarks> The time starts again when the look is worn again, since its files can come then. </remarks>
    public static DateTime? GetEnd(SyncedLookEntry entry, ForgetSettings settings)
        => entry.IncompleteSinceUtc is { } since
            ? new[] { since, entry.LastSeenUtc, settings.SinceUtc }.Max() + settings.After
            : null;

    internal async Task CheckAsync(ForgetSettings settings, DateTime now)
    {
        var entries = store.Entries;
        var due = entries.Where(entry => GetEnd(entry, settings) <= now).ToArray();
        if (due.Length > 0)
            due = [.. await canForget(due).ConfigureAwait(false)];

        var over = new List<SyncedLookEntry>();
        foreach (var entry in entries)
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            if (_complete.TryGetValue(entry.Folder, out var known) && now - known.Time < CompleteLifetime && known.LastSeen == entry.LastSeenUtc
                && known.MissingFiles <= settings.MissingFiles)
                continue;

            try
            {
                Check(entry, settings, now, due.Contains(entry), over);
            }
            catch (Exception ex)
            {
                PluginLog.Verbose($"Could not check the remembered look in '{entry.Folder}': {ex.Message}");
            }
        }

        if (over.Count == 0)
            return;

        // Looking for the files takes a while, and someone can have put a look on again.
        var forgotten = new List<SyncedLookEntry>();
        foreach (var entry in await canForget(over).ConfigureAwait(false))
        {
            if (store.Entries.FirstOrDefault(other => other.Folder == entry.Folder)?.LastSeenUtc != entry.LastSeenUtc)
                continue;

            store.Delete(entry.Folder);
            forgotten.Add(entry);
            PluginLog.Information($"Forgot a look of {entry.FullName} that stayed incomplete.");
        }

        if (forgotten.Count > 0)
            onForgotten(forgotten);
    }

    private void Check(SyncedLookEntry entry, ForgetSettings settings, DateTime now, bool isOver, List<SyncedLookEntry> over)
    {
        var look = store.Read(entry.Folder);
        // Before it is gone, the sync plugins are asked even if they did not have the files a moment ago.
        var found = finder.Find(look, false, isOver);
        var missing = look.GetMissingWornFiles(found);
        // A drive that is not connected does not mean that the files are gone.
        if (missing.Any(hash => look.Places.GetValueOrDefault(hash) is { } place && !Directory.Exists(Path.GetDirectoryName(place))))
            return;

        store.SaveFiles(entry.Folder, found);
        if (missing.Count < settings.MissingFiles)
        {
            _complete[entry.Folder] = (now, entry.LastSeenUtc, settings.MissingFiles);
            store.SetIncomplete(entry.Folder, null);
            return;
        }

        _complete.Remove(entry.Folder);
        if (entry.IncompleteSinceUtc == null)
            store.SetIncomplete(entry.Folder, now);
        else if (isOver)
            over.Add(entry);
    }
}
