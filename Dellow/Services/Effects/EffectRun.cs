using Dellow.Services.ModelViewer;

namespace Dellow.Services.Effects;

/// <summary> An effect that has started. </summary>
internal sealed class EffectRun
{
    // More than any effect that was seen, so that a damaged one cannot stop the game.
    private const int MaximumParticles = 1500;
    private const int MaximumEmitters = 400;
    private const int MaximumDepth = 8;
    private const int MaximumSparks = 400;
    private const int MaximumTrail = 64;
    private const int RingParts = 48;
    // Where someone would stand that an emote is for, in meters.
    private const float TargetDistance = 2f;

    /// <summary> What an emitter stays with. </summary>
    private sealed class Holder(EffectBinder? binder)
    {
        private int _age;
        private Matrix4x4? _start;
        private Matrix4x4? _end;

        public Matrix4x4 Matrix { get; private set; } = Matrix4x4.Identity;

        public void Update(EffectRun run, ViewerPose pose, bool isStep)
        {
            var place = Matrix4x4.Identity;
            if (binder is { Start: { } start })
            {
                place = Follow(ref _start, start);
                if (binder.Kind != 0 && binder.End is { } end)
                    place.Translation = Vector3.Lerp(place.Translation, Follow(ref _end, end).Translation,
                        Math.Clamp(binder.Progress?.GetNumber(_age) ?? 0f, 0f, 1f));
            }

            Matrix = run._root * place;
            if (isStep)
                ++_age;
            return;

            Matrix4x4 Follow(ref Matrix4x4? matrix, EffectAnchor anchor)
            {
                if (matrix == null || anchor.Follows || _age < anchor.FollowTime)
                    matrix = run.GetAnchor(pose, anchor, _age);
                return matrix.Value;
            }
        }
    }

    private sealed class Emitter
    {
        public required EffectEmitter Data;
        public required Holder Holder;
        public required Emitter? Parent;
        // How it is tied to its parent.
        public required EffectSource? Source;
        public required int Depth;
        public required float Life;
        public required Vector3 ScaleRandom;
        public required Vector3 TurnRandom;
        public required Vector3 PlaceRandom;
        public required Vector4 ColorRandom;
        public required int[] Made;
        public Matrix4x4 Birth = Matrix4x4.Identity;
        public Vector4 BirthColor = Vector4.One;
        // Where on its parent it started.
        public Matrix4x4 Offset = Matrix4x4.Identity;
        public Vector3 Moved;
        public Vector3 Speed;
        public Matrix4x4 World = Matrix4x4.Identity;
        public Vector4 Color = Vector4.One;
        public int Age;
        public float NextTime;
        // Without an end, it stops with what made it.
        public bool IsOver;
        public int? End;
    }

    private struct Spark
    {
        public Vector3 Place;
        public Vector3 Speed;
        public float Age;
        public float Size;
        public float Turn;
        public float TurnSpeed;
        public int Picture;
    }

    private sealed class Particle
    {
        public required EffectParticle Data;
        public required Emitter Emitter;
        public required EffectSource Source;
        public required float Life;
        public required Vector3 ScaleRandom;
        public required Vector3 TurnRandom;
        public required Vector3 PlaceRandom;
        public required Vector4 ColorRandom;
        public required Vector3 UvRandom;
        public required int PictureNumber;
        public required int ModelNumber;
        public required Matrix4x4 Birth;
        public required Vector4 BirthColor;
        public required Matrix4x4 Offset;
        public Vector3 Moved;
        public Vector3 Speed;
        public int Age;
        public Matrix4x4 World;
        public Vector4 Color;
        public Vector3 LastPlace;
        public Vector3 Direction = Vector3.UnitY;
        public List<Spark>? Sparks;
        public int NextSparks;
        public List<Vector3>? Trail;
    }

    /// <summary> A timeline that runs. </summary>
    private sealed class Clock(EffectTimeline timeline, int start)
    {
        public readonly EffectTimeline Timeline = timeline;
        public int Time = -start - 1;
        public readonly List<(EffectTimelineItem Item, Emitter Emitter)> Emitters = [];
    }

    private readonly EffectFile _file;
    private readonly ScheduledEffect _start;
    private readonly BindPoints _points;
    private readonly Random _random;
    private readonly Matrix4x4 _root;
    private readonly List<Clock> _clocks;
    private readonly List<Holder> _holders = [];
    private readonly List<Emitter> _emitters = [];
    private readonly List<Particle> _particles = [];

