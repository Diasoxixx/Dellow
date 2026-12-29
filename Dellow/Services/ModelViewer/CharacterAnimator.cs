using System.Threading;
using Dellow.Services.Effects;
using Dellow.Services.RaceConversion;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;

namespace Dellow.Services.ModelViewer;

/// <summary> Where a character has its weapons. </summary>
public enum WeaponPlace
{
    Carried,
    InHands,
    Beside
}

/// <summary> Moves the character of a snapshot with animations and pose files. </summary>
/// <remarks>
/// Poses are read in the background, one at a time. Everything else is for the thread that draws, and only sees a pose once
/// all of it was read.
/// </remarks>
public sealed class CharacterAnimator
{
    // The last picture of a movement that does not repeat. At the exact end, it would already start again.
    private const float EndGap = 0.001f;
    private const float DurationTolerance = 0.05f;

    /// <summary> What the character does. </summary>
    private sealed record Content(string? Name, AnimationClip? Clip, bool IsLoop, PoseFile? File, EffectPlayer? Effects = null)
    {
        public static readonly Content Rest = new(null, null, false, null);

        public float Duration
            => Clip is { FrameCount: > 1 } clip ? (clip.FrameCount - 1) / clip.FramesPerSecond : 0f;
    }

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly IReadOnlyList<(string Path, byte[] Data)> _skeletonFiles;
    private readonly BodyShape _shape;
    private readonly Dictionary<(PrimaryId Id, bool IsOffHand, bool IsDrawn), WeaponPlacement> _placements = [];
    private readonly EffectReader _effects;

    private volatile ViewerSkeleton? _skeleton;
    private volatile Content _content = Content.Rest;

    private ViewerPose? _pose;
    private Content? _appliedContent;
    // What the time was set for, so that something new can start at another point than the beginning.
    private Content? _timedContent;
    private readonly Dictionary<string, Matrix4x4> _attached = new(StringComparer.Ordinal);
    private float _time;
    private float _appliedTime;
    // Where another player of the same animation is.
    private float? _followedTime;
    private bool _isPlaying;
    private bool _hasChanged = true;

    private CharacterAnimator(SnapshotModelReader reader)
    {
        _files = reader.Files;
        _race = reader.Race;
        _effects = new EffectReader(_files, _race);
        var skeletons = reader.CreateSkeletons();
        _skeletonFiles = skeletons.Read();
        // Damaged data for one of these is no reason to lose the others.
        _shape = Try("The body shape", () => BodyShape.FromLook(_files)) ?? BodyShape.None;
        Animations = Try("The animations", () => AnimationCatalog.Read(_files, _race)) ?? [];
        foreach (var (id, isOffHand) in reader.Weapons)
            foreach (var isDrawn in (bool[])[false, true])
                if (Try("The place of a weapon", () => skeletons.GetWeaponPlacement(id, isOffHand, isDrawn)) is { } placement)
                    _placements[(id, isOffHand, isDrawn)] = placement;
    }

