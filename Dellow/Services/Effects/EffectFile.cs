using System.Buffers.Binary;
using Dellow.Services.ModelViewer;

namespace Dellow.Services.Effects;

internal enum ParticleKind
{
    Nothing = 0,
    Sparks = 1,
    Blades = 2,
    Model = 5,
    Trail = 6,
    Picture = 8,
    OnGround = 10,
    RingOnGround = 11,
    Ring = 12,
    LitModel = 13
}

/// <summary> What something turns to. </summary>
internal enum EffectDirection
{
    X,
    Y,
    Z,
    Movement,
    CameraAroundY,
    Screen,
    Camera,
    CameraAroundMovement,
    CameraAroundYToo,
    CameraAroundTree
}

internal enum EffectBlend
{
    Normal,
    Multiply,
    Add,
    Subtract,
    Screen,
    Reverse,
    Minimum,
    Maximum,
    Opaque
}

/// <summary> How a picture is put on the ones before it. </summary>
internal enum EffectMix
{
    Multiply,
    Add,
    Subtract,
    Maximum,
    Minimum,
    None
}

/// <summary> A picture on a particle. </summary>
/// <param name="Pictures"> The numbers of the pictures in the file. A particle has one of them. </param>
/// <param name="UvSet"> Which of the ways to move pictures it uses. </param>
/// <param name="AddressU"> Whether the picture repeats, stops at its edge, or is mirrored. </param>
internal sealed record EffectLayer(int[] Pictures, int UvSet, int AddressU, int AddressV, EffectMix Color, EffectMix Opacity, bool TakesOpacityFromColor);

/// <summary> Moves a picture on a particle. </summary>
internal sealed record EffectUv(EffectVector Scale, EffectVector Scroll, EffectCurve? Turn, EffectCurve? RandomTurn);

/// <summary> The many small pictures of one particle. </summary>
/// <param name="Life"> Less than zero for as long as the particle is there. </param>
/// <param name="IsSizeLinked"> Whether both random sizes change the width and the height, so that a picture keeps its shape. </param>
internal sealed record EffectSparks(
    int Count,
    Vector3 Area,
    int DirectionKind,
    Vector2 Angles,
    Vector2 Speed,
    Vector3 Slowdown,
    Vector3 Gravity,
    Vector2 StartSize,
    Vector2 EndSize,
    float SizeCurve,
    Vector2 RandomWidth,
    Vector2 RandomHeight,
    float Turn,
    float RandomTurn,
    float TurnSpeed,
    int Interval,
    int RandomInterval,
    int CountAtOnce,
    int Life,
    int Columns,
    int RowCount,
    int PictureInterval,
    int RandomPictures,
    int PictureRounds,
    bool IsSizeLinked,
    int SourceModel,
    Vector4[] Colors,
    int[] Times);

/// <summary> A flat ring. </summary>
internal sealed record EffectRing(EffectCurve? Angle, EffectCurve? Width, EffectCurve? Radius, EffectColor Inside, EffectColor Outside);

/// <summary> What a trail looks like. </summary>
internal sealed record EffectTrail(int Points, EffectCurve? Width, EffectCurve? StartWidth, EffectCurve? EndWidth, EffectColor Start, EffectColor End);

/// <summary> Different colors in the middle of a model and at its edges. </summary>
internal sealed record EffectEdge(EffectCurve? Strength, EffectColor Middle, EffectColor Edge);

