using System.Text.RegularExpressions;
using Dellow.Features.Pmp;
using Dellow.Services.ModelViewer;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace Dellow.Services.Bodies;

/// <summary> Reads the body mods that are installed, so that gear for bodies that Dellow does not come with is recognized as well. </summary>
internal static partial class InstalledBodies
{
    // Some mods have hundreds of combinations.
    private const int MaximumPerPart = 12;
    private const int MaximumCount = 96;
    // Programs round the points when they save a model.
    private const float SameDistance = 0.0003f;
    private const float SmallestSameShare = 0.9f;
    private const float SmallestFamilyShare = 0.25f;

    /// <param name="known"> The bodies that already have a name. </param>
    public static List<KnownBody> Read(BodyLibrary library, IReadOnlyList<KnownBody> known, Lazy<PbdFile> deformers)
    {
        var result = new List<KnownBody>();
        var hashes = new HashSet<string>();
        foreach (var group in library.FindInstalled()
                     .Where(body => body.Race is not (GenderRace.LalafellMale or GenderRace.LalafellFemale))
                     .GroupBy(body => (body.Folder, body.Slot, IsFemale: body.Race.Split().Item1 == Gender.Female)))
            foreach (var stored in group.OrderByDescending(body => body.Race is GenderRace.MidlanderFemale or GenderRace.MidlanderMale)
                         .DistinctBy(body => body.FilePath, StringComparer.OrdinalIgnoreCase).Take(MaximumPerPart))
            {
                if (result.Count >= MaximumCount)
                    return result;

                try
                {
                    var content = File.ReadAllBytes(stored.FilePath);
                    if (hashes.Add(PluginUtil.GetFileHash(content))
                        && SnapshotModelReader.ReadBodyShape(new MdlFile(content), stored.ModName!, GetSize(stored), stored.ModName!, stored.Slot,
                            stored.Race, deformers) is { } body
                        && FindFamily(body, known.Concat(result)) is { } family)
                        result.Add(body with { Family = family });
                }
                catch (Exception ex)
                {
                    PluginLog.Verbose($"The body '{stored.FilePath}' was skipped: {ex.Message}");
                }
            }

        return result;
    }

    /// <summary> The body that it was made from, or null if it is one that is already known. </summary>
    private static string? FindFamily(KnownBody body, IEnumerable<KnownBody> known)
    {
        var family = body.Family;
        foreach (var other in known.Where(other => other.Slot == body.Slot && other.IsFemale == body.IsFemale))
        {
            var (share, distance) = BodyRecognizer.Compare(body.Points, other.Points);
            if (share >= SmallestSameShare && distance <= SameDistance)
                return null;
            if (share >= SmallestFamilyShare && distance <= BodyRecognizer.LargestAverageDistance)
                family = other.Family;
        }

        return family;
    }

    /// <summary> Creators put each size into a folder with its name. </summary>
    private static string GetSize(StoredBody body)
    {
        var names = Path.GetRelativePath(body.Folder, body.FilePath).Split('\\', '/');
        var name = names[..^1].LastOrDefault(name => !GameFolderRegex().IsMatch(name));
        if (!GameFileRegex().IsMatch(names[^1]))
            name = Path.GetFileNameWithoutExtension(names[^1]);
        return name ?? string.Empty;
    }

    [GeneratedRegex(@"^(chara|equipment|model|e\d{4}|files?|default|\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex GameFolderRegex();

    [GeneratedRegex(@"^c\d{4}e\d{4}_[a-z]{3}\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex GameFileRegex();
}
