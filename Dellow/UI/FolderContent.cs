using System.Security;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.UI;

/// <param name="IsOnline"> Whether the file is only in a cloud, so that reading it would download it. </param>
internal sealed record FolderEntry(string Path, string Name, bool IsFolder, DateTime ChangedUtc, long Size, bool IsOnline)
{
    public string Extension { get; } = IsFolder ? string.Empty : System.IO.Path.GetExtension(Name).ToLowerInvariant();
}

/// <summary> What is in a folder, folders first. </summary>
internal sealed record FolderContent(string Folder, FolderEntry[] Entries, string? Error)
{
    private const FileAttributes Hidden = FileAttributes.Hidden | FileAttributes.System;

    // .NET has no name for it: the content is downloaded when someone reads it.
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    /// <summary> Reads the first folder that exists. This can take long, such as for a drive that has to start first. </summary>
    /// <param name="hasFiles"> Whether files are needed, and not only folders. </param>
    public static FolderContent Read(IReadOnlyList<string> folders, bool hasFiles)
    {
        var folder = folders.FirstOrDefault(Directory.Exists) ?? folders[0];
        try
        {
            folder = Path.GetFullPath(folder);
            var directory = new DirectoryInfo(folder);
            // Everything that is needed of them comes with the list, so that this is fast for thousands of files.
            var entries = hasFiles ? directory.EnumerateFileSystemInfos() : directory.EnumerateDirectories();
            var found = entries.Where(entry => (entry.Attributes & Hidden) == 0).Select(Read).ToArray();
            Array.Sort(found, (first, second) => first.IsFolder != second.IsFolder ? second.IsFolder.CompareTo(first.IsFolder) : CompareNames(first.Name, second.Name));
            return new FolderContent(folder, found, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return new FolderContent(folder, [], ex is UnauthorizedAccessException ? "Windows does not let Dellow open this folder." : ex.Message);
        }
    }

    private static FolderEntry Read(FileSystemInfo entry)
        => new(entry.FullName, entry.Name, entry is DirectoryInfo, entry.LastWriteTimeUtc, entry is FileInfo file ? file.Length : 0,
            (entry.Attributes & (RecallOnDataAccess | FileAttributes.Offline)) != 0);

    /// <summary> In the order of Windows, where "Look 2" is before "Look 10". </summary>
    private static unsafe int CompareNames(string first, string second)
    {
        fixed (char* firstText = first, secondText = second)
            return StrCmpLogicalW(firstText, secondText);
    }
}