internal sealed record EffectParticle
{
    public required ParticleKind Kind { get; init; }
    public required EffectDirection Direction { get; init; }
    public required int TurnOrder { get; init; }
    public required int PlaceOrder { get; init; }
    public required EffectBlend Blend { get; init; }
    public required bool HidesOthers { get; init; }
    public required bool IsHidden { get; init; }
    public required int Priority { get; init; }
    public required EffectLife Life { get; init; }
    public required EffectLoop Loop { get; init; }
    public required EffectVector Scale { get; init; }
    public required EffectVector Turn { get; init; }
    public required EffectVector Place { get; init; }
    public required EffectColor Color { get; init; }
    public required EffectCurve? Slowdown { get; init; }
    public required EffectCurve? Gravity { get; init; }
    public required EffectUv[] Uvs { get; init; }
    public required EffectLayer?[] Layers { get; init; }
    public required EffectLayer? Distortion { get; init; }
    public required bool[] IsDistorted { get; init; }
    public required EffectCurve? DistortionStrength { get; init; }
    public required EffectSparks? Sparks { get; init; }
    public required EffectRing? Ring { get; init; }
    public required EffectTrail? Trail { get; init; }
    public required EffectEdge? Edge { get; init; }
    public required int[] Models { get; init; }
    // How much of its color depends on the light around it.
    public required float LightAmount { get; init; }
}

/// <summary> For how many pictures something is there. Less than zero is forever. </summary>
internal readonly record struct EffectLife(float Length, float Random)
{
    public float Get(float random)
        => Length < 0f ? -1f : Math.Max(Length + Random * random, 1f);
}

/// <summary> What repeats while something is there for longer. </summary>
internal readonly record struct EffectLoop(int Start, int End)
{
    public float GetTime(float age)
        => End > Start && age > End ? Start + (age - Start) % (End - Start) : age;
}

/// <summary> What an emitter makes. </summary>
/// <param name="Target"> The number of the particle or emitter. </param>
/// <param name="Times"> How often, or zero for as long as it is there. </param>
/// <param name="Follows"> Whether it stays with the emitter. Otherwise it only starts there. </param>
/// <param name="Life"> Instead of its own one, if there is one. </param>
internal sealed record EffectSource(int Target, bool IsEmitter, int Times, int Count, int Chance, int Delay, bool Follows, bool TakesScale,
    bool TakesTurn, bool TakesPlace, int TakesColor, EffectLife? Life);

internal sealed record EffectEmitter
{
    public required int Kind { get; init; }
    public required EffectDirection Direction { get; init; }
    public required int TurnOrder { get; init; }
    public required int PlaceOrder { get; init; }
    public required EffectLife Life { get; init; }
    public required EffectLoop Loop { get; init; }
    public required EffectCurve? Count { get; init; }
    public required EffectCurve? Interval { get; init; }
    public required EffectCurve? RandomInterval { get; init; }
    public required EffectVector Scale { get; init; }
    public required EffectVector Turn { get; init; }
    public required EffectVector Place { get; init; }
    public required EffectColor Color { get; init; }
    public required EffectSource[] Sources { get; init; }
    public required int Model { get; init; }
    public required EffectCurve? Radius { get; init; }
    public required EffectCurve? Length { get; init; }
    public required EffectCurve? Speed { get; init; }
    public required EffectCurve? RandomSpeed { get; init; }
    public required EffectVector SpeedTurn { get; init; }
}

internal enum BindPlace
{
    Origin,
    Ground,
    Circle,
    Point
}

/// <summary> Something on a character that an effect stays with. </summary>
internal sealed record EffectAnchor(bool IsTarget, BindPlace Place, int Point, string? Bone, bool Follows, int FollowTime, EffectVector Offset);

/// <param name="Kind"> Zero for one place. The others go from the first to the second. </param>
internal sealed record EffectBinder(int Kind, EffectAnchor? Start, EffectAnchor? End, EffectCurve? Progress);

internal sealed record EffectTimelineItem(int Start, int End, int Binder, int Emitter);

internal sealed record EffectTimeline(EffectLoop Loop, int Binder, EffectTimelineItem[] Items);

/// <summary> The shape of a particle. </summary>
/// <param name="Points"> Where an emitter with this shape makes something, with the direction. </param>
internal sealed record EffectModel(EffectVertex[] Vertices, ushort[] Indices, (Vector3 Place, Vector3 Direction)[] Points);

internal struct EffectVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector4 Color;
    public Vector2 Uv0;
    public Vector2 Uv1;
    public Vector2 Uv2;
    public Vector2 Uv3;
}

