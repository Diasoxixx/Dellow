using System.IO.Compression;
using Newtonsoft.Json.Linq;

namespace Dellow.Features.Packaging;

public static class ModPackageBuilder
{
    public static List<JObject> BuildManipulations(string base64Manipulations)
        => PenumbraMetaCodec.ConvertToJObjects(base64Manipulations);

    public static void AddSnapshotFiles(
        ZipArchive archive,
        SnapshotInfo snapshotInfo,
        string sourceFilesDirectory,
        Dictionary<string, string> filesDictionary,
        IReadOnlyDictionary<string, string>? resolvedFileMap = null,
        bool useReadableArchivePaths = false,
        Action<float>? progress = null)
        => ModpackExportUtil.AddSnapshotFilesToArchive(archive, snapshotInfo, sourceFilesDirectory, filesDictionary,
            resolvedFileMap, useReadableArchivePaths, progress);
}