    public EffectRun(EffectFile file, ScheduledEffect start, BindPoints points, int number, Random random)
    {
        (_file, _start, _points, Number, _random) = (file, start, points, number, random);
        _root = file.Root * Matrix4x4.CreateScale(start.Scale) * EffectMath.Turn(start.Turn, 0) * Matrix4x4.CreateTranslation(start.Place);
        _clocks = file.Starts.Where(item => item.Timeline >= 0 && item.Timeline < file.Timelines.Count)
            .Select(item => new Clock(file.Timelines[item.Timeline], item.Start)).ToList();
        IsEndless = file.IsEndless;
    }

    /// <summary> Which effect of the animation it is. </summary>
    public int Number { get; }

    public bool IsEndless { get; }

    public int ParticleCount
        => _particles.Count;

    /// <summary> Goes on by one picture. </summary>
    public void Step(ViewerPose pose)
    {
        foreach (var clock in _clocks)
            Step(clock, pose);
        foreach (var holder in _holders)
            holder.Update(this, pose, true);
        // New ones are added at the end while this runs, and they also get their first step.
        for (var i = 0; i < _emitters.Count; ++i)
            Step(_emitters[i]);
        foreach (var particle in _particles)
            Step(particle);
        // Emitters stay as long as something needs them.
        _particles.RemoveAll(IsOver);
        if (_emitters.Count > 0)
        {
            var needed = new HashSet<Emitter>(ReferenceEqualityComparer.Instance);
            foreach (var emitter in _emitters.Where(emitter => !emitter.IsOver).Concat(_particles.Select(particle => particle.Emitter)))
                for (var item = emitter; item != null && needed.Add(item); item = item.Parent)
                { }

            _emitters.RemoveAll(emitter => !needed.Contains(emitter));
        }

        // Timelines that start over make new ones each time, and would get slower and slower.
        if (_holders.Count > 0)
        {
            var used = _emitters.Select(emitter => emitter.Holder).ToHashSet<Holder>(ReferenceEqualityComparer.Instance);
            _holders.RemoveAll(holder => !used.Contains(holder));
        }
    }

    private static bool IsOver(Particle particle)
        => particle.Life >= 0f ? particle.Age >= particle.Life : particle.Emitter.IsOver;

    /// <summary> Puts everything at its place in between two pictures. </summary>
    public void Place(ViewerPose pose, float part)
    {
        foreach (var holder in _holders)
            holder.Update(this, pose, false);
        foreach (var emitter in _emitters)
            Place(emitter, part - 1f);
        foreach (var particle in _particles)
            Place(particle, part - 1f);
    }

    private void Step(Clock clock, ViewerPose pose)
    {
        ++clock.Time;
        var loop = clock.Timeline.Loop;
        if (loop.End > loop.Start && clock.Time >= loop.End)
        {
            clock.Time = loop.Start;
            foreach (var (_, emitter) in clock.Emitters)
                emitter.End ??= emitter.Age;
            clock.Emitters.Clear();
        }

        foreach (var item in clock.Timeline.Items)
            if (item.Start == clock.Time && item.Emitter >= 0 && item.Emitter < _file.Emitters.Count)
            {
                var binder = _file.GetBinder(clock.Timeline, item);
                // Nobody is there for it.
                if (binder is { Start.IsTarget: true })
                    continue;

                var holder = new Holder(binder);
                holder.Update(this, pose, false);
                _holders.Add(holder);
                if (AddEmitter(_file.Emitters[item.Emitter], holder, null, null, 0) is not { } emitter)
                    continue;

                if (item.End >= 0)
                    emitter.End = Math.Max(item.End - item.Start, 1);
                clock.Emitters.Add((item, emitter));
            }
    }

    private Matrix4x4 GetAnchor(ViewerPose pose, EffectAnchor anchor, int age)
    {
        var offset = Matrix4x4.CreateTranslation(anchor.Offset.Get(age, Vector3.Zero));
        var target = Matrix4x4.CreateRotationY(MathF.PI) * Matrix4x4.CreateTranslation(0f, 0f, TargetDistance);
        var point = anchor.Place switch
        {
            BindPlace.Origin or BindPlace.Circle => Matrix4x4.Identity,
            BindPlace.Ground => Matrix4x4.CreateTranslation(_points.Get(pose, anchor.Point, anchor.Bone).Translation with { Y = 0f }),
            _ => _points.Get(pose, anchor.Point, anchor.Bone)
        };
        return offset * (anchor.IsTarget ? point * target : point);
    }

