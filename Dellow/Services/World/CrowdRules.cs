namespace Dellow.Services.World;

public enum CrowdMember
{
    Player,
    /// <summary> A pet or a chocobo that fights. It has its own place in the list, and says whom it belongs to. </summary>
    Pet,
    /// <summary> A minion, mount, or something like an umbrella. It always has the place after its owner. </summary>
    Follower
}

/// <param name="Index"> The place in the list of the game. </param>
/// <param name="IsWanted"> Whether there is a reason right now to see them. </param>
public readonly record struct CrowdEntry(int Index, nint Address, CrowdMember Member, uint EntityId, uint OwnerId, bool IsWanted);

/// <summary> Decides who of the people near is hidden. Knows nothing about the game. </summary>
public sealed class CrowdRules
{
    /// <summary> Someone who only clicks away for a moment would have to be loaded again each time. </summary>
    public const long StayMs = 5_000;

    private readonly Dictionary<uint, long> _lastWanted = [];
    private readonly HashSet<int> _hiddenPlaces = [];
    private readonly HashSet<uint> _hiddenPeople = [];

    /// <param name="entries"> Everyone near, without the own character. </param>
    /// <param name="hidden"> Gets those to hide, and is emptied before. </param>
    public void Choose(IReadOnlyList<CrowdEntry> entries, long now, HashSet<nint> hidden)
    {
        hidden.Clear();
        _hiddenPlaces.Clear();
        _hiddenPeople.Clear();
        foreach (var entry in entries)
        {
            if (entry.Member != CrowdMember.Player)
                continue;

            if (entry.IsWanted)
                _lastWanted[entry.EntityId] = now;
            else if (!_lastWanted.TryGetValue(entry.EntityId, out var last) || now - last >= StayMs)
            {
                _lastWanted.Remove(entry.EntityId);
                hidden.Add(entry.Address);
                _hiddenPlaces.Add(entry.Index);
                _hiddenPeople.Add(entry.EntityId);
            }
        }

        foreach (var entry in entries)
            if (entry.Member == CrowdMember.Follower && _hiddenPlaces.Contains(entry.Index - 1)
                || entry.Member == CrowdMember.Pet && _hiddenPeople.Contains(entry.OwnerId))
                hidden.Add(entry.Address);
    }

    public void Forget()
        => _lastWanted.Clear();
}
