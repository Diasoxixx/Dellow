using System.Diagnostics;
using System.Threading;

namespace Dellow.Services.RaceGames;

/// <summary> Drives the kart of the user. Has to be asked in every frame of the game. </summary>
public sealed class RaceDriver
{
    private const int FewestLead = 4;
    private const int MostLead = 40;
    private const long ItemIntervalMs = 100;
    /// <summary> An item that found no good moment is used anyway after this time, to make room. </summary>
    private const long LongestItemMs = 9_000;
    /// <summary> With such a lead over the next one, there is no need to hurry, in meters. That is about two seconds. </summary>
    private const float SafeLead = 8f;
    private const float LostLead = 5f;

    /// <summary>
    /// The gas this long before the start makes the kart shoot off, in seconds. Up to 0.3 is perfect. Like with a person, it is a bit
    /// different each time.
    /// </summary>
    private double _earlyGas = 0.17;

    private object? _races;
    private object? _car;
    private RaceSim? _sim;
    private RacePlanner? _planner;
    private float _trackLength;
    private RacePlan? _plan;
    private Task<RacePlan>? _planning;
    private CancellationTokenSource _stop = new();
    private double _planSteps = 6;
    private bool _wasBurning;
    private long _nextItem;
    private readonly long[] _itemSince = new long[2];
    private readonly RaceItem[] _items = new RaceItem[2];

    /// <summary> How many steps before the plan is used its making begins. Grows on a slow computer. </summary>
    internal int Lead
        => Math.Clamp((int)Math.Ceiling(_planSteps * 1.5) + 2, FewestLead, MostLead);

    /// <summary> Gives the wheel back. </summary>
    public void Stop()
    {
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        var races = _races;
        (_races, _car, _sim, _planner, _plan, _planning) = (null, null, null, null, null, null);
        if (races != null)
            SlappyRaceReader.Drive(races, null);
    }

    /// <exception cref="InvalidDataException"> The plugin works differently now. </exception>
    public void Drive(SlappyRace race)
    {
        if (race is not { Phase: RacePhase.Lights or RacePhase.Driving, Car: { } car })
        {
            if (_races != null)
                Stop();
            return;
        }

        if (!ReferenceEquals(car, _car))
        {
            // Another race, or another kart.
            Stop();
            _sim = new RaceSim(car);
            _trackLength = SlappyRaceReader.ReadTrackLength(race);
            _planner = new RacePlanner(_sim, _trackLength);
            (_races, _car) = (race.Races, car);
            _earlyGas = 0.08 + 0.16 * Random.Shared.NextDouble();
        }

        var state = _sim!.Read(car);
        TakePlan();
        if (race.Phase == RacePhase.Lights)
        {
            var left = race.Start - race.Clock;
            if (left < 0.7)
                StartPlan(_sim.Copy(car), 0, [], true);
            else
                _plan = null;
            SlappyRaceReader.Drive(race.Races!, new RaceControls(left < _earlyGas ? 1f : 0f, 0f, false, false));
            return;
        }

        var step = RacePlanner.StepOf(state);
        ChooseNitro(_plan?[step] is { BurnsNitro: true });
        SlappyRaceReader.Drive(race.Races!, _planner!.Correct(car, _plan?[step] ?? new RaceControls(1f, 0f, false, false)));
        if (_planning != null && Environment.TickCount64 < _nextItem)
            return;

        var things = SlappyRaceReader.ReadThings(race, state, _trackLength, out var threat);
        var rivals = SlappyRaceReader.ReadRivals(race, _trackLength);
        if (Environment.TickCount64 >= _nextItem)
        {
            _nextItem = Environment.TickCount64 + ItemIntervalMs;
            UseItems(race, state, rivals, threat);
        }

        if (_planning != null)
            return;

        ChooseStyle(state, rivals);
        foreach (var rival in rivals)
            things.Add(new RaceThing(rival.S, rival.Off, rival.Speed, 0.13f + 0.12f * rival.Size,
                // Somebody big is as bad as something on the road. The own kart gets through everybody when it is big.
                state.Big > 0 ? 0f : rival.Size > 1.3f && !state.Umbrella ? -3f : -0.5f, 0f, 1.5f));
        StartPlan(_sim.Copy(car), Lead, things, false);
    }

