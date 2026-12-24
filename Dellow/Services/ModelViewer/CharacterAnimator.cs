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

    /// <summary> What the character does. </summary>
    /// <param name="KeepsOwnProportions"> Whether the clip is for the body of another race. </param>
    private sealed record Content(string? Name, AnimationClip? Clip, bool KeepsOwnProportions, bool IsLoop, PoseFile? File)
    {
        public static readonly Content Rest = new(null, null, false, false, null);

        public float Duration
            => Clip is { FrameCount: > 1 } clip ? (clip.FrameCount - 1) / clip.FramesPerSecond : 0f;
    }

    private readonly LookFiles _files;
    private readonly GenderRace _race;
    private readonly IReadOnlyList<(string Path, byte[] Data)> _skeletonFiles;
    private readonly BodyShape _shape;
    private readonly Dictionary<(PrimaryId Id, bool IsOffHand, bool IsDrawn), WeaponPlacement> _placements = [];

    private volatile ViewerSkeleton? _skeleton;
    private volatile Content _content = Content.Rest;

    private ViewerPose? _pose;
    private Content? _appliedContent;
    // What the time was set for, so that something new can start at another point than the beginning.
    private Content? _timedContent;
    private readonly Dictionary<string, Matrix4x4> _attached = new(StringComparer.Ordinal);
    private float _time;
    private float _appliedTime;
    private bool _isPlaying;
    private bool _hasChanged = true;

    private CharacterAnimator(SnapshotModelReader reader)
    {
        _files = reader.Files;
        _race = reader.Race;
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
    public static CharacterAnimator Open(SnapshotModelReader reader)
        => new(reader);

    public IReadOnlyList<AnimationEntry> Animations { get; }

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

    /// <summary> Starts an animation, or goes back to the pose that the models were made in. </summary>
    public async Task PlayAsync(AnimationEntry? entry)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        if (entry == null)
        {
            _content = Content.Rest;
            return;
        }

        var data = _files.Read(entry.PapPath) ?? throw new FileNotFoundException("The animation is missing.");
        // The first one is the main one. Others in the same file are for example for other weapons.
        var name = HavokReader.ReadAnimationNames(data).FirstOrDefault()
                   ?? throw new InvalidDataException("The animation is empty.");
        Exception? problem = null;
        var isForOther = entry.Race != _race;
        // The skeleton of the character also has the bones of the races that it shares movements with, and the game uses those.
        // Mods for skeletons with more bones only fit these, as the other race may still have the skeleton of the game.
        foreach (var (race, parent) in isForOther
                     ? new (GenderRace, ushort?)[] { (_race, (ushort)entry.Race), (entry.Race, null), (_race, null) }
                     : [(_race, null)])
        {
            if (ReadBaseSkeleton(race) is not { } skeleton)
                continue;

            try
            {
                var clips = await Svc.Framework
                    .RunOnFrameworkThread(() => HavokReader.ReadAnimations(data, skeleton, name, parent)).ConfigureAwait(false);
                if (clips.Count == 0)
                    continue;

                var clip = clips[0];
                // The bones are the ones of the character here, but how long they are in the movement is not.
                if (isForOther && race == _race && parent == null && ReadBaseSkeleton(entry.Race) is { } other)
                    clip = clip.WithRest(new ViewerSkeleton(await Svc.Framework
                        .RunOnFrameworkThread(() => HavokReader.ReadSkeleton(other)).ConfigureAwait(false)));
                _content = new Content(entry.Name, clip, isForOther, entry.IsLoop, null);
                return;
            }
            catch (Exception ex)
            {
                problem ??= ex;
            }
        }

        throw new InvalidDataException($"{entry.Name}: {problem?.Message ?? "The skeleton is missing."}", problem);
    }

    private byte[]? ReadBaseSkeleton(GenderRace race)
        => GamePaths.Sklb.Customization(race, "base", 1) is var path && _files.Exists(path) ? _files.Read(path) : null;

    /// <summary> Takes the pose of a file from another program. </summary>
    public async Task LoadPoseAsync(string filePath)
    {
        await ReadSkeletonAsync().ConfigureAwait(false);
        _content = new Content(Path.GetFileNameWithoutExtension(filePath), null, false, false, PoseFile.Load(filePath));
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
                parts.Add(new ViewerSkeleton(await Svc.Framework.RunOnFrameworkThread(() => HavokReader.ReadSkeleton(data))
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

    /// <summary> Moves on by some time. </summary>
    /// <returns> Whether anything is different now. </returns>
    public bool Update(float deltaSeconds)
    {
        if (_skeleton is not { } skeleton)
            return false;

        var content = _content;
        if (content != _appliedContent && content != _timedContent)
            _time = 0f;
        else if (content == _appliedContent && IsPlaying && content.Duration > 0f)
            _time += deltaSeconds * Speed;

        var duration = content.Duration;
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
        _pose.Reset();
        _pose.ApplyShape(UsesBodyShape ? _shape : BodyShape.None);
        if (content.Clip is { } clip)
            _pose.ApplyClip(clip, _time, content.KeepsOwnProportions);
        if (content.File is { } file)
            _pose.ApplyFile(file, true);
        (_appliedContent, _appliedTime, _hasChanged) = (content, _time, false);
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
