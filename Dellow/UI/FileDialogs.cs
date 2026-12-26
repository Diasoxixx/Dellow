namespace Dellow.UI;

/// <summary>
/// Asks for files and folders with a window of Dellow, which shows pictures and not only their names. It is faster than the one
/// of Windows, since no other program puts its own things into it. Can be called like the one of Dalamud.
/// </summary>
internal sealed class FileDialogs(Dellow dellow) : IDisposable
{
    private FileDialogWindow? _window;

    /// <summary> Has to be called in every frame. </summary>
    public void Draw()
    {
        if (_window is not { } window)
            return;

        window.Draw();
        if (!window.IsClosed)
            return;

        // It may have opened the next one.
        if (_window == window)
            _window = null;
        window.Dispose();
    }

    /// <param name="filters"> Such as "Pictures{.png,.jpg},Poses{.pose}". </param>
    /// <param name="onClosed"> Called on the main thread in any case, with nothing if nothing was chosen. </param>
    /// <param name="maximumCount"> Zero for as many as wanted. </param>
    /// <param name="folder"> The folder to begin with, or null for the last one. </param>
    public void OpenFileDialog(string title, string filters, Action<bool, List<string>> onClosed, int maximumCount, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Open, title, FileDialogFilter.Parse(filters), folder) { IsMultiple = maximumCount != 1 }, onClosed);

    /// <param name="extension"> The one of the filters that is chosen at first. </param>
    public void SaveFileDialog(string title, string filters, string name, string extension, Action<bool, string> onClosed, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Save, title, FileDialogFilter.Parse(filters), folder) { Name = name, Extension = extension },
            (isChosen, paths) => onClosed(isChosen, isChosen ? paths[0] : string.Empty));

    public void OpenFolderDialog(string title, Action<bool, string> onClosed, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Folder, title, [], folder),
            (isChosen, paths) => onClosed(isChosen, isChosen ? paths[0] : string.Empty));

    private void Open(FileDialogOptions options, Action<bool, List<string>> onClosed)
        // This can be called while a window is drawn, and what is drawn already is still needed until the end of the frame.
        => dellow.QueueAction(() =>
        {
            // Only one at a time, and the newest one is what someone wants.
            _window?.Cancel();
            _window?.Dispose();
            _window = new FileDialogWindow(dellow, options, onClosed);
        });

    /// <summary> Closes the window if it is open. </summary>
    public void Dispose()
        => _window?.Dispose();
}

internal enum FileDialogKind
{
    Open,
    Save,
    Folder
}

/// <param name="Folder"> The folder to begin with, or null for the last one. </param>
internal sealed record FileDialogOptions(FileDialogKind Kind, string Title, IReadOnlyList<FileDialogFilter> Filters, string? Folder)
{
    private static readonly string[] PictureExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp"];

    public bool IsMultiple { get; init; }

    /// <summary> The name for a new file. </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary> The extension for a new file, with its dot. </summary>
    public string Extension { get; init; } = string.Empty;

    public bool ShowsPictures
        => Filters.Count > 0 && Filters.All(filter => filter.Extensions.All(extension => PictureExtensions.Contains(extension)));

    /// <summary> The last folder is remembered for each of these, so that poses do not begin in the folder of the pictures. </summary>
    public string Key
        => $"{Kind} {(ShowsPictures ? "pictures" : string.Join(',', Filters.SelectMany(filter => filter.Extensions)))}";
}

/// <param name="Extensions"> With their dots. </param>
internal sealed record FileDialogFilter(string Name, string[] Extensions)
{
    /// <summary> Reads filters as Dalamud has them: "Pictures{.png,.jpg},Poses{.pose}", or only ".pose". </summary>
    public static FileDialogFilter[] Parse(string text)
    {
        var filters = new List<FileDialogFilter>();
        while (text.Length > 0)
        {
            var open = text.IndexOf('{');
            var close = text.IndexOf('}');
            if (open < 0 || close < open)
            {
                filters.AddRange(text.Split(',').Select(extension => new FileDialogFilter($"{extension.TrimStart('.').ToUpperInvariant()} files", [extension])));
                break;
            }

            filters.Add(new FileDialogFilter(text[..open], text[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries)));
            text = text[(close + 1)..].TrimStart(',');
        }

        return [.. filters];
    }
}
