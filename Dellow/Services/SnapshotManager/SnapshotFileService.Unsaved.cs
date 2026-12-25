using System.Security.Cryptography;
using Dellow.Common;

namespace Dellow.Services.SnapshotManager;

public partial class SnapshotFileService
{
    public async Task<string?> ReadUnsavedLookAsync(ICharacter character, bool isLocalPlayer, string parentFolder)
    {
        var capture = await Svc.Framework.RunOnFrameworkThread(() =>
            CaptureSnapshotState(character, isLocalPlayer)).ConfigureAwait(false);
        return capture == null ? null : await Task.Run(() => CreateUnsavedLook(capture, parentFolder)).ConfigureAwait(false);
    }

    private string CreateUnsavedLook(SnapshotCapture capture, string parentFolder)
    {
        var data = capture.UseLiveData ? ReadUnsavedLiveData(capture) : FindUnsavedMareFiles(capture);
        if (string.IsNullOrEmpty(data.Glamourer))
            throw new InvalidDataException("Glamourer did not return a look.");

        data = NormalizeSnapshotData(data);
        var path = Path.Combine(parentFolder, PathSanitizer.SanitizeFileSystemName(capture.CharacterName, "Look"));
        Directory.CreateDirectory(SnapshotPaths.From(path).FilesDirectory);

        var info = new SnapshotInfo
        {
            SourceActor = capture.CharacterName,
            FileMaps = [],
            FileSwaps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            ManipulationString = data.Manipulation
        };
        UpdateSourceWorld(info, capture.WorldId, capture.WorldName);
        var now = DateTime.UtcNow;
        UpdateFileMaps(info, data, new Dictionary<string, string>(), new Dictionary<string, string>(), true, now);
        info.LastUpdate = now.ToString("o", CultureInfo.InvariantCulture);

        var customize = string.IsNullOrEmpty(data.Customize) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(data.Customize));
        var glamourerHistory = new GlamourerHistory();
        glamourerHistory.Entries.Add(GlamourerHistoryEntry.Create(data.Glamourer, "Now", info.CurrentFileMapId, customize));
        if (!SaveSnapshotToDiskCore(path, info, glamourerHistory, new CustomizeHistory()))
            throw new IOException("The look could not be prepared.");

        UnsavedLookFiles.Add(path, data.ResolvedPaths);
        return path;
    }

    /// <summary> Collections can have thousands of files, so they are not read here, only listed. </summary>
    private static SnapshotData ReadUnsavedLiveData(SnapshotCapture capture)
    {
        var files = capture.UseResourcePaths
            ? capture.PenumbraPaths.ResourcePaths.SelectMany(file => file.Value.Select(path => KeyValuePair.Create(path, file.Key)))
            : capture.PenumbraPaths.CollectionFiles;
        var (replacements, swaps, places) = (CreateMap(), CreateMap(), CreateMap());
        // Many game files can have the same mod file.
        var ids = CreateMap();
        foreach (var (gamePath, file) in files)
        {
            if (!IsVisibleFile(gamePath) || string.IsNullOrWhiteSpace(file))
                continue;

            if (!Path.IsPathRooted(file))
            {
                if (!string.Equals(gamePath, file, StringComparison.OrdinalIgnoreCase))
                    swaps[gamePath] = file;
                continue;
            }

            if (!ids.TryGetValue(file, out var id))
            {
                if (GetFileId(file) is not { } newId)
                    continue;

                ids[file] = id = newId;
                places[id] = file;
            }

            replacements[gamePath] = id;
        }

        var state = capture.LiveState!;
        return new SnapshotData(state.Glamourer, state.Customize, state.Manipulation, replacements, swaps, places);
    }

    private SnapshotData FindUnsavedMareFiles(SnapshotCapture capture)
    {
        if (capture.MareData is not { } data)
            throw new InvalidDataException("The sync plugin did not return a look.");

        var (replacements, places) = (CreateMap(), CreateMap());
        // Files that are still downloading or paused are in neither place.
        var resourcePaths = CreateMap();
        foreach (var (file, gamePaths) in capture.PenumbraPaths.ResourcePaths)
        foreach (var gamePath in gamePaths)
            resourcePaths.TryAdd(gamePath, file);
        foreach (var (gamePath, hash) in data.FileReplacements)
        {
            if (!IsVisibleFile(gamePath))
                continue;

            if (!places.ContainsKey(hash))
            {
                var file = data.ResolvedPaths.GetValueOrDefault(hash) ?? _ipcManager.GetMareFileCachePath(hash);
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                    file = capture.PenumbraPaths.CollectionFiles.GetValueOrDefault(gamePath) ?? resourcePaths.GetValueOrDefault(gamePath);
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                    continue;

                places[hash] = file;
            }

            replacements[gamePath] = hash;
        }

        return data with { FileReplacements = replacements, ResolvedPaths = places };
    }

    private static Dictionary<string, string> CreateMap()
        => new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Sounds, interface and places are not part of the picture. </summary>
    private static bool IsVisibleFile(string gamePath)
        => gamePath.StartsWith("chara", StringComparison.OrdinalIgnoreCase)
           && !gamePath.EndsWith(".scd", StringComparison.OrdinalIgnoreCase);

    /// <summary> Changes with the file, like its hash does, but without reading it. Null if there is no file. </summary>
    private static string? GetFileId(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return null;

        var text = string.Create(CultureInfo.InvariantCulture, $"{path.ToLowerInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
