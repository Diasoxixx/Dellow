using Dellow.Services.SnapshotManager;

namespace Dellow.UI.Windows;

/// <summary> Shows how much space looks need, and sorts the album by it. </summary>
public partial class MainWindow
{
    private readonly LookSizes _lookSizeReader = new();
    private bool _isReadingLookSizes;
    private object? _measuredSnapshots;
    private IReadOnlyDictionary<string, long> _lookSizes = new Dictionary<string, long>();

    private void UpdateLookSizes()
    {
        if (_isReadingLookSizes || ReferenceEquals(_measuredSnapshots, _snapshotList))
            return;

        _isReadingLookSizes = true;
        var list = _snapshotList;
        var looks = Array.ConvertAll(list, item => item.Value);
        _dellow.ExecuteBackgroundTask(() =>
        {
            IReadOnlyDictionary<string, long>? sizes = null;
            try
            {
                sizes = _lookSizeReader.Read(looks);
            }
            finally
            {
                _dellow.QueueAction(() =>
                {
                    _isReadingLookSizes = false;
                    _lookSizes = sizes ?? _lookSizes;
                    var isCurrent = ReferenceEquals(list, _snapshotList);
                    if (_dellow.Configuration.SnapshotSortMode == SnapshotSortMode.SizeLargestFirst)
                        _snapshotList = SortSnapshots(_snapshotList);
                    // Also after a problem, so that it is not tried again in every frame.
                    _measuredSnapshots = isCurrent ? _snapshotList : list;
                });
            }

            return Task.CompletedTask;
        });
    }

    /// <summary> How much space these looks need together. Empty as long as that is not known for all of them. </summary>
    private string GetSizeText(params IReadOnlyList<Snapshot> looks)
    {
        var bytes = 0L;
        foreach (var look in looks)
        {
            if (!_lookSizes.TryGetValue(look.FullName, out var size))
                return string.Empty;
            bytes += size;
        }

        return LookSizes.Describe(bytes);
    }
}