    private Vector3 GetRandom()
        => new(GetRandomNumber(), GetRandomNumber(), GetRandomNumber());

    private float GetRandomNumber()
        => _random.NextSingle() * 2f - 1f;

    private Emitter? AddEmitter(EffectEmitter data, Holder holder, Emitter? parent, EffectSource? source, int depth)
    {
        if (_emitters.Count >= MaximumEmitters || depth > MaximumDepth)
            return null;

        var emitter = new Emitter
        {
            Data = data, Holder = holder, Parent = parent, Source = source, Depth = depth, Life = (source?.Life ?? data.Life).Get(GetRandomNumber()),
            ScaleRandom = GetRandom(), TurnRandom = GetRandom(), PlaceRandom = GetRandom(), ColorRandom = new Vector4(GetRandom(), GetRandomNumber()),
            Made = new int[data.Sources.Length]
        };
        if (parent != null)
        {
            (emitter.Birth, emitter.BirthColor) = (parent.World, parent.Color);
            (emitter.Offset, emitter.Speed) = GetStart(parent);
        }

        _emitters.Add(emitter);
        return emitter;
    }

    /// <summary> Where on an emitter something new is, and how it moves, for the shapes that emitters can have. </summary>
    private (Matrix4x4 Offset, Vector3 Speed) GetStart(Emitter emitter)
    {
        var data = emitter.Data;
        var time = data.Loop.GetTime(emitter.Age);
        var (place, direction) = (Vector3.Zero, Vector3.UnitY);
        switch (data.Kind)
        {
            case 1 or 2: // A cone.
                direction = EffectMath.Normalize(new Vector3(GetRandomNumber() * 0.5f, 1f, GetRandomNumber() * 0.5f), Vector3.UnitY);
                break;
            case 3: // A ball.
                direction = EffectMath.Normalize(GetRandom(), Vector3.UnitY);
                place = direction * (data.Radius?.GetNumber(time) ?? 0f);
                break;
            case 4: // A tube.
                var angle = GetRandomNumber() * MathF.PI;
                direction = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
                place = direction * (data.Radius?.GetNumber(time) ?? 0f)
                        + Vector3.UnitY * _random.NextSingle() * (data.Length?.GetNumber(time) ?? 0f);
                break;
            case 5 when data.Model >= 0 && data.Model < _file.Models.Count:
                var model = _file.Models[data.Model];
                if (model.Points.Length > 0)
                    (place, direction) = model.Points[_random.Next(model.Points.Length)];
                else if (model.Vertices.Length > 0 && model.Vertices[_random.Next(model.Vertices.Length)] is var vertex)
                    (place, direction) = (vertex.Position, vertex.Normal);
                break;
        }

        var speed = (data.Speed?.GetNumber(time) ?? 0f) + (data.RandomSpeed?.GetRandom(time, GetRandomNumber()) ?? 0f);
        if (speed == 0f)
            return (Matrix4x4.CreateTranslation(place), Vector3.Zero);

        return (Matrix4x4.CreateTranslation(place),
            Vector3.TransformNormal(EffectMath.Normalize(direction, Vector3.UnitY) * speed, emitter.World));
    }

    private void Step(Emitter emitter)
    {
        ++emitter.Age;
        emitter.Moved += emitter.Speed;
        Place(emitter, -1f);
        var age = emitter.Age - 1;
        if (emitter.End is { } end && age >= end || emitter.Life >= 0f && age >= emitter.Life || emitter.Parent?.IsOver == true && emitter.Life < 0f)
            emitter.IsOver = true;
        if (emitter.IsOver || age < emitter.NextTime)
            return;

        var data = emitter.Data;
        var time = data.Loop.GetTime(age);
        emitter.NextTime = age + Math.Max((data.Interval?.GetNumber(time) ?? 1f) + (data.RandomInterval?.GetRandom(time, GetRandomNumber()) ?? 0f), 1f);
        var count = (int)MathF.Round(data.Count?.GetNumber(time) ?? 1f);
        if (count <= 0)
            return;

        foreach (var (number, source) in Choose(data.Sources))
        {
            if (source.Times > 0 && emitter.Made[number] >= source.Times)
                continue;
            // It is late, so the emitter comes back for it.
            if (age < source.Delay)
            {
                emitter.NextTime = Math.Min(emitter.NextTime, source.Delay);
                continue;
            }

            ++emitter.Made[number];
            // More than one at once would only be needed for the first ones. A damaged file can ask for billions.
            var total = Math.Min((source.Times > 0 ? 1L : count) * source.Count, MaximumParticles);
            for (var i = 0; i < total; ++i)
                if (source.IsEmitter)
                {
                    if (source.Target < _file.Emitters.Count)
                        AddEmitter(_file.Emitters[source.Target], emitter.Holder, emitter, source, emitter.Depth + 1);
                }
                else if (source.Target < _file.Particles.Count)
                {
                    AddParticle(_file.Particles[source.Target], emitter, source);
                }
        }
    }