/// <summary>
/// An effect of the game or a mod (.avfx). Emitters make particles, and timelines say when the emitters start. Only has what the
/// viewer shows, which is not all that the game can do with them.
/// </summary>
internal sealed class EffectFile
{
    private const int VertexSize = 36;
    private const int PointSize = 28;
    private const float DefaultUv = 0.5f;

    public required IReadOnlyList<(int Start, int Timeline)> Starts { get; init; }
    /// <summary> The size, turn and place of the whole effect. </summary>
    public required Matrix4x4 Root { get; init; }

    public required Vector4 RootColor { get; init; }
    public required IReadOnlyList<EffectTimeline> Timelines { get; init; }
    public required IReadOnlyList<EffectEmitter> Emitters { get; init; }
    public required IReadOnlyList<EffectParticle> Particles { get; init; }
    public required IReadOnlyList<EffectBinder> Binders { get; init; }
    public required IReadOnlyList<EffectModel> Models { get; init; }
    public required IReadOnlyList<ViewerTexture?> Pictures { get; init; }

    /// <summary> Anything in the file without an end stays until the animation ends. </summary>
    public bool IsEndless
        => Timelines.Any(timeline => timeline.Loop.End > timeline.Loop.Start
                                     || timeline.Items.Any(item => item.End < 0 && item.Emitter >= 0 && item.Emitter < Emitters.Count
                                                                   && Emitters[item.Emitter].Life.Length < 0f));

    /// <summary> Whether there is something on the character that does the emote, and not only sounds or something on others. </summary>
    public bool ShowsOnSelf
        => Particles.Count > 0 && Items.Any(item => !item.IsOnTarget);

    /// <summary> Whether there is something on the person that the emote is for. </summary>
    public bool ShowsOnTarget
        => Particles.Count > 0 && Items.Any(item => item.IsOnTarget);

    private IEnumerable<(EffectTimelineItem Item, bool IsOnTarget)> Items
        => Timelines.SelectMany(timeline => timeline.Items.Where(item => item.Emitter >= 0 && item.Emitter < Emitters.Count)
            .Select(item => (item, GetBinder(timeline, item) is { Start.IsTarget: true })));

    public EffectBinder? GetBinder(EffectTimeline timeline, EffectTimelineItem item)
        => (item.Binder >= 0 ? item.Binder : timeline.Binder) is >= 0 and var number && number < Binders.Count ? Binders[number] : null;

    /// <param name="readPicture"> Gives a picture, or null without one. </param>
    public static EffectFile Parse(byte[] data, Func<string, ViewerTexture?> readPicture)
    {
        var outer = EffectBlocks.Read(data);
        if (outer.Find("AVFX") is not { } content)
            throw new InvalidDataException("This is not an effect.");

        var blocks = EffectBlocks.Read(content);
        return new EffectFile
        {
            Starts = blocks.FindAll("Schd").Select(EffectBlocks.Read).Take(1).SelectMany(scheduler => scheduler.GetEntries("Item", "bEna"))
                .Where(item => item.IsOn("bEna")).Select(item => (item.GetNumber("StTm"), item.GetNumber("TlNo", -1))).ToArray(),
            Root = Matrix4x4.CreateScale(ReadVector("RvS", 1f)) * EffectMath.Turn(ReadVector("RvR", 0f), 0) * Matrix4x4.CreateTranslation(ReadVector("RvP", 0f)),
            RootColor = new Vector4(blocks.GetDecimal("RvR", 1f), blocks.GetDecimal("RvG", 1f), blocks.GetDecimal("RvB", 1f), 1f),
            Timelines = Read("TmLn", ReadTimeline),
            Emitters = Read("Emit", ReadEmitter),
            Particles = Read("Ptcl", ReadParticle),
            Binders = Read("Bind", ReadBinder),
            Models = Read("Modl", ReadModel),
            Pictures = blocks.FindAll("Tex").Select(path => readPicture(ReadText(path.Span))).ToArray()
        };

        Vector3 ReadVector(string name, float missing)
            => new(blocks.GetDecimal($"{name}x", missing), blocks.GetDecimal($"{name}y", missing), blocks.GetDecimal($"{name}z", missing));

        T[] Read<T>(string name, Func<EffectBlocks, T> read)
            => blocks.FindAll(name).Select(part => read(EffectBlocks.Read(part))).ToArray();
    }

