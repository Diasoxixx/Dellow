namespace Dellow.Services.World;

/// <param name="EntityId"> Only belongs to them as long as they are near. </param>
public readonly record struct SeenTargeter(string Name, string World, ulong ContentId, uint EntityId);

public sealed class TargeterEntry(SeenTargeter person, DateTime time)
{
    public SeenTargeter Person { get; internal set; } = person;
    public DateTime First { get; } = time;
    /// <summary> When they last had the own character as their target. </summary>
    public DateTime Last { get; internal set; } = time;
    /// <summary> How often they started to. </summary>
    public int Times { get; internal set; } = 1;
    public bool IsTargeting { get; internal set; } = true;
}

/// <summary> Remembers who targeted the own character, until Dellow is closed. Nothing is written to the disk. </summary>
public sealed class TargeterBook
{
    public const int MaximumEntries = 300;

    private readonly Dictionary<(string Name, string World), TargeterEntry> _entries = [];

    public IReadOnlyCollection<TargeterEntry> Entries
        => _entries.Values;

    /// <summary> Another number after someone came, left, or started or stopped to target. </summary>
    public int Version { get; private set; }

    /// <param name="seen"> Everyone who targets the own character right now. </param>
    public void Update(IReadOnlyList<SeenTargeter> seen, DateTime now)
    {
        foreach (var person in seen)
        {
            if (!_entries.TryGetValue((person.Name, person.World), out var entry))
            {
                _entries[(person.Name, person.World)] = new TargeterEntry(person, now);
                ++Version;
                continue;
            }

            if (!entry.IsTargeting)
            {
                ++entry.Times;
                ++Version;
            }

            (entry.Person, entry.Last, entry.IsTargeting) = (person, now, true);
        }

        foreach (var entry in _entries.Values)
            if (entry.IsTargeting && entry.Last != now)
            {
                entry.IsTargeting = false;
                ++Version;
            }

        while (_entries.Count > MaximumEntries)
            Remove(_entries.Values.MinBy(entry => entry.Last)!);
    }

    public void Remove(TargeterEntry entry)
    {
        if (_entries.Remove((entry.Person.Name, entry.Person.World)))
            ++Version;
    }

    public void Clear()
    {
        _entries.Clear();
        ++Version;
    }
}
