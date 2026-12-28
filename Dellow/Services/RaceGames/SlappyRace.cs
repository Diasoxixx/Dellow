using System.Collections;
using System.Reflection;
using static Dellow.Services.BoardGames.SlappyBoardReader;

namespace Dellow.Services.RaceGames;

public enum RacePhase
{
    /// <summary> The user sits in no kart. </summary>
    NoRace,
    /// <summary> The race has not begun yet, or it is over. </summary>
    Waiting,
    /// <summary> Everybody stands behind the line, and the lights count down. </summary>
    Lights,
    Driving,
    /// <summary> The user has finished, and others still drive. </summary>
    Finished
}

/// <summary> What a kart can carry. The numbers are those of the other plugin. </summary>
public enum RaceItem
{
    None = 0,
    /// <summary> Makes the kart faster for a moment. </summary>
    Fizz = 1,
    /// <summary> Stays on the road, and whoever drives into it spins. </summary>
    Soap = 2,
    /// <summary> Flies to the next kart ahead. </summary>
    Cork = 3,
    /// <summary> Keeps the next hit away. </summary>
    Umbrella = 4,
    /// <summary> Makes the kart big for a moment. Nothing stops it then. </summary>
    Cake = 5
}

/// <summary> A race with the kart of the user. All objects belong to the other plugin, so do not keep this. </summary>
/// <param name="Clock"> The time of the race, in seconds. </param>
/// <param name="Start"> When the lights go out. </param>
public sealed record SlappyRace(RacePhase Phase, object? Races = null, object? World = null, object? Car = null, int Kart = -1, double Clock = 0, double Start = 0);

/// <summary> Another kart in the race. </summary>
/// <param name="Run"> How far it has come since the start. </param>
public readonly record struct RaceRival(float S, float Off, float Run, float Speed, float Size, bool IsDone);

/// <summary>
/// Looks at the races of the plugin Slappy and Grabby, and holds the wheel for the user. It only does what somebody can do with the
/// keys: gas, steering, sliding, nitro and items. How the kart drives is still up to that plugin.
/// </summary>
public static class SlappyRaceReader
{
    private const BindingFlags AllMembers = Members | BindingFlags.Static;

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static SlappyRace Read(object plugin)
    {
        var races = Get<object>(Get<object>(plugin, "games"), "Races");
        if (Get<string>(races, "raceMine") is not { Length: > 0 } key || Get<IDictionary>(races, "raceLives")[key] is not { } live)
            return new SlappyRace(RacePhase.NoRace);

        var world = Get<object>(live, "World");
        var kart = Get<int>(world, "Mine");
        if (kart < 0 || Find(Get<Array>(world, "Karts").GetValue(kart)!, "Car") is not { } car)
            return new SlappyRace(RacePhase.NoRace);

        var told = Get<object>(world, "Told");
        var now = Get<double>(races, "RaceNow");
        var phase = Get<object>(told, "Phase").ToString() switch
        {
            _ when Get<bool>(car, "Done") => RacePhase.Finished,
            "Lights" or "Races" => Call<bool>(world, "Goes", now) ? RacePhase.Driving : RacePhase.Lights,
            _ => RacePhase.Waiting
        };
        return new SlappyRace(phase, races, world, car, kart, Call<double>(world, "Clock", now), Get<double>(told, "Start"));
    }

    /// <summary> Which place the user is on, and how many drive. </summary>
    public static (int Place, int Count) ReadPlace(SlappyRace race)
    {
        var order = Call<int[]>(race.World!, "Order");
        return (Array.IndexOf(order, race.Kart) + 1, order.Length);
    }

    public static float ReadTrackLength(SlappyRace race)
        => Get<float>(Get<object>(race.World!, "Track"), "Length");

    /// <summary> What the user carries in the two places for items. </summary>
    public static (RaceItem First, RaceItem Second) ReadItems(SlappyRace race)
    {
        var items = Get<Array>(race.World!, "Got");
        return ((RaceItem)Convert.ToInt32(items.GetValue(0)), (RaceItem)Convert.ToInt32(items.GetValue(1)));
    }