    private static string ReadText(ReadOnlySpan<byte> data)
        => Encoding.UTF8.GetString(data.IndexOf((byte)0) is >= 0 and var end ? data[..end] : data);

    private static EffectLife ReadLife(EffectBlocks blocks)
        => blocks.GetPart("Life") is var life ? new EffectLife(life.GetDecimal("Val", -1f), life.GetDecimal("ValR")) : default;

    private static EffectLoop ReadLoop(EffectBlocks blocks)
        => new(blocks.GetNumber("LpSt"), blocks.GetNumber("LpEd"));

    private static EffectTimeline ReadTimeline(EffectBlocks blocks)
        => new(ReadLoop(blocks), blocks.GetNumber("BnNo", -1), blocks.GetEntries("Item", "bEna").Where(item => item.IsOn("bEna"))
            .Select(item => new EffectTimelineItem(item.GetNumber("StTm"), item.GetNumber("EdTm", -1), item.GetNumber("BdNo", -1),
                item.GetNumber("EmNo", -1))).ToArray());

    private static EffectBinder ReadBinder(EffectBlocks blocks)
    {
        return new EffectBinder(blocks.GetNumber("BnVr"), ReadAnchor("PrpS"), ReadAnchor("PrpG"), EffectCurve.Read(blocks.GetPart("Data"), "COF"));

        EffectAnchor? ReadAnchor(string name)
        {
            var anchor = blocks.GetPart(name);
            if (anchor.All.Count == 0)
                return null;

            // How long it follows, or less than zero for always.
            var time = anchor.GetNumber("CoUF", -1);
            return new EffectAnchor(anchor.GetNumber("BPT") == 1, (BindPlace)anchor.GetNumber("BPTP"), anchor.GetNumber("BPID"),
                GetBone(anchor.Find("Name") is { } bone ? ReadText(bone.Span) : string.Empty),
                time < 0, Math.Max(time, 0), new EffectVector(anchor.GetPart("Pos"), 0f));
        }

        // Most files have "null" there, in either direction.
        static string? GetBone(string name)
            => name.StartsWith("n_", StringComparison.Ordinal) || name.StartsWith("j_", StringComparison.Ordinal) ? name : null;
    }

    private static EffectEmitter ReadEmitter(EffectBlocks blocks)
    {
        var data = blocks.GetPart("Data");
        var emitterCount = blocks.GetNumber("EmCn");
        // The list of emitters starts with the particles again.
        var sources = blocks.GetEntries("ItPr", "bEnb").Take(blocks.GetNumber("PrCn")).Select(item => ReadSource(item, false))
            .Concat(blocks.GetEntries("ItEm", "bEnb").TakeLast(emitterCount).Select(item => ReadSource(item, true)));
        return new EffectEmitter
        {
            Kind = blocks.GetNumber("EVT"),
            Direction = (EffectDirection)blocks.GetNumber("RBDT", (int)EffectDirection.Z),
            TurnOrder = blocks.GetNumber("ROT", 2),
            PlaceOrder = blocks.GetNumber("CCOT"),
            Life = ReadLife(blocks),
            Loop = ReadLoop(blocks),
            Count = EffectCurve.Read(blocks, "CrC"),
            Interval = EffectCurve.Read(blocks, "CrI"),
            RandomInterval = EffectCurve.Read(blocks, "CrIR"),
            Scale = new EffectVector(blocks.GetPart("Scl"), 1f),
            Turn = new EffectVector(blocks.GetPart("Rot"), 0f),
            Place = new EffectVector(blocks.GetPart("Pos"), 0f),
            Color = new EffectColor(blocks.GetPart("Col")),
            Sources = sources.Where(source => source.Target >= 0).ToArray(),
            Model = data.GetNumber("MdNo", -1),
            Radius = EffectCurve.Read(data, "Rads") ?? EffectCurve.Read(data, "Rad"),
            Length = EffectCurve.Read(data, "Len"),
            Speed = EffectCurve.Read(data, "IjS"),
            RandomSpeed = EffectCurve.Read(data, "IjSR"),
            SpeedTurn = new EffectVector(data, 0f)
        };
    }

