using System.Diagnostics;
using System.Runtime.InteropServices;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.Effects;

/// <summary> Something to draw. </summary>
/// <param name="Shape"> Null for the points in <see cref="EffectPicture.Vertices"/>. </param>
/// <param name="First"> The first of the indices in <see cref="EffectPicture.Indices"/>. </param>
internal readonly record struct EffectDraw(EffectFile File, EffectParticle Particle, EffectModel? Shape, int First, int Count, Matrix4x4 World,
    Vector4 Color, float Age, Vector3 Random, int PictureNumber);

/// <summary> Everything that the effects look like from one side. </summary>
internal sealed class EffectPicture
{
    private static ReadOnlySpan<uint> QuadCorners
        => [0, 1, 2, 0, 2, 3];

    public readonly List<EffectVertex> Vertices = [];
    public readonly List<uint> Indices = [];
    public readonly List<EffectDraw> Draws = [];

    public void Clear()
    {
        Vertices.Clear();
        Indices.Clear();
        Draws.Clear();
    }

    public void AddQuad(in EffectVertex a, in EffectVertex b, in EffectVertex c, in EffectVertex d)
    {
        var first = (uint)Vertices.Count;
        Vertices.Add(a);
        Vertices.Add(b);
        Vertices.Add(c);
        Vertices.Add(d);
        foreach (var corner in QuadCorners)
            Indices.Add(first + corner);
    }
}

/// <summary> The effects of one animation. Reading them takes a while, and playing them does not change them. </summary>
internal sealed class EffectSet(IReadOnlyList<(ScheduledEffect Start, EffectFile File)> effects, BindPoints points, int targetCount, int missingCount)
{
    public IReadOnlyList<(ScheduledEffect Start, EffectFile File)> Effects { get; } = effects;
    public BindPoints Points { get; } = points;
    public int TargetCount { get; } = targetCount;
    public int MissingCount { get; } = missingCount;
}

/// <summary> Moves the effects of an animation. Works like the game in steps of a thirtieth of a second. </summary>
public sealed class EffectPlayer
{
    public const float PicturesPerSecond = 30f;
    // Everything before this is not worth waiting for after a jump.
    private const int MaximumSteps = 1800;
    // How far a jump is, in pictures. Anything less only means that the game was slow.
    private const int JumpLength = 20;
    // After a jump, the rest of the way is left for the next pictures. The game would stand still otherwise, and each time that
    // it does would be the next jump.
    private static readonly TimeSpan LongestCatchUp = TimeSpan.FromMilliseconds(8);
    // An animation without any movement still gets effects that take a moment to show.
    private const int StillTime = 45;

    private readonly EffectSet _set;
    private readonly List<EffectRun> _runs = [];
    private readonly EffectPicture _picture = new();
    private int _step = -1;
    private float _part;
    // For new random numbers in each round.
    private int _round;

    internal EffectPlayer(EffectSet set)
        => _set = set;

    public int EffectCount
        => _set.Effects.Count;

    public int TargetCount
        => _set.TargetCount;

    public int MissingCount
        => _set.MissingCount;

    /// <summary> How many particles there are now. </summary>
    public int ParticleCount
        => _runs.Sum(run => run.ParticleCount);

    /// <summary> Whether the effects are not at the moment of the animation yet, so that they need another update. </summary>
    public bool IsBehind { get; private set; }

    /// <summary> Shows the effects at a moment of the animation. </summary>
    /// <param name="time"> In seconds. </param>
    /// <param name="hasRepeated"> Whether the animation started again since the last time. </param>
    public void Update(ViewerPose pose, float time, float duration, bool hasRepeated)
    {
        var now = duration > 0f ? time * PicturesPerSecond : StillTime;
        var step = (int)MathF.Floor(now);
        _part = now - step;
        if (hasRepeated && _step >= 0)
        {
            // The rest of the last round.
            var last = (int)MathF.Floor(duration * PicturesPerSecond);
            if (last - _step > JumpLength || step > JumpLength)
            {
                Reset();
            }
            else
            {
                Advance(pose, last);
                ++_round;
                // What goes on forever does not start again, and the rest does.
                _runs.RemoveAll(run => !run.IsEndless);
                _step = -1;
            }
        }
        else if (step < _step)
        {
            Reset();
        }

        Advance(pose, step);
        foreach (var run in _runs)
            run.Place(pose, _part);
    }

    private void Reset()
    {
        _runs.Clear();
        _step = -1;
    }

    private void Advance(ViewerPose pose, int step)
    {
        var started = Stopwatch.GetTimestamp();
        var count = 0;
        for (_step = Math.Max(_step, step - MaximumSteps); _step < step;)
        {
            if (++count > JumpLength && Stopwatch.GetElapsedTime(started) > LongestCatchUp)
                break;

            ++_step;
            foreach (var run in _runs)
                run.Step(pose);
            foreach (var (number, (start, file)) in _set.Effects.Index())
            {
                if (start.Time != _step || _runs.Any(run => run.Number == number && run.IsEndless))
                    continue;

                var run = new EffectRun(file, start, _set.Points, number, new Random(number * 7919 + _round));
                _runs.Add(run);
                run.Step(pose);
            }
        }

        IsBehind = _step < step;
    }

    /// <summary> What it looks like from a camera. The same list is used again the next time. </summary>
    internal EffectPicture GetPicture(in ViewerCamera camera)
    {
        _picture.Clear();
        var backward = EffectMath.Normalize(camera.Position - camera.Target, Vector3.UnitZ);
        var right = EffectMath.Normalize(Vector3.Cross(Vector3.UnitY, backward), Vector3.UnitX);
        var view = EffectMath.FromAxes(right, Vector3.Cross(backward, right), backward);
        foreach (var run in _runs)
            run.Draw(_picture, view, camera.Position, _part);

        // What hides others comes first, then what is far away.
        var position = camera.Position;
        var draws = CollectionsMarshal.AsSpan(_picture.Draws);
        // Many are at the same place. They have to stay in their order, or they would flicker each time that another one appears.
        var orders = new (int, int, float, int)[draws.Length];
        for (var i = 0; i < orders.Length; ++i)
            orders[i] = (draws[i].Particle.HidesOthers ? 0 : 1, draws[i].Particle.Priority,
                -Vector3.DistanceSquared(draws[i].World.Translation, position), i);
        orders.AsSpan().Sort(draws);
        return _picture;
    }
}
