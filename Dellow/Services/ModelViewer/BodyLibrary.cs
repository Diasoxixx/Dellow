using System.Text.RegularExpressions;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Enums;

namespace Dellow.Services.ModelViewer;

/// <summary> A part of a modded body that is on this computer. </summary>
/// <param name="Race"> The race that it is made for. </param>
/// <param name="Source"> Where it is from, to tell the user. </param>
/// <param name="Folder"> The snapshot or mod that has it. Parts of the same one fit together. </param>
/// <param name="ModName"> The name of the installed mod, or null if it is from a snapshot. </param>
internal sealed record StoredBody(EquipSlot Slot, GenderRace Race, string Source, string Folder, string FilePath, string? ModName);

/// <summary>
/// Finds modded bodies without gear. Snapshots only have the models that were in use, and under gear that is not the body. But
/// most characters use one of a few kinds of bodies, so another look or an installed mod often has the same one.
/// </summary>
public sealed partial class BodyLibrary(string snapshotPath, string workingDirectory, string modDirectory)
{
    private static readonly StoredFileSearch Files = new(BodyRegex(), "e0000_", "e0279_");

    private IReadOnlyList<StoredBody>? _bodies;

    /// <summary> The bodies for a slot. The ones of the own snapshot are first, then those of the others, and then mods. </summary>
    internal IEnumerable<StoredBody> Find(EquipSlot slot)
        => (_bodies ??= Search()).Where(body => body.Slot == slot);

    /// <summary> The bodies of the installed mods. </summary>
    internal IEnumerable<StoredBody> FindInstalled()
        => (_bodies ??= Search()).Where(body => body.ModName != null);

    private StoredBody[] Search()
        => Files.Find(snapshotPath, workingDirectory, modDirectory).Select(file =>
        {
            var (slot, race) = Parse(file.GamePath);
            return new StoredBody(slot, race, file.Source, file.Folder, file.FilePath, file.ModName);
        }).DistinctBy(body => (body.Slot, body.Race, body.FilePath.ToLowerInvariant())).ToArray();

    private static (EquipSlot Slot, GenderRace Race) Parse(string gamePath)
    {
        var groups = BodyRegex().Match(gamePath).Groups;
        return (groups["slot"].Value.ToLowerInvariant() switch
        {
            "top" => EquipSlot.Body,
            "glv" => EquipSlot.Hands,
            "dwn" => EquipSlot.Legs,
            _ => EquipSlot.Feet
        }, (GenderRace)ushort.Parse(groups["race"].Value, CultureInfo.InvariantCulture));
    }

    // The first set is what characters wear when they wear nothing. The Emperor's New gear cannot be seen, so body mods are in
    // both of them.
    [GeneratedRegex(@"^chara/equipment/e(?<set>0000|0279)/model/c(?<race>\d{4})e\k<set>_(?<slot>top|glv|dwn|sho)\.mdl$",
        RegexOptions.IgnoreCase)]
    private static partial Regex BodyRegex();
}