    private static EffectSource ReadSource(EffectBlocks item, bool isEmitter)
    {
        // Without its own settings, it does everything that the emitter does.
        var hasSettings = item.IsOn("bEnb");
        var coordinates = item.GetNumber("PICd", 2);
        return new EffectSource(item.GetNumber("TgtB", -1), isEmitter, Math.Max(item.GetNumber("CrTm"), 0), Math.Max(item.GetNumber("CrCn"), 1),
            item.GetNumber("CrPr", 100), Math.Max(item.GetNumber("GenD"), 0), !hasSettings || coordinates == 2,
            !hasSettings || item.IsOn("ICbS"), !hasSettings || item.IsOn("ICbR"), !hasSettings || item.IsOn("ICbP"),
            hasSettings ? item.GetNumber("PICo") : 2,
            item.IsOn("bOvr") ? new EffectLife(item.GetNumber("OvrV", 60), item.GetNumber("OvrR")) : null);
    }

    private static EffectParticle ReadParticle(EffectBlocks blocks)
    {
        var kind = (ParticleKind)blocks.GetNumber("PrVT");
        var data = blocks.GetPart("Data");
        var distortion = blocks.GetPart("TD");
        var isModel = kind is ParticleKind.Model or ParticleKind.LitModel;
        return new EffectParticle
        {
            Kind = kind,
            Direction = (EffectDirection)blocks.GetNumber("RBDT", (int)EffectDirection.Z),
            TurnOrder = blocks.GetNumber("RoOT", 2),
            PlaceOrder = blocks.GetNumber("CCOT"),
            Blend = (EffectBlend)blocks.GetNumber("RMT"),
            HidesOthers = blocks.IsOn("DsDw"),
            IsHidden = blocks.GetNumber("DsDt", 1) != 0,
            Priority = blocks.GetNumber("DwPr"),
            Life = ReadLife(blocks),
            Loop = ReadLoop(blocks),
            Scale = new EffectVector(blocks.GetPart("Scl"), 1f),
            Turn = new EffectVector(blocks.GetPart("Rot"), 0f),
            Place = new EffectVector(blocks.GetPart("Pos"), 0f),
            Color = new EffectColor(blocks.GetPart("Col")),
            Slowdown = EffectCurve.Read(blocks, "ARs"),
            Gravity = EffectCurve.Read(blocks, "Gra"),
            Uvs = blocks.FindAll("UvSt").Select(EffectBlocks.Read).Select(uv => new EffectUv(new EffectVector(uv.GetPart("Scl"), 1f),
                new EffectVector(uv.GetPart("Scr"), 0f), EffectCurve.Read(uv, "Rot"), EffectCurve.Read(uv, "RotR"))).ToArray(),
            Layers = [ReadLayer("TC1"), ReadLayer("TC2"), ReadLayer("TC3"), ReadLayer("TC4")],
            Distortion = ReadLayer("TD"),
            IsDistorted = [distortion.IsOn("bT1"), distortion.IsOn("bT2"), distortion.IsOn("bT3"), distortion.IsOn("bT4")],
            DistortionStrength = EffectCurve.Read(distortion, "DPow"),
            Sparks = kind == ParticleKind.Sparks && blocks.GetPart("Smpl") is { All.Count: > 0 } sparks ? ReadSparks(sparks) : null,
            Ring = kind == ParticleKind.Ring
                ? new EffectRing(EffectCurve.Read(data, "Ang"), EffectCurve.Read(data, "WB"), EffectCurve.Read(data, "RB"),
                    new EffectColor(data.GetPart("CEI")), new EffectColor(data.GetPart("CEO")))
                : null,
            Trail = kind == ParticleKind.Trail
                ? new EffectTrail(data.GetNumber("PnC", 16), EffectCurve.Read(data, "Wd"), EffectCurve.Read(data, "WdB"),
                    EffectCurve.Read(data, "WdE"), new EffectColor(data.GetPart("ColB")), new EffectColor(data.GetPart("ColE")))
                : null,
            Edge = kind == ParticleKind.Model && data.GetNumber("FrsT") != 0
                ? new EffectEdge(EffectCurve.Read(data, "FrC"), new EffectColor(data.GetPart("ColB")), new EffectColor(data.GetPart("ColE")))
                : null,
            Models = kind == ParticleKind.LitModel ? [data.GetNumber("MNO")] : ReadNumbers(data.Find("MdNo")),
            LightAmount = isModel && blocks.GetNumber("RMT") == (int)EffectBlend.Normal
                ? Math.Clamp(Math.Max(blocks.GetNumber("EvAR"), blocks.GetNumber("DlAR")) / 100f, 0f, 1f)
                : 0f
        };

        EffectLayer? ReadLayer(string name)
        {
            var layer = blocks.GetPart(name);
            if (!layer.IsOn("bEna"))
                return null;

            var pictures = layer.Find("TLst") is { } list ? ReadNumbers(list) : [layer.GetNumber("TxNo", -1)];
            pictures = pictures.Where(picture => picture >= 0).ToArray();
            // Only a random one of them can be shown.
            if (EffectCurve.Read(layer, "TxNR") == null)
                pictures = pictures.Take(1).ToArray();
            return pictures.Length == 0
                ? null
                : new EffectLayer(pictures, layer.GetNumber("UvSN"), layer.GetNumber("TBUT"), layer.GetNumber("TBVT"),
                    name == "TC1" ? EffectMix.Multiply : (EffectMix)layer.GetNumber("TCCT"), name == "TC1" ? EffectMix.Multiply : layer.GetNumber("TCAT") switch
                    {
                        1 => EffectMix.Maximum,
                        2 => EffectMix.Minimum,
                        3 => EffectMix.None,
                        _ => EffectMix.Multiply
                    }, layer.IsOn("bC2A"));
        }
    }

