namespace Dellow.Services.World;

/// <summary> Who stays visible while other players are hidden. </summary>
public sealed class CrowdSettings
{
    public bool KeepsTargeters { get; set; } = true;
    public bool KeepsSynced { get; set; } = true;
    public bool KeepsFriends { get; set; } = true;
    public bool KeepsFreeCompany { get; set; } = true;
    public bool KeepsParty { get; set; } = true;
    /// <summary> How long someone stays when there is no reason anymore, such as after they targeted someone else. </summary>
    public int StaySeconds { get; set => field = Math.Clamp(value, 0, 60); } = 5;
}