    /// <summary> Leaves out what is not there by chance. </summary>
    /// <remarks> Files that show one of several things have chances of 1/3, 1/2 and 1 for them, so the first hit is the only one. </remarks>
    private IEnumerable<(int Number, EffectSource Source)> Choose(EffectSource[] sources)
    {
        for (var i = 0; i < sources.Length; ++i)
        {
            var count = GetChoiceCount(sources, i);
            if (count > 1)
            {
                var chosen = i + _random.Next(count);
                yield return (chosen, sources[chosen]);
                i += count - 1;
            }
            else if (sources[i].Chance >= 100 || _random.Next(100) < sources[i].Chance)
            {
                yield return (i, sources[i]);
            }
        }
    }

    private static int GetChoiceCount(EffectSource[] sources, int start)
    {
        if (sources[start].Chance is >= 100 or <= 0)
            return 1;

        var count = (int)MathF.Round(100f / sources[start].Chance);
        if (start + count > sources.Length)
            return 1;

        for (var i = 0; i < count; ++i)
            if (Math.Abs(sources[start + i].Chance - 100f / (count - i)) > 1.01f)
                return 1;
        return count;
    }

    private void AddParticle(EffectParticle data, Emitter emitter, EffectSource source)
    {
        if (_particles.Count >= MaximumParticles || !IsShown(data))
            return;

        var (offset, speed) = GetStart(emitter);
        var particle = new Particle
        {
            Data = data, Emitter = emitter, Source = source, Life = (source.Life ?? data.Life).Get(GetRandomNumber()),
            ScaleRandom = GetRandom(), TurnRandom = GetRandom(), PlaceRandom = GetRandom(), ColorRandom = new Vector4(GetRandom(), GetRandomNumber()),
            UvRandom = GetRandom(), PictureNumber = _random.Next(1024), ModelNumber = _random.Next(1024), Birth = emitter.World,
            BirthColor = emitter.Color, Offset = offset, Speed = speed
        };
        if (data.Sparks != null)
            particle.Sparks = [];
        if (data.Trail != null)
            particle.Trail = [];
        _particles.Add(particle);
    }

    private static bool IsShown(EffectParticle data)
        => data.Kind switch
        {
            ParticleKind.Sparks => data.Sparks != null,
            ParticleKind.Model or ParticleKind.LitModel => data.Models.Length > 0,
            ParticleKind.Ring => data.Ring != null,
            ParticleKind.Trail => data.Trail != null,
            ParticleKind.Picture or ParticleKind.Blades or ParticleKind.OnGround or ParticleKind.RingOnGround => true,
            _ => false
        };

    private void Step(Particle particle)
    {
        ++particle.Age;
        var data = particle.Data;
        var time = data.Loop.GetTime(particle.Age - 1);
        if (particle.Age > 1)
        {
            if (data.Gravity is { } gravity)
                particle.Speed.Y += gravity.GetNumber(time);
            if (data.Slowdown is { } slowdown)
                particle.Speed *= Math.Clamp(slowdown.GetNumber(time), 0f, 2f);
            particle.Moved += particle.Speed;
        }

        Place(particle, -1f);
        var place = particle.World.Translation;
        if (particle.Age > 1 && (place - particle.LastPlace).LengthSquared() > 1e-8f)
            particle.Direction = Vector3.Normalize(place - particle.LastPlace);
        particle.LastPlace = place;
        if (particle.Trail is { } trail)
        {
            trail.Insert(0, place);
            if (trail.Count > Math.Clamp(data.Trail!.Points, 2, MaximumTrail))
                trail.RemoveAt(trail.Count - 1);
        }

        if (particle.Sparks != null)
            StepSparks(particle, data.Sparks!);
    }

