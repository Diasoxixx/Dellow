using System.Threading;

namespace Dellow.Services.RaceGames;

/// <summary> Something on the road at the moment of the plan. </summary>
/// <param name="Speed"> How fast it goes along the road. </param>
/// <param name="Reach"> How near is too near, along the road and across it. </param>
/// <param name="Value"> What it is worth to touch it, in meters. Below 0 for something bad. </param>
/// <param name="From"> From when on it is there, in seconds from now. </param>
/// <param name="Until"> How long it is there. </param>
public readonly record struct RaceThing(float S, float Off, float Speed, float Reach, float Value, float From, float Until);

/// <summary> The controls for the next steps. </summary>
/// <param name="Start"> The number of the first step, see <see cref="RacePlanner.StepOf"/>. </param>
public sealed record RacePlan(long Start, RaceControls[] Steps)
{
    /// <summary> Null if it does not know anything about this step. </summary>
    public RaceControls? this[long step]
        => step >= Start && step < Start + Steps.Length ? Steps[step - Start] : null;
}

/// <summary> What the driver does not like, in meters that it would rather lose. </summary>
/// <param name="Grass"> For every moment beside the road. </param>
/// <param name="Slide"> For each slide that is begun. </param>
/// <param name="Steering"> For turning the wheel all the way from the middle. </param>
/// <param name="Boost"> For every moment with fire behind the kart, except from nitro. Every slide brings some. </param>
public sealed record RaceStyle(float Grass, float Slide, float Steering, float Boost)
{
    /// <summary> For a safe lead: slides only in real bends, and turns the wheel gently. </summary>
    public static readonly RaceStyle Calm = new(0.3f, 0.6f, 0.08f, 0.2f);
    /// <summary> As fast as it goes on the road. </summary>
    public static readonly RaceStyle Pushing = new(0.3f, 0.15f, 0.03f, 0f);
}

/// <summary>
/// Finds the fastest way for the next two seconds. It tries many ways to steer, slide and burn nitro with the rules of the game,
/// keeps the best ones after every moment, and goes on from there.
/// </summary>
public sealed class RacePlanner(RaceSim sim, float trackLength)
{
    /// <summary> How many steps the wheel stays the same. </summary>
    private const int ActionSteps = 9;
    private const int ActionCount = 14;
    private const int KeptWays = 22;
    /// <summary> In meters, for letting go of nitro too early. Without this, it would come in many short bursts. </summary>
    private const float NitroBreak = 0.5f;
    /// <summary> Half as wide as a kart: closer to the edge, its wheels are on the grass. </summary>
    private const float KartHalf = 0.07f;

    private static readonly RaceControls[] Actions =
    [
        .. new[] { -1f, -0.6f, -0.3f, -0.1f, 0f, 0.1f, 0.3f, 0.6f, 1f }.Select(steer => new RaceControls(1f, steer, false, false)),
        .. new[] { -1f, -0.5f, 0f, 0.5f, 1f }.Select(steer => new RaceControls(1f, steer, true, false)),
        .. new[] { -0.6f, -0.2f, 0f, 0.2f, 0.6f }.Select(steer => new RaceControls(1f, steer, false, true))
    ];

    private sealed record Way(object Car, RaceState State, Way? Before, RaceControls Action, float Found, float Value);

    public static long StepOf(RaceState state)
        => (long)Math.Round(state.Time / RaceSim.StepTime);

    public RaceStyle Style { get; set; } = RaceStyle.Pushing;

    /// <summary> How full the tank has to be before nitro is begun, from 0 to 1. </summary>
    public float LeastNitro { get; set; } = 0.5f;

    /// <summary> With so little left, it may let go of nitro. </summary>
    public float LeftNitro { get; set; } = 0.1f;

    /// <summary> How long before the highest point of a jump the trick is done, in seconds. Up to 0.2 is perfect. </summary>
    public float TrickTime { get; set; } = 0.05f;

    /// <summary> A jump needs the key at the right moment, whatever else is done. </summary>
    public RaceControls Correct(object car, RaceControls controls)
    {
        var toTop = sim.ReadTop(car);
        return float.IsNaN(toTop) ? controls : controls with { Slides = toTop < TrickTime };
    }

