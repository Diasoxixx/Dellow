using Penumbra.GameData.Enums;

namespace Dellow.Models;

/// <summary> What was last picked in the windows for race conversion and mix and match. </summary>
public sealed class RaceConversionSettings
{
    public SubRace Clan { get; set; } = SubRace.Raen;
    public bool Refine { get; set; } = true;

    /// <summary> Whether to load the new snapshot on the selected actor. </summary>
    public bool Load { get; set; }

    /// <summary> Whether to open the new snapshot in the 3D viewer. </summary>
    public bool Show { get; set; }
}