    // One byte each, and 255 for none.
    private static int[] ReadNumbers(ReadOnlyMemory<byte>? data)
        => data is { } bytes ? [.. bytes.ToArray().Where(number => number != byte.MaxValue).Select(number => (int)number)] : [];

    private static EffectSparks ReadSparks(EffectBlocks blocks)
    {
        var colors = (blocks.Find("Cols") ?? default).Span;
        var times = (blocks.Find("Frms") ?? default).Span;
        var count = Math.Min(colors.Length / 4, times.Length / 2);
        var readColors = new Vector4[count];
        var readTimes = new int[count];
        for (var i = 0; i < count; ++i)
        {
            readColors[i] = new Vector4(colors[i * 4], colors[i * 4 + 1], colors[i * 4 + 2], colors[i * 4 + 3]) / 255f;
            readTimes[i] = BinaryPrimitives.ReadInt16LittleEndian(times[(i * 2)..]);
        }

        return new EffectSparks(blocks.GetNumber("CCnt"), Read("CrAX", "CrAY", "CrAZ"), blocks.GetNumber("SIDT"),
            Read2("IRD0", "IRD1"), Read2("VMin", "VMax"), new Vector3(blocks.GetDecimal("CAX", 1f), blocks.GetDecimal("CAY", 1f), blocks.GetDecimal("CAZ", 1f)),
            Read("CGX", "CGY", "CGZ"), Read2("SBX", "SBY"), Read2("SEX", "SEY"), Math.Max(blocks.GetDecimal("SC", 1f), 0.01f), Read2("SRX0", "SRX1"),
            Read2("SRY0", "SRY1"), blocks.GetDecimal("RIZ"), blocks.GetDecimal("RBZ"), blocks.GetDecimal("RVZ"),
            Math.Max(blocks.GetNumber("CrI"), 1), Math.Max(blocks.GetNumber("CrIR"), 0), Math.Max(blocks.GetNumber("CrIC"), 1),
            blocks.GetNumber("CrIL", 30) is < 0 ? -1 : Math.Max(blocks.GetNumber("CrIL", 30), 1), Math.Clamp(blocks.GetNumber("UvCU"), 1, 64), Math.Clamp(blocks.GetNumber("UvCV"), 1, 64),
            blocks.GetNumber("UvIv"), blocks.GetNumber("UvNR"), blocks.GetNumber("UvLC"), blocks.Find("bSRL") is not { Length: > 0 } linked || linked.Span[0] != 0,
            blocks.GetNumber("IJMN", -1), readColors, readTimes);

        Vector3 Read(string x, string y, string z)
            => new(blocks.GetDecimal(x), blocks.GetDecimal(y), blocks.GetDecimal(z));

        Vector2 Read2(string first, string second)
            => new(blocks.GetDecimal(first), blocks.GetDecimal(second));
    }