    public static RaceRival[] ReadRivals(SlappyRace race, float trackLength)
        => Get<Array>(race.World!, "Karts").Cast<object>().Where((kart, index) => index != race.Kart && Get<bool>(kart, "In"))
            .Select(kart => new RaceRival(Get<float>(kart, "S"), Get<float>(kart, "Off"), Get<int>(kart, "Lap") * trackLength + Get<float>(kart, "S"), Get<float>(kart, "Pace"), Get<float>(kart, "Size"), Get<bool>(kart, "Done"))).ToArray();

    /// <summary> What lies on the road and flies over it. The capsules only count if there is room for what is in them. </summary>
    /// <param name="threat"> In how many seconds something hits the user that flies after them, or null. </param>
    public static List<RaceThing> ReadThings(SlappyRace race, RaceState state, float trackLength, out float? threat)
    {
        var things = new List<RaceThing>();
        threat = null;
        var world = race.World!;
        if (Get<bool>(Get<object>(world, "Told"), "Things") && Get<bool>(world, "Room"))
        {
            var isBack = Get<double[]>(world, "BoxBack");
            foreach (var (index, (s, off)) in Get<(float S, float Off)[]>(Get<object>(world, "Track"), "Boxes").Index())
                things.Add(new RaceThing(s, off, 0f, 0.24f, 0.7f, (float)(isBack[index] - race.Clock), float.MaxValue));
        }

        foreach (var laid in Get<IEnumerable>(world, "Laid"))
        {
            var age = race.Clock - Get<double>(laid, "Born");
            var left = Get<float>(laid, "Life") - (float)age;
            // An own one does nothing at first.
            var from = Get<int>(laid, "By") == race.Kart ? 0.7f - (float)age : 0f;
            if (Get<bool>(laid, "Gone") || left <= 0)
                continue;

            var isCork = (RaceItem)Convert.ToInt32(Find(laid, "What")) == RaceItem.Cork;
            var (s, off) = Call<(float, float)>(laid, "Where", world, race.Clock);
            things.Add(new RaceThing(s, off, isCork ? 6.5f : 0f, 0.25f, state.Umbrella || state.Big > 0 ? 0f : -3f, from, left));
            if (!isCork || Get<int>(laid, "To") != race.Kart)
                continue;

            var gap = state.S - s;
            gap -= trackLength * MathF.Floor(gap / trackLength);
            var time = gap / Math.Max(1f, 6.5f - state.Along);
            if (time < left && !(time > threat))
                threat = time;
        }

        return things;
    }

    /// <summary> Takes the wheel, or gives it back to the user with null. </summary>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static void Drive(object races, RaceControls? controls)
    {
        var field = races.GetType().GetField("raceTestInput", Members) ?? throw new InvalidDataException("The races have no wheel that can be held.");
        if (controls is not { } wanted)
        {
            field.SetValue(races, null);
            return;
        }

        var type = Nullable.GetUnderlyingType(field.FieldType) ?? throw new InvalidDataException("The wheel is of another kind.");
        var input = Activator.CreateInstance(type)!;
        Set(input, "Gas", wanted.Gas);
        Set(input, "Steer", wanted.Steer);
        Set(input, "Slide", wanted.Slides);
        Set(input, "Nitro", wanted.BurnsNitro);
        field.SetValue(races, input);
    }

    /// <summary> As if the key for this item was pressed. </summary>
    /// <param name="place"> 0 or 1. </param>
    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public static void Use(SlappyRace race, int place)
        => Get<bool[]>(race.Races!, "raceUse")[place] = true;

    private static T Call<T>(object owner, string name, params object[] arguments)
    {
        var method = owner.GetType().GetMethod(name, AllMembers, [.. arguments.Select(argument => argument.GetType())])
                     ?? throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");
        return method.Invoke(owner, arguments) is T value ? value : throw new InvalidDataException($"{name} of {owner.GetType().Name} is of another kind.");
    }

    private static void Set(object owner, string name, object value)
    {
        var field = owner.GetType().GetField(name, Members);
        if (field == null || field.FieldType != value.GetType())
            throw new InvalidDataException($"{owner.GetType().Name} has no {name} of the expected kind.");
        field.SetValue(owner, value);
    }
}