    private void StepSparks(Particle particle, EffectSparks data)
    {
        var sparks = particle.Sparks!;
        for (var i = sparks.Count - 1; i >= 0; --i)
        {
            var spark = sparks[i];
            if (++spark.Age >= data.Life && data.Life >= 0)
            {
                sparks.RemoveAt(i);
                continue;
            }

            spark.Speed = spark.Speed * data.Slowdown + data.Gravity;
            spark.Place += spark.Speed;
            sparks[i] = spark;
        }

        if (particle.Age - 1 < particle.NextSparks)
            return;

        particle.NextSparks = particle.Age - 1 + data.Interval + _random.Next(Math.Min(data.RandomInterval, ushort.MaxValue) + 1);
        var source = data.SourceModel >= 0 && data.SourceModel < _file.Models.Count ? _file.Models[data.SourceModel] : null;
        for (var i = 0; i < data.CountAtOnce && sparks.Count < Math.Min(data.Count, MaximumSparks); ++i)
        {
            var place = GetRandom() * data.Area / 2f;
            var direction = GetSparkDirection(data, place);
            if (source is { Vertices.Length: > 0 } && source.Vertices[_random.Next(source.Vertices.Length)] is var vertex)
                (place, direction) = (vertex.Position, EffectMath.Normalize(vertex.Normal, direction));
            sparks.Add(new Spark
            {
                Place = place,
                Speed = direction * float.Lerp(data.Speed.X, data.Speed.Y, _random.NextSingle()),
                Size = _random.NextSingle(),
                Turn = data.Turn + GetRandomNumber() * data.RandomTurn,
                TurnSpeed = data.TurnSpeed * (_random.Next(2) == 0 ? 1f : -1f),
                Picture = data.RandomPictures > 0 ? _random.Next(data.RandomPictures) : 0
            });
        }
    }

    private Vector3 GetSparkDirection(EffectSparks data, Vector3 place)
    {
        // Away from the middle, or in a range of angles around the upward axis.
        if (data.DirectionKind == 2)
            return EffectMath.Normalize(place, EffectMath.Normalize(GetRandom(), Vector3.UnitY));

        var tilt = float.Lerp(data.Angles.X, data.Angles.Y, _random.NextSingle());
        var turn = GetRandomNumber() * MathF.PI;
        return new Vector3(MathF.Sin(tilt) * MathF.Cos(turn), MathF.Cos(tilt), MathF.Sin(tilt) * MathF.Sin(turn));
    }

    /// <summary> What something starts from. </summary>
    private static Matrix4x4 GetParent(EffectSource source, in Matrix4x4 birth, in Matrix4x4 now, in Matrix4x4 offset)
    {
        var parent = source.Follows ? now : birth;
        var place = Vector3.Transform(offset.Translation, source is { Follows: true, TakesPlace: false } ? birth : parent);
        var scale = source.TakesScale ? EffectMath.GetScale(parent) : Vector3.One;
        var result = Matrix4x4.CreateScale(scale);
        if (source.TakesTurn)
            result *= Matrix4x4.CreateFromQuaternion(EffectMath.GetTurn(parent));
        return result with { Translation = place };
    }

    private static Vector4 GetParentColor(EffectSource source, Vector4 birth, Vector4 now)
        => source.TakesColor switch
        {
            0 => Vector4.One,
            1 => birth,
            _ => now
        };

    private void Place(Emitter emitter, float part)
    {
        var data = emitter.Data;
        var time = data.Loop.GetTime(Math.Max(emitter.Age + part, 0f));
        // What made it always comes before it in the list.
        var parent = emitter is { Parent: { } other, Source: { } source }
            ? GetParent(source, emitter.Birth, other.World, emitter.Offset)
            : emitter.Holder.Matrix;
        emitter.World = EffectMath.Combine(data.Scale.Get(time, emitter.ScaleRandom), EffectMath.Turn(data.Turn.Get(time, emitter.TurnRandom), data.TurnOrder),
            data.Place.Get(time, emitter.PlaceRandom), data.PlaceOrder) * parent;
        emitter.World.Translation += emitter.Moved + emitter.Speed * (part + 1f);
        emitter.Color = data.Color.Get(time, emitter.ColorRandom)
                        * (emitter is { Parent: { } maker, Source: { } tie } ? GetParentColor(tie, emitter.BirthColor, maker.Color) : _start.Color * _file.RootColor);
    }