    private T? Try<T>(string name, Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Viewer] {name} could not be read: {ex}");
            Error = $"{name}: {ex.Message}";
            return null;
        }
    }

    /// <summary> Finds what the character can do. Slow, and uses the reader, so nothing else may do so at the same time. </summary>
    /// <param name="readsEffects"> Whether the effects of animations can be shown. Otherwise, they are not read. </param>
    public static CharacterAnimator Open(SnapshotModelReader reader, bool readsEffects = false)
        => new(reader) { ReadsEffects = readsEffects };

    public IReadOnlyList<AnimationEntry> Animations { get; }

    /// <summary> What was read last, for the report. </summary>
    public string? Movement { get; private set; }

    /// <summary> The effects of the animation that is shown, or null without any. </summary>
    public EffectPlayer? Effects
        => ShowsEffects ? _appliedContent?.Effects : null;

    /// <summary> How many effects the chosen animation shows on the character. </summary>
    public int EffectCount
        => _content.Effects?.EffectCount ?? 0;

    /// <summary> How many effects of the chosen animation are on the person that it is for. </summary>
    public int TargetEffectCount
        => _content.Effects?.TargetCount ?? 0;

    /// <summary> How many effects of the chosen animation could not be read. </summary>
    public int MissingEffectCount
        => _content.Effects?.MissingCount ?? 0;

    /// <summary> Whether to read the effects of animations, for something that can show them. </summary>
    public bool ReadsEffects { get; init; }

    public bool ShowsEffects
    {
        get;
        set
        {
            _hasChanged |= field != value;
            field = value;
        }
    } = true;

    /// <summary> What went wrong without keeping the character from moving. </summary>
    public string? Error { get; private set; }

    /// <summary> The name of the animation or pose file, or null for the pose that the models were made in. </summary>
    public string? PoseName
        => _content.Name;

    /// <summary> In seconds, or zero for something that does not move. </summary>
    public float Duration
        => _content.Duration;

    public float Time
    {
        get => _time;
        set
        {
            _time = value;
            _timedContent = _content;
        }
    }

    public float Speed { get; set; } = 1f;

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            // Starts something again that is over.
            if (value && !_isPlaying && !_content.IsLoop && Time >= Duration - EndGap)
                Time = 0f;
            _isPlaying = value;
        }
    }

    public bool UsesBodyShape
    {
        get;
        set
        {
            _hasChanged |= field != value;
            field = value;
        }
    } = true;

    public WeaponPlace WeaponPlace
    {
        get;
        set
        {
            _hasChanged |= field != value;
            field = value;
        }
    }

    /// <summary> Where the character looks, no matter what the animation does. </summary>
    public Gaze Gaze
    {
        get;
        set
        {
            _hasChanged |= field != value;
            field = value;
        }
    }

    /// <summary> Starts an animation, or goes back to the pose that the models were made in. </summary>
    /// <param name="onlyStart"> Whether only its first moment is needed. The game stops while an animation is read, and that is much shorter then. </param>
    public async Task PlayAsync(AnimationEntry? entry, bool onlyStart = false)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        if (entry == null)
        {
            _content = Content.Rest;
            return;
        }

        var clip = await ReadClipAsync(entry, onlyStart ? 0f : HavokReader.MaxShownSeconds).ConfigureAwait(false);
        _content = new Content(entry.Name, clip, entry.IsLoop, null, ReadEffects(entry, clip.Name));
    }

    private EffectPlayer? ReadEffects(AnimationEntry entry, string movement)
    {
        if (!ReadsEffects)
            return null;

        try
        {
            return _files.Read(entry.PapPath) is { } data && _effects.Read(entry.PapPath, data, movement) is { } effects ? new EffectPlayer(effects) : null;
        }
        catch (Exception ex)
        {
            PluginLog.Warning($"[Effects] The effects of '{entry.PapPath}' could not be read: {ex}");
            return null;
        }
    }

    private async Task<AnimationClip> ReadClipAsync(AnimationEntry entry, float maxSeconds = HavokReader.MaxShownSeconds)
    {
        var data = _files.Read(entry.PapPath) ?? throw new FileNotFoundException("The animation is missing.");
        var names = HavokReader.ReadAnimationNames(data);
        var name = AnimationCatalog.ChooseMovement(entry.PapPath, names, _files.Read)
                   ?? throw new InvalidDataException("The animation is empty.");
        // The skeleton of the character also has the bones of the races that it shares movements with. The ones of the other
        // races help when they are missing there.
        var skeletons = new[] { _race, (GenderRace)HavokReader.ReadAnimationRace(data), entry.Race }.Distinct()
            .Select(ReadBaseSkeleton).OfType<byte[]>().ToArray();
        if (skeletons.Length == 0)
            throw new FileNotFoundException("The skeleton is missing.");

        var prepared = new List<HavokReader.PreparedFile>();
        AnimationClip? read;
        try
        {
            foreach (var skeleton in skeletons)
                try
                {
                    prepared.Add(HavokReader.PreparedFile.FromSkeleton(skeleton));
                }
                catch (Exception ex) when (prepared.Count > 0)
                {
                    PluginLog.Warning($"[Viewer] The skeleton of another race could not be read: {ex.Message}");
                }

            using var animation = HavokReader.PreparedFile.FromAnimation(data);
            var progress = new HavokReader.Progress();
            read = await Svc.Framework.RunOnFrameworkThread(ReadOn).ConfigureAwait(false);
            // The game draws a picture before every other turn.
            while (read == null)
                read = await Svc.Framework.RunOnTick(ReadOn, delayTicks: 1).ConfigureAwait(false);

            AnimationClip? ReadOn()
                => HavokReader.ReadAnimation(animation, prepared, name, maxSeconds, progress);
        }
        finally
        {
            prepared.ForEach(file => file.Dispose());
        }

        var clip = entry.IsLoop ? read.MakeSeamless() : read;
        Movement = $"'{entry.PapPath}' (modded: {entry.IsModded}) has {string.Join(", ", names)}. "
                   + $"Using {name} with {read.FrameCount} pictures, additive: {clip.IsAdditive}, repeats well: {read.IsSeamless}.";
        PluginLog.Information($"[Viewer] {Movement}");
        return clip;
    }

    /// <summary> Puts the character in many poses without showing them. </summary>
    /// <param name="entries"> The animations to use. Ones that cannot be read are left out. </param>
    /// <param name="count"> How many moments of each animation to use. The one that is shown now is always included. </param>
    /// <returns> How the points of each bone move, as from <see cref="GetSkinning"/>. </returns>
    public async Task<IReadOnlyList<(string Name, Matrix4x4[] Bones)>> SampleAsync(IEnumerable<AnimationEntry> entries, int count,
        IReadOnlyList<string> bones, CancellationToken cancellation = default)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        var contents = new List<Content>();
        if (_content is { Name: not null } shown)
            contents.Add(shown);
        foreach (var entry in entries.Where(entry => entry.Name != _content.Name))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                contents.Add(new Content(entry.Name, await ReadClipAsync(entry).ConfigureAwait(false), entry.IsLoop, null));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Viewer] '{entry.PapPath}' could not be read: {ex}");
            }
        }

        // One of its own, since the other one is in use by the thread that draws.
        var pose = new ViewerPose(_skeleton!);
        var result = new List<(string, Matrix4x4[])>();
        foreach (var content in contents)
            for (var i = 0; i < (content.Duration > 0f ? count : 1); ++i)
            {
                Apply(pose, content, content.Duration * i / count, _shape);
                result.Add((content.Name!, pose.GetSkinning(bones)));
            }

        return result;
    }

    /// <summary> What the character does at one moment, for other programs. It has the usual body shape. </summary>
    /// <returns> Null before the first pose was read. </returns>
    public PoseFile? GetPoseFile(float time)
    {
        if (_skeleton is not { } skeleton)
            return null;

        var pose = new ViewerPose(skeleton);
        Apply(pose, _content, time, BodyShape.None);
        var transforms = pose.GetUnshapedTransforms();
        var height = UsesBodyShape ? Math.Max(_shape.Height, 0.01f) : 1f;
        pose.Look(transforms, Gaze with { Target = Gaze.Target / height });
        return PoseFile.FromTransforms(skeleton, transforms);
    }

    /// <summary> The first moment of some animations, without showing them. Ones that cannot be read are left out. </summary>
    public async Task<IReadOnlyList<(string Name, PoseFile Pose)>> ReadPosesAsync(IEnumerable<AnimationEntry> entries)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        var pose = new ViewerPose(_skeleton!);
        var result = new List<(string, PoseFile)>();
        foreach (var entry in entries)
            try
            {
                var clip = await ReadClipAsync(entry, 0f).ConfigureAwait(false);
                Apply(pose, new Content(entry.Name, clip, false, null), 0f, BodyShape.None);
                result.Add((entry.Name, PoseFile.FromPose(pose)));
            }
            catch (Exception ex)
            {
                PluginLog.Warning($"[Viewer] '{entry.PapPath}' could not be read: {ex}");
            }

        return result;
    }

    /// <summary> All of an animation, also what the viewer leaves out of long ones. </summary>
    public async Task<SampledMotion> ReadMotionAsync(AnimationEntry entry)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        // Other programs repeat it in their own way.
        var clip = await ReadClipAsync(entry with { IsLoop = false }, HavokReader.MaxExportedSeconds).ConfigureAwait(false);
        var pose = new ViewerPose(_skeleton!);
        var bones = pose.Skeleton.Bones.Count;
        var frames = new BoneTransform[bones * clip.FrameCount];
        for (var i = 0; i < clip.FrameCount; ++i)
        {
            // The time after the last picture would be the first one again.
            var picture = clip with { Frames = clip.Frames[(i * clip.Bones.Count)..((i + 1) * clip.Bones.Count)] };
            Apply(pose, new Content(entry.Name, picture, false, null), 0f, BodyShape.None);
            pose.GetLocalTransforms().CopyTo(frames, i * bones);
        }

        return new SampledMotion(entry.Name, pose.Skeleton, clip.FramesPerSecond, frames);
    }

    /// <summary> The file of an animation, as the game has it. </summary>
    public byte[] ReadFile(AnimationEntry entry)
        => _files.Read(entry.PapPath) ?? throw new FileNotFoundException("The animation is missing.");

    /// <summary> Makes a mod of the modded ones of these animations, with their sounds and effects. </summary>
    /// <returns> How many emotes and poses are in it, and how many of their files are missing in the look. </returns>
    public (int Count, int Missing) WriteMod(string outputPath, IEnumerable<AnimationEntry> entries)
    {
        var writer = new AnimationModWriter(_files, _race);
        return (writer.Write(outputPath, entries), writer.MissingCount);
    }

    private static void Apply(ViewerPose pose, Content content, float time, BodyShape shape)
    {
        pose.Reset();
        pose.ApplyShape(shape);
        if (content.Clip is { } clip)
            pose.ApplyClip(clip, time);
        if (content.File is { } file)
            pose.ApplyFile(file, true);
    }

    private byte[]? ReadBaseSkeleton(GenderRace race)
        => GamePaths.Sklb.Customization(race, "base", 1) is var path && _files.Exists(path) ? _files.Read(path) : null;

    /// <summary> Takes the pose of a file from another program. </summary>
    public async Task LoadPoseAsync(string filePath)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        _content = new Content(Path.GetFileNameWithoutExtension(filePath), null, false, PoseFile.Load(filePath));
    }

    private async Task ReadSkeletonAsync()
    {
        if (_skeleton != null)
            return;
        if (_skeletonFiles.Count == 0)
            throw new FileNotFoundException("The skeleton of the character is missing.");

        var parts = new List<ViewerSkeleton>();
        foreach (var (index, (path, data)) in _skeletonFiles.Index())
            try
            {
                using var file = HavokReader.PreparedFile.FromSkeleton(data);
                parts.Add(new ViewerSkeleton(await Svc.Framework.RunOnFrameworkThread(() => HavokReader.ReadSkeleton(file))
                    .ConfigureAwait(false)));
            }
            catch (Exception ex) when (index > 0)
            {
                // Only the hair, the face or a part of the gear stays stiff.
                PluginLog.Warning($"[Viewer] Could not read '{path}': {ex}");
                Error = $"{Path.GetFileName(path)}: {ex.Message}";
            }

        _skeleton = SkeletonBuilder.Merge(parts[0], parts.Skip(1));
    }

    /// <summary> Shows the same moment as another player of the animation with the next update. </summary>
    /// <param name="duration"> How long the animation is there. It is not the same one if that is different. </param>
    public void Follow(float time, float duration)
        => _followedTime = IsPlaying && duration > 0f && Math.Abs(duration - _content.Duration) < DurationTolerance ? time : null;

    /// <summary> Moves on by some time. </summary>
    /// <returns> Whether anything is different now. </returns>
    public bool Update(float deltaSeconds)
    {
        if (_skeleton is not { } skeleton)
            return false;

        var content = _content;
        var followed = content == _appliedContent ? _followedTime : null;
        _followedTime = null;
        if (content != _appliedContent && content != _timedContent)
            _time = 0f;
        else if (followed is { } other)
            // Behind the end for a moment if it started again, like without someone to follow.
            _time = content.IsLoop && other < _appliedTime - content.Duration / 2f ? other + content.Duration : other;
        else if (content == _appliedContent && IsPlaying && content.Duration > 0f)
            _time += deltaSeconds * Speed;

        var duration = content.Duration;
        var hasRepeated = content == _appliedContent && content.IsLoop && duration > 0f && _time >= duration && _time < duration * 2f;
        if (duration <= 0f)
        {
            _time = 0f;
        }
        else if (content.IsLoop)
        {
            _time %= duration;
        }
        else if (_time >= duration - EndGap)
        {
            _time = duration - EndGap;
            _isPlaying = false;
        }

        if (_pose != null && content == _appliedContent && _time == _appliedTime && !_hasChanged)
            return false;

        _pose ??= new ViewerPose(skeleton);
        Apply(_pose, content, _time, UsesBodyShape ? _shape : BodyShape.None);
        _pose.Look(Gaze);
        if (ShowsEffects)
            content.Effects?.Update(_pose, _time, duration, hasRepeated);
        (_appliedContent, _appliedTime, _hasChanged) = (content, _time, ShowsEffects && content.Effects is { IsBehind: true });
        return true;
    }

    /// <summary> How the points of each bone move, or nothing before the first pose was read. </summary>
    public Matrix4x4[] GetSkinning(IReadOnlyList<string> bones, IReadOnlyList<ViewerWeapon> weapons)
    {
        if (_pose is not { } pose)
            return [];

        _attached.Clear();
        foreach (var weapon in weapons)
            // Without a known place, they stay next to the character.
            _attached[weapon.Bone] = WeaponPlace != WeaponPlace.Beside
                                    && _placements.TryGetValue((weapon.Id, weapon.IsOffHand, WeaponPlace == WeaponPlace.InHands),
                                        out var placement)
                ? Matrix4x4.CreateTranslation(-weapon.Shift) * placement.Offset * pose.GetModelMatrix(placement.Bone)
                : Matrix4x4.Identity;
        return pose.GetSkinning(bones, _attached);
    }
}
