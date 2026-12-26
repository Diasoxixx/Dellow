using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows only the looks that are in the album more than once. </summary>
public partial class MainWindow
{
    private const string DoublesText = "In the album twice";

    private bool _showsOnlyDoubles;
    private bool _isReadingDoubles;
    private object? _comparedSnapshots;
    private IReadOnlyDictionary<string, int> _doubles = new Dictionary<string, int>();
    // Reading all looks takes a moment, so only those that changed are read again. Only used by one task at a time.
    private readonly Dictionary<string, (DateTime ModifiedUtc, string? Key)> _lookKeys = new(StringComparer.OrdinalIgnoreCase);

    private bool IsShownAsDouble(Snapshot look)
        => !_showsOnlyDoubles || _doubles.ContainsKey(look.FullName);

    private void UpdateDoubles()
    {
        if (!_showsOnlyDoubles || _isReadingDoubles || ReferenceEquals(_comparedSnapshots, _snapshotList))
            return;

        _isReadingDoubles = true;
        var list = _snapshotList;
        var looks = Array.ConvertAll(list, item => item.Value);
        _dellow.ExecuteBackgroundTask(async () =>
        {
            IReadOnlyDictionary<string, int>? found = null;
            try
            {
                var keys = new List<(string Path, string? Key)>();
                foreach (var look in looks)
                {
                    if (!_lookKeys.TryGetValue(look.FullName, out var known) || known.ModifiedUtc != look.ModifiedUtc)
                        _lookKeys[look.FullName] = known = (look.ModifiedUtc, await LookDoubles.GetKeyAsync(look.FullName).ConfigureAwait(false));
                    keys.Add((look.FullName, known.Key));
                }

                found = LookDoubles.Group(keys);
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    // Also after a problem, so that it is not tried again in every frame.
                    _comparedSnapshots = list;
                    _isReadingDoubles = false;
                    _doubles = found ?? _doubles;
                });
            }
        });
    }

    private void DrawDoublesFilter(float width)
    {
        if (ImGui.Selectable(DoublesText, _showsOnlyDoubles, ImGuiSelectableFlags.None, new Vector2(width, 0f)))
            (_showsOnlyDoubles, _albumPhotoPage) = (!_showsOnlyDoubles, 0);
        Im.Tooltip.OnHover("Looks whose newest versions have the same character, clothes, dyes, mods and Customize+, next to each other.\n"
                           + "Weapons and older versions can be different, so look at those before you delete one.");
    }
}