    private static void Place(Particle particle, float part)
    {
        var data = particle.Data;
        var time = data.Loop.GetTime(Math.Max(particle.Age + part, 0f));
        var parent = GetParent(particle.Source, particle.Birth, particle.Emitter.World, particle.Offset);
        particle.World = EffectMath.Combine(data.Scale.Get(time, particle.ScaleRandom), EffectMath.Turn(data.Turn.Get(time, particle.TurnRandom), data.TurnOrder),
            data.Place.Get(time, particle.PlaceRandom), data.PlaceOrder) * parent;
        particle.World.Translation += particle.Moved + particle.Speed * (part + 1f);
        particle.Color = data.Color.Get(time, particle.ColorRandom) * GetParentColor(particle.Source, particle.BirthColor, particle.Emitter.Color);
    }

    #region Shapes

    public void Draw(EffectPicture picture, in Matrix4x4 view, Vector3 camera, float part)
    {
        foreach (var particle in _particles)
        {
            if (particle.Color.W <= 0.002f)
                continue;

            var data = particle.Data;
            var world = TurnToCamera(particle, view, camera);
            var first = picture.Indices.Count;
            EffectModel? shape = null;
            switch (data.Kind)
            {
                case ParticleKind.Model or ParticleKind.LitModel:
                    var number = data.Models[particle.ModelNumber % data.Models.Length];
                    if (number < 0 || number >= _file.Models.Count)
                        continue;

                    shape = _file.Models[number];
                    break;
                case ParticleKind.Picture:
                    AddPicture(picture, world, Vector3.UnitX, Vector3.UnitY);
                    break;
                case ParticleKind.OnGround or ParticleKind.RingOnGround:
                    AddPicture(picture, world, Vector3.UnitX, -Vector3.UnitZ);
                    break;
                case ParticleKind.Blades:
                    AddQuarters(picture, world);
                    break;
                case ParticleKind.Ring:
                    AddRing(picture, world, data.Ring!, data.Loop.GetTime(Math.Max(particle.Age - 1 + part, 0f)), particle.ColorRandom);
                    break;
                case ParticleKind.Sparks:
                    AddSparks(picture, particle, data.Sparks!, view, part);
                    break;
                case ParticleKind.Trail:
                    AddTrail(picture, particle, data.Trail!, camera);
                    break;
            }

            var count = shape?.Indices.Length ?? picture.Indices.Count - first;
            if (count > 0)
                picture.Draws.Add(new EffectDraw(_file, data, shape, shape != null ? 0 : first, count, shape != null ? world : Matrix4x4.CreateTranslation(world.Translation),
                    particle.Color, data.Loop.GetTime(Math.Max(particle.Age - 1 + part, 0f)), particle.UvRandom, particle.PictureNumber));
        }
    }

    /// <summary> Turns something to the camera or to where it moves, if it does that. </summary>
    private static Matrix4x4 TurnToCamera(Particle particle, in Matrix4x4 view, Vector3 camera)
    {
        var world = particle.World;
        Matrix4x4 target;
        switch (particle.Data.Direction)
        {
            case EffectDirection.X:
                target = Matrix4x4.CreateRotationY(MathF.PI / 2f);
                break;
            case EffectDirection.Y:
                target = Matrix4x4.CreateRotationX(-MathF.PI / 2f);
                break;
            case EffectDirection.Screen or EffectDirection.Camera:
                target = view;
                break;
            case EffectDirection.CameraAroundY or EffectDirection.CameraAroundYToo or EffectDirection.CameraAroundTree:
                var toCamera = EffectMath.Normalize((camera - world.Translation) with { Y = 0f }, Vector3.UnitZ);
                target = EffectMath.FromAxes(Vector3.Cross(Vector3.UnitY, toCamera), Vector3.UnitY, toCamera);
                break;
            case EffectDirection.Movement or EffectDirection.CameraAroundMovement:
                var up = particle.Direction;
                var side = EffectMath.Normalize(Vector3.Cross(up, camera - world.Translation), Vector3.UnitX);
                target = EffectMath.FromAxes(side, up, Vector3.Cross(side, up));
                break;
            default:
                return world;
        }

        // How it is turned by itself comes first. What it is on does not matter for something that turns to the camera.
        var data = particle.Data;
        var time = data.Loop.GetTime(Math.Max(particle.Age - 1, 0));
        var turn = EffectMath.Turn(data.Turn.Get(time, particle.TurnRandom), data.TurnOrder);
        if (data.Direction is EffectDirection.X or EffectDirection.Y)
        {
            var parent = GetParent(particle.Source, particle.Birth, particle.Emitter.World, particle.Offset);
            target *= Matrix4x4.CreateFromQuaternion(EffectMath.GetTurn(parent));
        }

        return Matrix4x4.CreateScale(EffectMath.GetScale(world)) * turn * target * Matrix4x4.CreateTranslation(world.Translation);
    }

