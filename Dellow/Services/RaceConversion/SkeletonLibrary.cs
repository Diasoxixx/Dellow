using System.Text.RegularExpressions;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.Services.RaceConversion;

/// <summary> A skeleton of a mod that is on this computer. </summary>
/// <param name="Source"> Where it is from, to tell the user. </param>
/// <param name="PhysicsPaths"> The files with its physics. A mod can have more than one to pick from. </param>
internal sealed record StoredSkeleton(SkeletonFile Skeleton, byte[] Data, string Source, IReadOnlyList<string> PhysicsPaths);

/// <summary>
/// Finds modded skeletons. Snapshots only have the one of the race that was saved, but most mods have one for every race. So
/// another look or an installed mod often has the right one.
/// </summary>
public sealed partial class SkeletonLibrary(string workingDirectory, string modDirectory)
{
    private static readonly StoredFileSearch Files = new(SkeletonRegex(), "/skeleton/base/b0001/");

    /// <summary> All different skeletons of a race. The ones that are broken are left out. </summary>
    internal IEnumerable<StoredSkeleton> Find(GenderRace race)
    {
        var code = race.ToRaceCode();
        var files = Files.Find(null, workingDirectory, modDirectory)
            .Where(file => SkeletonRegex().Match(file.GamePath).Groups["race"].Value == code).ToArray();
        // Many looks and mods have the same one.
        var known = new Dictionary<string, (StoredFile File, byte[] Data, HashSet<string> Folders)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(file => file.GamePath.EndsWith(".sklb", StringComparison.OrdinalIgnoreCase)))
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(file.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                PluginLog.Debug($"The skeleton '{file.FilePath}' could not be read: {ex.Message}");
                continue;
            }

            var hash = PluginUtil.GetFileHash(data);
            if (!known.TryGetValue(hash, out var same))
                known[hash] = same = (file, data, []);
            same.Folders.Add(file.Folder);
        }

        foreach (var (file, data, folders) in known.Values)
        {
            if (SkeletonFile.Read(data) is not { Bones.Count: > 0 } skeleton)
                continue;

            var physics = files.Where(other => folders.Contains(other.Folder)
                                               && other.GamePath.EndsWith(".phyb", StringComparison.OrdinalIgnoreCase)).ToArray();
            // Looks that were converted before can have the physics of their old race.
            if (Array.Exists(physics, other => other.ModName != null))
                physics = Array.FindAll(physics, other => other.ModName != null);
            yield return new StoredSkeleton(skeleton, data, file.Source, physics.Select(other => other.FilePath).ToArray());
        }
    }

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/skeleton/base/b0001/(skl_c\k<race>b0001\.sklb|phy_c\k<race>b0001\.phyb)$",
        RegexOptions.IgnoreCase)]
    private static partial Regex SkeletonRegex();
}
