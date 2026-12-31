using Penumbra.GameData.Enums;

namespace Dellow.Models;

/// <summary> What was last picked in the windows for race conversion and mix and match. </summary>
public sealed class RaceConversionSettings
{
    public SubRace Clan { get; set; } = SubRace.Raen;
    public bool Refine { get; set; } = true;

    /// <summary> Whether to make a mod of the converted parts, instead of a whole look. </summary>
    public bool OnlyParts { get; set; }

    /// <summary> Whether such a mod goes straight into Penumbra if it is running, instead of into a file. </summary>
    public bool PartsIntoPenumbra { get; set; } = true;

    /// <summary> The other races that a mod of the parts is also for. </summary>
    public List<GenderRace> OtherRaces { get; set; } = [];

    /// <summary> Whether such a mod also has the original parts, for the race of the look. </summary>
    public bool KeepOriginalRace { get; set; }

    /// <summary> The gender to convert to, or null for the one of the look as long as none was picked. </summary>
    public bool? Female { get; set; }

    /// <summary> Whether to convert to the race that the own character has at that time. </summary>
    public bool FollowsCharacter { get; set; } = true;

    public bool Hair { get; set; } = true;
    public bool Tail { get; set; } = true;
    public bool Gear { get; set; } = true;
    public bool Accessories { get; set; } = true;
    public bool Animations { get; set; } = true;

    /// <summary> Whether the hair and tail of a Miqo'te keep their cat ears on other races. </summary>
    public bool KeepEars { get; set; } = true;

    /// <summary> Whether a whole converted look also becomes a mod in Penumbra. </summary>
    public bool AddToPenumbra { get; set; }

    /// <summary> Whether to load the new snapshot on the selected actor. </summary>
    public bool Load { get; set; }

    /// <summary> Whether to open the new snapshot in the 3D viewer. </summary>
    public bool Show { get; set; }
}