    private static EffectVertex CreateVertex(Vector3 position, Vector3 normal, Vector2 uv, Vector4 color)
        => new() { Position = position, Normal = normal, Color = color, Uv0 = uv, Uv1 = uv, Uv2 = uv, Uv3 = uv };

    // The points of what is made here are in the world already, but relative to the particle for the sorting.
    private static void AddPicture(EffectPicture picture, Matrix4x4 world, Vector3 right, Vector3 up)
    {
        world.Translation = Vector3.Zero;
        var (x, y) = (Vector3.Transform(right / 2f, world), Vector3.Transform(up / 2f, world));
        var normal = EffectMath.Normalize(Vector3.Cross(x, y), Vector3.UnitZ);
        picture.AddQuad(CreateVertex(y - x, normal, new Vector2(0f, 0f), Vector4.One), CreateVertex(y + x, normal, new Vector2(1f, 0f), Vector4.One),
            CreateVertex(x - y, normal, new Vector2(1f, 1f), Vector4.One), CreateVertex(-x - y, normal, new Vector2(0f, 1f), Vector4.One));
    }

    /// <summary> The same picture four times around the middle, with its last corner there. </summary>
    private static void AddQuarters(EffectPicture picture, Matrix4x4 world)
    {
        world.Translation = Vector3.Zero;
        var (x, y) = (Vector3.Transform(-Vector3.UnitX / 2f, world), Vector3.Transform(Vector3.UnitY / 2f, world));
        var normal = EffectMath.Normalize(Vector3.Cross(y, x), Vector3.UnitZ);
        for (var i = 0; i < 4; ++i)
        {
            picture.AddQuad(CreateVertex(x + y, normal, new Vector2(0f, 0f), Vector4.One), CreateVertex(y, normal, new Vector2(1f, 0f), Vector4.One),
                CreateVertex(Vector3.Zero, normal, new Vector2(1f, 1f), Vector4.One), CreateVertex(x, normal, new Vector2(0f, 1f), Vector4.One));
            (x, y) = (y, -x);
        }
    }

    private static void AddRing(EffectPicture picture, Matrix4x4 world, EffectRing ring, float time, Vector4 random)
    {
        world.Translation = Vector3.Zero;
        var angle = Math.Clamp(ring.Angle?.GetNumber(time) ?? MathF.Tau, 0f, MathF.Tau);
        var (width, radius) = (ring.Width?.GetNumber(time) ?? 1f, ring.Radius?.GetNumber(time) ?? 1f);
        // The width goes from the edge to the middle.
        var (inner, outer) = (Math.Max(radius - width, 0f), radius);
        var (inside, outside) = (ring.Inside.Get(time, random), ring.Outside.Get(time, random));
        var normal = EffectMath.Normalize(Vector3.TransformNormal(Vector3.UnitY, world), Vector3.UnitY);
        for (var i = 0; i < RingParts; ++i)
        {
            var (start, end) = (i / (float)RingParts, (i + 1) / (float)RingParts);
            picture.AddQuad(Create(start, inner, 1f, inside), Create(start, outer, 0f, outside), Create(end, outer, 0f, outside), Create(end, inner, 1f, inside));
        }

        EffectVertex Create(float amount, float distance, float v, Vector4 color)
            => CreateVertex(Vector3.Transform(new Vector3(MathF.Cos(amount * angle), 0f, MathF.Sin(amount * angle)) * distance, world), normal,
                new Vector2(amount, v), color);
    }

