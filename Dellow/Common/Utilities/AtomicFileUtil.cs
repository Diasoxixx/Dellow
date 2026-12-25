namespace Dellow.Common.Utilities;

public static class AtomicFileUtil
{
    public static string CreateTemporaryOutputPath(string outputPath)
    {
        var fullOutputPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullOutputPath)!;
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.tmp");
    }

    public static void Complete(string temporaryPath, string outputPath)
    {
        var fullOutputPath = Path.GetFullPath(outputPath);
        if (File.Exists(fullOutputPath))
        {
            File.Replace(temporaryPath, fullOutputPath, null, true);
            return;
        }

        try
        {
            File.Move(temporaryPath, fullOutputPath);
        }
        catch (IOException) when (File.Exists(fullOutputPath))
        {
            File.Replace(temporaryPath, fullOutputPath, null, true);
        }
    }

    /// <summary> Copies a file that can be deleted again, even if the original is write-protected. </summary>
    public static void CopyWritable(string sourcePath, string targetPath)
    {
        File.Copy(sourcePath, targetPath);
        MakeWritable(targetPath);
    }

    /// <summary> Deletes a folder with everything in it. Windows refuses that if a file is write-protected. </summary>
    public static void DeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            MakeWritable(file);
        Directory.Delete(path, true);
    }

    public static void MakeWritable(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReadOnly))
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // The original export failure is more useful than cleanup failure.
        }
    }
}
