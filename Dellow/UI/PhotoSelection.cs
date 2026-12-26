namespace Dellow.UI;

/// <summary> Several photos of a page that were chosen with Ctrl or Shift. Empty as long as only one is open. </summary>
internal sealed class PhotoSelection
{
    private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
    // Where a row of photos starts that is chosen with Shift.
    private string? _first;

    public int Count
        => _paths.Count;

    public bool Contains(string path)
        => _paths.Contains(path);

    /// <param name="open"> The photo that is open now. </param>
    /// <returns> The only photo to open, or null while several are chosen or if nothing changes. </returns>
    public string? Click(IReadOnlyList<string> paths, int index, string? open, bool isCtrl, bool isShift)
    {
        var path = paths[index];
        var first = _first ?? open;
        var start = first == null ? -1 : paths.ToList().IndexOf(first);
        if (isShift && start >= 0)
        {
            if (!isCtrl)
                _paths.Clear();
            _first = first;
            for (var i = Math.Min(start, index); i <= Math.Max(start, index); ++i)
                _paths.Add(paths[i]);
            return OpenLast();
        }

        if (isCtrl)
        {
            // The one that is open already is the first one.
            if (_paths.Count == 0 && open != null)
                _paths.Add(open);
            _first = path;
            return Toggle(path);
        }

        Open(path);
        return path;
    }

    /// <summary> The same as the result of a click. </summary>
    public string? Toggle(string path)
    {
        if (!_paths.Remove(path))
            _paths.Add(path);
        return OpenLast();
    }

    /// <summary> Chooses these ones and no others. The result is the same as the one of a click. </summary>
    public string? Choose(IEnumerable<string> paths)
    {
        Clear();
        _paths.UnionWith(paths);
        return OpenLast();
    }

    /// <summary> Only this one is open from now on. </summary>
    public void Open(string path)
    {
        _paths.Clear();
        _first = path;
    }

    public void Clear()
    {
        _paths.Clear();
        _first = null;
    }

    private string? OpenLast()
    {
        if (_paths.Count > 1)
            return null;

        var last = _paths.FirstOrDefault();
        _paths.Clear();
        if (last != null)
            _first = last;
        return last;
    }
}