    /// <param name="car"> A copy that belongs to this plan. </param>
    /// <param name="current"> What is done until this plan is ready. </param>
    /// <param name="lead"> How many steps that takes. </param>
    /// <exception cref="OperationCanceledException" />
    public RacePlan Plan(object car, RacePlan? current, int lead, IReadOnlyList<RaceThing> things, CancellationToken token)
    {
        var start = StepOf(sim.Read(car));
        var steps = new List<RaceControls>();
        for (var step = 0; step < lead; step++)
        {
            var controls = Correct(car, current?[start + step] ?? new RaceControls(1f, 0f, false, false));
            sim.Step(car, controls, true);
            steps.Add(controls);
        }

        List<Way> ways = [new Way(car, sim.Read(car), null, steps.Count > 0 ? steps[^1] : default, 0f, 0f)];
        for (var count = 0; count < ActionCount; count++)
        {
            token.ThrowIfCancellationRequested();
            var next = new Dictionary<(int, int, int, int), Way>();
            foreach (var way in ways)
                foreach (var action in Actions)
                {
                    // Once it burns, it is held.
                    if (action.BurnsNitro && way.State.Nitro < (way.Action.BurnsNitro ? 0.01f : LeastNitro))
                        continue;

                    var found = Follow(way, action, lead + count * ActionSteps, things);
                    // Ways that are nearly the same now need only the better one.
                    var state = found.State;
                    var key = ((int)MathF.Round(state.S * 7f), (int)MathF.Round(state.Off * 14f), (int)MathF.Round(state.Yaw * 9f), state.Slide * 4 + (int)(state.Charge * 2.4f) + (state.InAir ? 100 : 0));
                    if (!next.TryGetValue(key, out var other) || other.Value < found.Value)
                        next[key] = found;
                }

            ways = [.. next.Values.OrderByDescending(way => way.Value).Take(KeptWays)];
        }

        var actions = new Stack<Way>();
        for (var way = ways[0]; way.Before != null; way = way.Before)
            actions.Push(way);
        foreach (var way in actions)
            steps.AddRange(Enumerable.Repeat(way.Action, ActionSteps));
        return new RacePlan(start, [.. steps]);
    }

    private Way Follow(Way way, RaceControls action, int stepsBefore, IReadOnlyList<RaceThing> things)
    {
        var car = sim.Copy(way.Car);
        var found = way.Found;
        for (var step = 0; step < ActionSteps; step++)
        {
            sim.Step(car, Correct(car, action), true);
            if (step % 3 != 2)
                continue;

            var now = sim.Read(car);
            found += FindThings(now, (stepsBefore + step) * RaceSim.StepTime, things);
            if (now.Boost > 0 && !action.BurnsNitro)
                found -= Style.Boost;
            var outside = Math.Abs(now.Off) + KartHalf - now.Half;
            if (outside > 0 && now.Ramp < 0)
                found -= Style.Grass * Math.Clamp(outside / KartHalf, 0f, 2f);
        }

        var state = sim.Read(car);
        if (action.Slides && !way.Action.Slides)
            found -= Style.Slide;
        if (way.Action.BurnsNitro && !action.BurnsNitro && way.State.Nitro > LeftNitro)
            found -= NitroBreak;
        // Much on one side and then on the other looks nervous, and nobody can do it for long.
        found -= Style.Steering * Math.Abs(action.Steer - way.Action.Steer);
        return new Way(car, state, way, action, found, found + ValueOf(state));
    }

    private float FindThings(RaceState state, float time, IReadOnlyList<RaceThing> things)
    {
        var value = 0f;
        foreach (var thing in things)
        {
            if (time < thing.From || time > thing.Until)
                continue;

            var along = thing.S + thing.Speed * time - state.S;
            along -= trackLength * MathF.Round(along / trackLength);
            var aside = thing.Off - state.Off;
            var near = (along * along + aside * aside) / (thing.Reach * thing.Reach);
            if (near < 1f)
                value += thing.Value * (1f - near);
        }

        return value;
    }

    /// <summary> How far the kart has come, and how far it will still come with what it has. </summary>
    private float ValueOf(RaceState state)
    {
        var left = state.Laps * trackLength - state.Run;
        // Nothing is saved for after the race.
        var later = Math.Clamp(left / (3f * state.Top), 0f, 1f);
        var boost = 0.36f * state.Top;
        var charge = state.Slide == 0 ? 0f : state.Charge switch { > 1.7f => 1.5f, > 1f => 0.9f, > 0.42f => 0.4f, _ => 0f } + 0.15f * state.Charge;
        return state.Run + later * (boost * (state.Boost + charge) + 0.8f * state.Top * state.Nitro) + 0.22f * (state.Along - state.Top) - state.Top * MathF.Max(0f, state.Spin);
    }
}