    /// <summary> Saves up a different amount for each time, and does not always use all of it. </summary>
    private void ChooseNitro(bool isBurning)
    {
        if (_wasBurning && !isBurning)
            (_planner!.LeastNitro, _planner.LeftNitro) = (0.35f + 0.35f * Random.Shared.NextSingle(), 0.02f + 0.2f * Random.Shared.NextSingle());
        _wasBurning = isBurning;
    }

    /// <summary> Drives gently with a safe lead, and as fast as possible otherwise. Only between two plans. </summary>
    private void ChooseStyle(RaceState state, RaceRival[] rivals)
    {
        var lead = rivals.Length == 0 ? float.MaxValue : state.Run - rivals.Max(rival => rival.Run);
        if (lead > SafeLead)
            _planner!.Style = RaceStyle.Calm;
        else if (lead < LostLead)
            _planner!.Style = RaceStyle.Pushing;
        // While no jump is on, so that the plan and the kart agree.
        if (!state.InAir)
            _planner!.TrickTime = 0.02f + 0.13f * Random.Shared.NextSingle();
    }

    private void StartPlan(object copy, int lead, List<RaceThing> things, bool isStart)
    {
        // At the start, nothing changes any more, so one plan is enough.
        if (_planning != null || isStart && _plan != null)
            return;

        var (sim, planner, current, earlyGas, token) = (_sim!, _planner!, _plan, _earlyGas, _stop.Token);
        _planning = Task.Run(() =>
        {
            var start = Stopwatch.GetTimestamp();
            for (var time = 0d; isStart && time < earlyGas; time += RaceSim.StepTime)
                sim.Step(copy, new RaceControls(1f, 0f, false, false), false);
            var plan = planner.Plan(copy, current, lead, things, token);
            if (!isStart)
                // The first ones take longer, until everything is compiled.
                _planSteps += 0.3 * (Math.Min(MostLead, Stopwatch.GetElapsedTime(start).TotalSeconds / RaceSim.StepTime) - _planSteps);
            return plan;
        }, token);
    }

    private void TakePlan()
    {
        if (_planning is not { IsCompleted: true } planning)
            return;

        _planning = null;
        if (planning.IsCompletedSuccessfully)
            _plan = planning.Result;
        else if (planning.Exception?.InnerException is { } exception)
            throw new InvalidDataException("No way could be found.", exception);
    }

    private void UseItems(SlappyRace race, RaceState state, RaceRival[] rivals, float? threat)
    {
        var (first, second) = SlappyRaceReader.ReadItems(race);
        var now = Environment.TickCount64;
        ReadOnlySpan<RaceItem> items = [first, second];
        for (var place = 0; place < items.Length; place++)
        {
            if (items[place] != _items[place])
                (_items[place], _itemSince[place]) = (items[place], now);
            if (items[place] == RaceItem.None || state.Spin > 0)
                continue;

            var isFull = items[1 - place] != RaceItem.None;
            if (!IsGoodMoment(items[place], isFull) && !(isFull && now - _itemSince[place] > LongestItemMs))
                continue;

            SlappyRaceReader.Use(race, place);
            // One at a time. The next look sees what has changed.
            return;
        }

        bool IsGoodMoment(RaceItem item, bool isFull)
            => item switch
            {
                RaceItem.Fizz => state is { Slide: 0, InAir: false, Boost: < 0.1f },
                RaceItem.Cake => state is { InAir: false, Boost: < 0.3f },
                RaceItem.Umbrella => !state.Umbrella && (threat < 1.2f || isFull),
                RaceItem.Soap => rivals.Any(rival => !rival.IsDone && AheadOf(rival) is < -0.4f and > -2.5f && Math.Abs(rival.Off - state.Off) < 0.3f),
                RaceItem.Cork => rivals.Any(rival => !rival.IsDone && AheadOf(rival) is > 0.5f and < 5.5f),
                _ => false
            };

        float AheadOf(RaceRival rival)
        {
            var ahead = rival.S - state.S;
            return ahead - _trackLength * MathF.Round(ahead / _trackLength);
        }
    }
}
