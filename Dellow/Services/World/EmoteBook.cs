namespace Dellow.Services.World;

/// <param name="Icon"> The number of its picture in the game. </param>
public readonly record struct SeenEmote(uint Id, string Name, uint Icon);

public sealed class EmoteEntry(SeenTargeter person, SeenEmote emote, DateTime time)
{
    public SeenTargeter Person { get; internal set; } = person;
    public SeenEmote Emote { get; } = emote;
    public DateTime First { get; } = time;
    public DateTime Last { get; internal set; } = time;
    /// <summary> How often they used it, one soon after the other. </summary>
    public int Times { get; internal set; } = 1;
}

/// <summary> Remembers the emotes that others used on the own character, until the plugin is closed. Nothing is written to the disk. </summary>
public sealed class EmoteBook
{
    public const int MaximumEntries = 500;
    /// <summary> Someone who repeats an emote does not fill the whole list with it. </summary>
    private static readonly TimeSpan Repeat = TimeSpan.FromMinutes(1);
    /// <summary> The game can play the same one twice for one use. </summary>
    private static readonly TimeSpan Echo = TimeSpan.FromMilliseconds(300);

    private readonly List<EmoteEntry> _entries = [];

    /// <summary> The newest one is the last. </summary>
    public IReadOnlyList<EmoteEntry> Entries
        => _entries;

    /// <summary> Another number after each change. </summary>
    public int Version { get; private set; }

    public void Add(SeenTargeter person, SeenEmote emote, DateTime now)
    {
        var index = _entries.FindLastIndex(entry => entry.Emote.Id == emote.Id && entry.Person.Name == person.Name && entry.Person.World == person.World);
        if (index >= 0 && now - _entries[index].Last < Repeat)
        {
            var entry = _entries[index];
            if (now - entry.Last < Echo)
                return;

            (entry.Person, entry.Last) = (person, now);
            ++entry.Times;
            _entries.RemoveAt(index);
            _entries.Add(entry);
        }
        else
            _entries.Add(new EmoteEntry(person, emote, now));

        if (_entries.Count > MaximumEntries)
            _entries.RemoveAt(0);
        ++Version;
    }

    public void Remove(EmoteEntry entry)
    {
        if (_entries.Remove(entry))
            ++Version;
    }

    public void Clear()
    {
        _entries.Clear();
        ++Version;
    }
}
