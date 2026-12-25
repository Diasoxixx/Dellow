using Dellow.Common;
using Dellow.Features.Pmp.ChangedItems;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Files;

namespace Dellow.Services.Bodies;

/// <summary> Finds out in the background which body mods the looks are made for. Only for the thread that draws. </summary>
internal sealed class LookBodies(Dellow dellow, ISnapshotChangedItemService changedItemService)
{
    private sealed record Entry(DateTime Changed, LookBody? Body, string? Problem);

    private readonly Dictionary<string, Entry> _known = new(StringComparer.OrdinalIgnoreCase);
    // The last one is what is on the screen now.
    private readonly List<string> _waiting = [];
    private string? _reading;
    private bool _changedWhileReading;
    // Reading the installed body mods takes a moment, so that is only done once.
    private Lazy<BodyRecognizer>? _recognizer;

    /// <summary> The body of the newest version of a look. Null while it is read, and if that does not work. </summary>
    public LookBody? Get(string path)
    {
        if (_known.TryGetValue(path, out var entry))
            return entry.Body;

        if (_reading != path && (_waiting.Count == 0 || _waiting[^1] != path))
        {
            _waiting.Remove(path);
            _waiting.Add(path);
            ReadNext();
        }

        return null;
    }

    public string? GetProblem(string path)
        => _known.GetValueOrDefault(path)?.Problem;

    /// <summary> Reads the looks again that have changed. </summary>
    public void Update()
    {
        foreach (var (path, _) in _known.Where(item => GetChanged(item.Key) != item.Value.Changed).ToArray())
            _known.Remove(path);
        _changedWhileReading = _reading != null;
    }

    /// <summary> Reads everything again, for example after another body mod was installed. </summary>
    public void Clear()
    {
        _known.Clear();
        _waiting.Clear();
        _changedWhileReading = _reading != null;
        _recognizer = null;
    }

    /// <summary> Something that reads a single look in the background. </summary>
    public Func<string, Task<LookBody>> CreateReader()
    {
        var recognizer = GetRecognizer();
        return async path =>
        {
            var reader = await SnapshotModelReader.OpenAsync(GameRaceData.FromGame(), changedItemService, path).ConfigureAwait(false);
            return reader.ReadBody(recognizer.Value);
        };
    }

    /// <summary> All bodies that are known, including installed ones. Only read its value in the background. </summary>
    public Lazy<IReadOnlyList<KnownBody>> GetShapes()
    {
        var recognizer = GetRecognizer();
        return new Lazy<IReadOnlyList<KnownBody>>(() => recognizer.Value.Shapes);
    }

    /// <summary> Another one if the bodies are read again. Only read its value in the background. </summary>
    public Lazy<BodyRecognizer> GetRecognizer()
        => _recognizer ??= CreateRecognizer(dellow.IpcManager.PenumbraGetModDirectory());

    private void ReadNext()
    {
        if (_reading != null || _waiting.Count == 0)
            return;

        var path = _reading = _waiting[^1];
        _waiting.RemoveAt(_waiting.Count - 1);
        _changedWhileReading = false;
        var read = CreateReader();
        dellow.ExecuteBackgroundTask(async () =>
        {
            var entry = new Entry(GetChanged(path), null, null);
            try
            {
                entry = entry with { Body = await read(path).ConfigureAwait(false) };
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"The body of the look '{path}' could not be read: {ex}");
                entry = entry with { Problem = ex.Message };
            }

            dellow.QueueAction(() =>
            {
                _reading = null;
                // Otherwise it is asked for again.
                if (!_changedWhileReading)
                    _known[path] = entry;
                ReadNext();
            });
        });
    }

    private static DateTime GetChanged(string path)
    {
        var paths = SnapshotPaths.From(path);
        // There is no error for files that do not exist.
        var (look, files) = (File.GetLastWriteTimeUtc(paths.GlamourerHistoryFile), File.GetLastWriteTimeUtc(paths.SnapshotFile));
        return look > files ? look : files;
    }

    private static Lazy<BodyRecognizer> CreateRecognizer(string modDirectory)
        => new(() =>
        {
            var known = KnownBody.Known;
            try
            {
                var library = new BodyLibrary(string.Empty, string.Empty, modDirectory);
                var installed = InstalledBodies.Read(library, known, new Lazy<PbdFile>(GameRaceData.FromGame().ReadDeformers));
                PluginLog.Information($"Dellow knows {known.Count} bodies, and {installed.Count} more from installed mods.");
                return new BodyRecognizer([.. known, .. installed]);
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"The installed body mods could not be read: {ex}");
                return new BodyRecognizer(known);
            }
        });
}