    private static void AddSparks(EffectPicture picture, Particle particle, EffectSparks data, in Matrix4x4 view, float part)
    {
        var world = particle.World;
        world.Translation = Vector3.Zero;
        var scale = EffectMath.GetScale(world);
        var (right, up, normal) = (new Vector3(view.M11, view.M12, view.M13), new Vector3(view.M21, view.M22, view.M23),
            new Vector3(view.M31, view.M32, view.M33));
        foreach (var spark in particle.Sparks!)
        {
            // Without a life of their own they get smaller until the particle ends, and stay as they are if that has no end either.
            var life = data.Life < 0 ? particle.Life : data.Life;
            var age = life < 0f ? spark.Age + part : Math.Min(spark.Age + part, life);
            var amount = life < 0f ? 0f : MathF.Pow(Math.Clamp(age / life, 0f, 1f), data.SizeCurve);
            var random = new Vector2(float.Lerp(data.RandomWidth.X, data.RandomWidth.Y, spark.Size), float.Lerp(data.RandomHeight.X, data.RandomHeight.Y, spark.Size));
            if (data.IsSizeLinked)
                random = new Vector2(random.X * random.Y);
            // Unlike a single picture, these reach from -1 to 1 before they get their size.
            var size = Vector2.Lerp(data.StartSize, data.EndSize, amount) * random * new Vector2(scale.X, scale.Y);
            var color = GetSparkColor(data, age);
            if (color.W <= 0.002f)
                continue;

            var center = Vector3.Transform(spark.Place + spark.Speed * part, world);
            var (sine, cosine) = MathF.SinCos(spark.Turn + spark.TurnSpeed * age);
            var x = (right * cosine + up * sine) * size.X;
            var y = (up * cosine - right * sine) * size.Y;
            var total = data.Columns * data.RowCount;
            var number = spark.Picture + (data.PictureInterval > 0 ? (int)(age / data.PictureInterval) : 0);
            number = data.PictureRounds == 0 && data.RandomPictures == 0 ? Math.Min(number, total - 1) : number % total;
            var cell = new Vector2(1f / data.Columns, 1f / data.RowCount);
            var corner = new Vector2(number % data.Columns, number / data.Columns) * cell;
            picture.AddQuad(CreateVertex(center + y - x, normal, corner, color), CreateVertex(center + y + x, normal, corner + cell with { Y = 0f }, color),
                CreateVertex(center + x - y, normal, corner + cell, color), CreateVertex(center - x - y, normal, corner + cell with { X = 0f }, color));
        }
    }

    private static Vector4 GetSparkColor(EffectSparks data, float age)
    {
        if (data.Colors.Length == 0)
            return Vector4.One;

        for (var i = 1; i < data.Colors.Length; ++i)
            if (age < data.Times[i])
                return Vector4.Lerp(data.Colors[i - 1], data.Colors[i], Math.Clamp((age - data.Times[i - 1]) / Math.Max(data.Times[i] - data.Times[i - 1], 1), 0f, 1f));
        return data.Colors[^1];
    }

    private static void AddTrail(EffectPicture picture, Particle particle, EffectTrail data, Vector3 camera)
    {
        var points = particle.Trail!;
        if (points.Count < 2)
            return;

        var time = particle.Data.Loop.GetTime(particle.Age - 1);
        var width = (data.Width?.GetNumber(time) ?? 1f) * EffectMath.GetScale(particle.World).X / 2f;
        var (start, end) = (data.StartWidth?.GetNumber(time) ?? 1f, data.EndWidth?.GetNumber(time) ?? 1f);
        var (startColor, endColor) = (data.Start.Get(time, particle.ColorRandom), data.End.Get(time, particle.ColorRandom));
        var origin = particle.World.Translation;
        for (var i = 1; i < points.Count; ++i)
        {
            var (a, sideA) = GetPoint(i - 1);
            var (b, sideB) = GetPoint(i);
            var (from, to) = ((i - 1) / (float)(points.Count - 1), i / (float)(points.Count - 1));
            picture.AddQuad(CreateVertex(a + sideA, Vector3.UnitY, new Vector2(from, 0f), Vector4.Lerp(startColor, endColor, from)),
                CreateVertex(b + sideB, Vector3.UnitY, new Vector2(to, 0f), Vector4.Lerp(startColor, endColor, to)),
                CreateVertex(b - sideB, Vector3.UnitY, new Vector2(to, 1f), Vector4.Lerp(startColor, endColor, to)),
                CreateVertex(a - sideA, Vector3.UnitY, new Vector2(from, 1f), Vector4.Lerp(startColor, endColor, from)));
        }

        (Vector3 Place, Vector3 Side) GetPoint(int i)
        {
            var along = points[Math.Min(i + 1, points.Count - 1)] - points[Math.Max(i - 1, 0)];
            var side = Vector3.Cross(along, camera - points[i]);
            var amount = i / (float)(points.Count - 1);
            return (points[i] - origin, side.LengthSquared() > 1e-12f ? Vector3.Normalize(side) * width * float.Lerp(start, end, amount) : Vector3.Zero);
        }
    }

    #endregion
}