    private static EffectModel ReadModel(EffectBlocks blocks)
    {
        var vertices = (blocks.Find("VDrw") ?? default).Span;
        var indices = (blocks.Find("VIdx") ?? default).Span;
        var points = (blocks.Find("VEmt") ?? default).Span;
        var result = new EffectVertex[vertices.Length / VertexSize];
        for (var i = 0; i < result.Length; ++i)
        {
            var vertex = vertices.Slice(i * VertexSize, VertexSize);
            // Place, direction, direction along the picture, color, and then two pairs of places on pictures.
            result[i] = new EffectVertex
            {
                Position = new Vector3(ReadHalf(vertex, 0), ReadHalf(vertex, 2), ReadHalf(vertex, 4)),
                Normal = new Vector3(vertex[8], vertex[9], vertex[10]) / 127.5f - Vector3.One,
                Color = new Vector4(vertex[16], vertex[17], vertex[18], vertex[19]) / 255f,
                Uv0 = ReadUv(vertex, 20),
                Uv1 = ReadUv(vertex, 24),
                Uv2 = ReadUv(vertex, 28),
                Uv3 = ReadUv(vertex, 32)
            };
        }

        var readIndices = new ushort[indices.Length / 6 * 3];
        for (var i = 0; i < readIndices.Length; ++i)
            if (BinaryPrimitives.ReadUInt16LittleEndian(indices[(i * 2)..]) is var index && index < result.Length)
                readIndices[i] = index;

        var readPoints = new (Vector3, Vector3)[points.Length / PointSize];
        for (var i = 0; i < readPoints.Length; ++i)
        {
            var point = points.Slice(i * PointSize, PointSize);
            readPoints[i] = (ReadVector(point), ReadVector(point[12..]));
        }

        return new EffectModel(result, result.Length == 0 ? [] : readIndices, readPoints);

        static float ReadHalf(ReadOnlySpan<byte> data, int offset)
            => (float)BinaryPrimitives.ReadHalfLittleEndian(data[offset..]) is var value && float.IsFinite(value) ? value : 0f;

        // The middle of a picture is zero.
        static Vector2 ReadUv(ReadOnlySpan<byte> data, int offset)
            => new(ReadHalf(data, offset) + DefaultUv, ReadHalf(data, offset + 2) + DefaultUv);

        static Vector3 ReadVector(ReadOnlySpan<byte> data)
            => new(BinaryPrimitives.ReadSingleLittleEndian(data), BinaryPrimitives.ReadSingleLittleEndian(data[4..]),
                BinaryPrimitives.ReadSingleLittleEndian(data[8..]));
    }
}
