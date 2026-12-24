using Lumina.Excel.Sheets;

namespace Dellow.Services.ModelViewer;

/// <summary> A place of the game that can be shown behind a character. </summary>
/// <param name="LevelPath"> The path of its files as the game lists it, such as ffxiv/sea_s1/twn/s1t1/level/s1t1. </param>
public sealed record SceneryPlace(string Name, string Group, string LevelPath);

/// <summary> Lists the places of the game. </summary>
public static class SceneryCatalog
{
    public const string CreationGroup = "Character creation";
    public const string CityGroup = "Cities";
    public const string InnGroup = "Inn rooms";
    public const string FieldGroup = "Outdoors";

    private const string CreationFolder = "/chr/";
    private const int MaximumCreationNumber = 9;

    private static readonly (string Group, string Folder)[] Groups =
        [(CreationGroup, CreationFolder), (CityGroup, "/twn/"), (InnGroup, "/inn/"), (FieldGroup, "/fld/")];

    /// <summary> By the path, because a place that was remembered comes without its group. </summary>
    internal static bool IsCreation(string levelPath)
        => levelPath.Contains(CreationFolder, StringComparison.OrdinalIgnoreCase);

    /// <summary> The places that exist, group by group. </summary>
    public static IReadOnlyList<SceneryPlace> Read()
    {
        var levels = Svc.Data.GetExcelSheet<TerritoryType>()
            .Select(row => (Level: row.Bg.ExtractText().Trim('/'), Name: row.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty))
            .Concat(Enumerable.Range(1, MaximumCreationNumber)
                .Select(i => (Level: $"ffxiv/zon_z1/chr/z1c{i}/level/z1c{i}", Name: string.Empty)))
            .Where(item => item.Level.Length > 0).ToArray();

        var result = new List<SceneryPlace>();
        foreach (var (group, folder) in Groups)
        {
            var names = new Dictionary<string, int>();
            foreach (var (level, places) in levels.Where(item => item.Level.Contains(folder, StringComparison.OrdinalIgnoreCase))
                         .GroupBy(item => item.Level, item => item.Name, StringComparer.OrdinalIgnoreCase)
                         .Select(item => (item.Key, item)))
            {
                var name = places.FirstOrDefault(name => name.Length > 0) ?? string.Empty;
                // Places without a name are for tests, other than the ones that nobody can visit.
                if (name.Length == 0 && group != CreationGroup || SceneryReader.GetObjectsPath(level) is not { } path
                                                               || !Svc.Data.FileExists(path))
                    continue;

                if (name.Length == 0)
                    name = CreationGroup;
                var number = names[name] = names.GetValueOrDefault(name) + 1;
                result.Add(new SceneryPlace(number > 1 || name == CreationGroup ? $"{name} {number}" : name, group, level));
            }
        }

        return result;
    }
}
