namespace Dellow.Services.ModelViewer;

/// <summary> How the bones of a character stand at one moment. Starts in the pose that the models were made in. </summary>
public sealed class ViewerPose
{
    /// <summary> The bones that carry the whole body. They move even when a movement was made for another race. </summary>
    private static readonly HashSet<string> CenterBones = new(StringComparer.Ordinal) { "n_root", "n_hara" };

    private readonly BoneTransform[] _local;
    private readonly BoneTransform[] _posed;
    private readonly Matrix4x4[] _inverseRest;
    private readonly BoneTransform[] _rest;
    // The bone that each bone of the model follows, as looking for a close one takes a while.
    private readonly Dictionary<string, int> _closest = new(StringComparer.Ordinal);
    private readonly bool[] _isBelow;
    private readonly GazeSolver _gazeSolver;
    private BodyShape? _shape;
    private Gaze _gaze;
    private bool _isCurrent;

    public ViewerPose(ViewerSkeleton skeleton)
    {
        Skeleton = skeleton;
        _local = skeleton.Bones.Select(bone => bone.Rest).ToArray();
        _posed = new BoneTransform[_local.Length];
        _rest = new BoneTransform[_local.Length];
        _isBelow = new bool[_local.Length];
        Compose(_rest);
        _inverseRest = _rest.Select(rest => Matrix4x4.Invert(ToMatrix(rest), out var inverse) ? inverse : Matrix4x4.Identity)
            .ToArray();
        _gazeSolver = new GazeSolver(skeleton, _rest);
    }

    public ViewerSkeleton Skeleton { get; }

    /// <summary> Go back to the pose that the models were made in. The shape of the body stays. </summary>
    public void Reset()
    {
        for (var i = 0; i < _local.Length; ++i)
            _local[i] = Skeleton.Bones[i].Rest;
        _isCurrent = false;
    }

    /// <summary> Take a pose that says for every bone where it is on the character. </summary>
    /// <param name="transforms"> In the order of the bones of the skeleton. </param>
    public void Take(ReadOnlySpan<BoneTransform> transforms)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(transforms.Length, _local.Length);
        for (var i = 0; i < _local.Length; ++i)
            _local[i] = Skeleton.Bones[i].Parent is >= 0 and var parent
                ? GetRelative(transforms[parent], transforms[i])
                : transforms[i];
        _isCurrent = false;
    }

    /// <summary> Take the pose at a time in seconds. Starts again after the end. Bones that it does not name stay. </summary>
    /// <remarks>
    /// Takes what differs from how the bones rest in the body that the clip was made for, like the game. Another body does not
    /// only have other lengths, but some bones also rest in other directions.
    /// </remarks>
    public void ApplyClip(AnimationClip clip, float time)
    {
        var count = clip.FrameCount;
        if (count == 0)
            return;

        var (first, second, amount) = GetFrames(clip, count, time);
        var legRatio = GetClipRatio(clip);
        for (var i = 0; i < clip.Bones.Count; ++i)
        {
            var number = Skeleton.Find(clip.Bones[i]);
            if (number < 0)
                continue;

            var a = clip.Frames[first * clip.Bones.Count + i];
            var b = clip.Frames[second * clip.Bones.Count + i];
            var frame = new BoneTransform(Vector3.Lerp(a.Position, b.Position, amount),
                Normalize(Quaternion.Slerp(a.Rotation, b.Rotation, amount)), Vector3.Lerp(a.Scale, b.Scale, amount));
            var (own, other) = (Skeleton.Bones[number].Rest, clip.Rest[i]);
            var isCenter = CenterBones.Contains(clip.Bones[i]);
            var ratio = isCenter ? legRatio : GetRatio(own.Position.Length(), other.Position.Length());
            if (!clip.IsAdditive)
                frame = Retarget(frame, other, own, ratio, isCenter);

            var current = _local[number];
            if (clip.IsAdditive)
                _local[number] = new BoneTransform(
                    current.Position + Vector3.Transform(frame.Position * ratio, current.Rotation),
                    Normalize(current.Rotation * frame.Rotation), current.Scale * frame.Scale);
            else
                _local[number] = frame;
        }

        _isCurrent = false;
    }

    /// <summary> Take the pose of a file. Bones that it does not name stay as they are compared to their parents. </summary>
    /// <remarks>
    /// The places of the bones are only used when the file is from a body of the same size. Otherwise only the turns are,
    /// and the height of the hips is adjusted to the length of the legs.
    /// </remarks>
    /// <param name="includesScale"> Off by default, as saved scales mostly come from Customize+, which the shape has already. </param>
    public void ApplyFile(PoseFile file, bool includesFace, bool includesScale = false)
    {
        var (ratio, isSameBody) = CompareBody(file);
        // Files from before the faces of Dawntrail turn the bones of the face in ways that do not fit anymore.
        includesFace = includesFace && (Skeleton.Find("j_f_face") < 0 || file.Bones.ContainsKey("j_f_face"));
        var isSameFace = includesFace && isSameBody && IsSameFace(file);

        var model = new BoneTransform[_local.Length];
        for (var i = 0; i < model.Length; ++i)
        {
            var bone = Skeleton.Bones[i];
            var parent = bone.Parent < 0 ? BoneTransform.Identity : model[bone.Parent];
            var result = Combine(parent, _local[i]);
            var isFace = IsFaceBone(bone.Name);
            if (file.Bones.TryGetValue(bone.Name, out var saved) && (includesFace || !isFace))
            {
                if (saved.Rotation is { } rotation)
                    result = result with { Rotation = rotation };
                if (saved.Scale is { } scale && includesScale)
                    result = result with { Scale = scale };
                if (saved.Position is { } position)
                {
                    if (isFace ? isSameFace : isSameBody)
                        result = result with { Position = GetSavedPosition(file, bone, parent, result.Position, position) };
                    else if (CenterBones.Contains(bone.Name))
                        result = result with { Position = position * ratio };
                }
            }

            model[i] = result;
            _local[i] = GetRelative(parent, result);
        }

        _isCurrent = false;
    }

    /// <summary> Where a bone of a file of the same body goes, compared to where its parent went. </summary>
    /// <remarks>
    /// Files that were saved with Customize+ on have what it moved in them already. That would happen a second time with the
    /// shape, and for example make the neck long, so these bones stay where they are compared to their parents.
    /// </remarks>
    private Vector3 GetSavedPosition(PoseFile file, ViewerBone bone, BoneTransform parent, Vector3 own, Vector3 saved)
    {
        if (_shape != null && _shape.Bones.TryGetValue(bone.Name, out var changes)
            && changes.Any(change => change.Translation != Vector3.Zero))
            return own;
        if (bone.Parent < 0
            || file.Bones.GetValueOrDefault(Skeleton.Bones[bone.Parent].Name) is not { Position: { } origin, Rotation: { } turn })
            return saved;

        return parent.Position + Vector3.Transform(Vector3.Transform(saved - origin, Quaternion.Conjugate(turn)), parent.Rotation);
    }

    /// <summary> Give the body another shape. It stays when the pose changes. </summary>
    public void ApplyShape(BodyShape shape)
    {
        _shape = shape;
        _isCurrent = false;
    }

    /// <summary> Turn the head and the eyes to a point. It stays when the pose changes. </summary>
    /// <param name="gaze"> The point is where it is shown, so with the height of the body. </param>
    public void Look(Gaze gaze)
    {
        if (_gaze == gaze)
            return;

        _gaze = gaze;
        _isCurrent = false;
    }

    internal string GazeDescription
        => _gazeSolver.Description;

    /// <summary> The same for bones from somewhere else, without the shape and the height of the body. </summary>
    internal void Look(BoneTransform[] transforms, Gaze gaze)
        => _gazeSolver.Apply(transforms, gaze);

    /// <summary> Where a bone is in the pose without the shape of the body, as pose files store it. </summary>
    public BoneTransform[] GetUnshapedTransforms()
    {
        var result = new BoneTransform[_local.Length];
        Compose(result);
        return result;
    }

    /// <summary> The same, but compared to the parent of each bone. </summary>
    public BoneTransform[] GetLocalTransforms()
        => [.. _local];

    /// <summary> Where a bone is on the character. Follows a close bone if there is none with this name. </summary>
    public Matrix4x4 GetModelMatrix(string bone)
    {
        Update();
        var number = SkeletonBuilder.FindClosest(Skeleton, bone);
        return number < 0 ? Matrix4x4.CreateScale(GetHeight()) : ToMatrix(_posed[number]) * Matrix4x4.CreateScale(GetHeight());
    }

    /// <summary> How the points of each bone move from where they are in the model. </summary>
    /// <param name="attached"> Bones that are not part of the body, such as weapons, and where their models are. </param>
    /// <param name="followed"> For bones that the character lacks, the bone to follow. A close one is used otherwise. </param>
    public Matrix4x4[] GetSkinning(IReadOnlyList<string> modelBones, IReadOnlyDictionary<string, Matrix4x4>? attached = null,
        IReadOnlyDictionary<string, string>? followed = null)
    {
        Update();
        var height = Matrix4x4.CreateScale(GetHeight());
        var result = new Matrix4x4[modelBones.Count];
        for (var i = 0; i < result.Length; ++i)
        {
            var name = modelBones[i];
            if (attached != null && attached.TryGetValue(name, out var matrix))
            {
                result[i] = matrix;
                continue;
            }

            var number = Skeleton.Find(name);
            if (number < 0 && followed != null && followed.TryGetValue(name, out var other))
                number = Skeleton.Find(other);
            if (number < 0 && !_closest.TryGetValue(name, out number))
                _closest[name] = number = SkeletonBuilder.FindClosest(Skeleton, name);
            result[i] = number < 0 ? height : _inverseRest[number] * ToMatrix(_posed[number]) * height;
        }

        return result;
    }

    internal static bool IsFaceBone(string name)
        => name.StartsWith("j_f_", StringComparison.Ordinal) || name.StartsWith("n_f_", StringComparison.Ordinal)
           || name.StartsWith("j_ago", StringComparison.Ordinal);

    internal static Quaternion Normalize(Quaternion rotation)
    {
        var length = rotation.LengthSquared();
        return float.IsFinite(length) && length > 1e-12f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
    }

    private float GetHeight()
        => _shape?.Height ?? 1f;

    private void Update()
    {
        if (_isCurrent)
            return;

        Compose(_posed);
        if (_shape != null)
            for (var i = 0; i < _posed.Length; ++i)
                if (_shape.Bones.TryGetValue(Skeleton.Bones[i].Name, out var changes))
                    foreach (var change in changes)
                        Change(i, change);
        // After the shape, as that can move and turn the head as well.
        _gazeSolver.Apply(_posed, _gaze with { Target = _gaze.Target / Math.Max(GetHeight(), 0.01f) });
        _isCurrent = true;
    }

    private void Compose(BoneTransform[] result)
    {
        for (var i = 0; i < result.Length; ++i)
        {
            var parent = Skeleton.Bones[i].Parent;
            result[i] = parent < 0 ? _local[i] : Combine(result[parent], _local[i]);
        }
    }

    /// <summary> Change a bone. The bones below it only follow in the ways that the change asks for. </summary>
    private void Change(int number, BoneChange change)
    {
        var old = _posed[number];
        var turned = Normalize(old.Rotation * change.Rotation);
        var moved = old.Position + Vector3.Transform(change.Translation, old.Rotation);
        _posed[number] = new BoneTransform(moved, turned, old.Scale * change.Scale);
        if (!change.MovesChildren && !change.TurnsChildren && !change.ScalesChildren)
            return;

        var origin = change.MovesChildren ? moved : old.Position;
        var rotation = change.TurnsChildren ? turned : old.Rotation;
        var scale = change.ScalesChildren ? change.ChildScale : Vector3.One;
        var back = Quaternion.Conjugate(old.Rotation);
        Array.Clear(_isBelow);
        _isBelow[number] = true;
        for (var i = number + 1; i < _posed.Length; ++i)
        {
            var parent = Skeleton.Bones[i].Parent;
            if (parent < 0 || !_isBelow[parent])
                continue;

            _isBelow[i] = true;
            var child = _posed[i];
            _posed[i] = new BoneTransform(
                origin + Vector3.Transform(Vector3.Transform(child.Position - old.Position, back) * scale, rotation),
                Normalize(rotation * back * child.Rotation), child.Scale * scale);
        }
    }

    /// <summary> Bring the transform of a bone over from another race. One that rests there also rests here. </summary>
    private static BoneTransform Retarget(BoneTransform frame, BoneTransform other, BoneTransform own, float ratio, bool isCenter)
        => new(isCenter ? frame.Position * ratio : own.Position + (frame.Position - other.Position) * ratio,
            Normalize(own.Rotation * Quaternion.Conjugate(other.Rotation) * frame.Rotation),
            Divide(own.Scale * frame.Scale, other.Scale));

    private static (int First, int Second, float Amount) GetFrames(AnimationClip clip, int count, float time)
    {
        // The last frame of a movement that repeats is the same as the first one.
        var position = time * clip.FramesPerSecond;
        if (count == 1 || !float.IsFinite(position))
            return (0, 0, 0);

        position %= count - 1;
        if (position < 0)
            position += count - 1;
        var first = Math.Min((int)position, count - 2);
        return (first, first + 1, position - first);
    }

    /// <summary> How long the legs are compared to the ones that the movement was made for. </summary>
    private float GetClipRatio(AnimationClip clip)
    {
        float own = 0, other = 0;
        for (var i = 0; i < clip.Bones.Count && !clip.IsAdditive; ++i)
        {
            var number = Skeleton.Find(clip.Bones[i]);
            if (number < 0 || clip.Bones[i] is not ("j_asi_b_l" or "j_asi_c_l" or "j_asi_d_l"))
                continue;

            own += Skeleton.Bones[number].Rest.Position.Length();
            other += clip.Rest[i].Position.Length();
        }

        return GetRatio(own, other);
    }

    private static float GetRatio(float own, float other)
        => own > 0.01f && other > 0.01f && own / other is > 0.2f and < 5f ? own / other : 1f;

    /// <summary> How long the legs are compared to the ones in the file, and if the bodies have the same size. </summary>
    private (float Ratio, bool IsSame) CompareBody(PoseFile file)
    {
        string[][] limbs =
        [
            ["j_asi_a_l", "j_asi_b_l", "j_asi_c_l", "j_asi_d_l"], ["j_asi_a_r", "j_asi_b_r", "j_asi_c_r", "j_asi_d_r"],
            ["j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao"], ["j_ude_a_l", "j_ude_b_l", "j_te_l"],
            ["j_ude_a_r", "j_ude_b_r", "j_te_r"]
        ];
        float own = 0, other = 0;
        var differences = new List<float>();
        foreach (var limb in limbs)
            for (var i = 1; i < limb.Length; ++i)
            {
                int a = Skeleton.Find(limb[i - 1]), b = Skeleton.Find(limb[i]);
                if (a < 0 || b < 0 || file.Bones.GetValueOrDefault(limb[i - 1]).Position is not { } start
                    || file.Bones.GetValueOrDefault(limb[i]).Position is not { } end)
                    continue;

                float length = Vector3.Distance(_rest[a].Position, _rest[b].Position), saved = Vector3.Distance(start, end);
                if (length < 0.001f)
                    continue;

                differences.Add(Math.Abs(saved / length - 1));
                if (limb.Length == 4)
                    (own, other) = (own + length, other + saved);
            }

        // Most have to fit, as people also move single bones.
        differences.Sort();
        return (GetRatio(own, other), differences.Count > 0 && differences[differences.Count / 2] < 0.01f);
    }

    /// <summary> Whether the bones of the face are mostly where they are on this one, compared to the head. </summary>
    private bool IsSameFace(PoseFile file)
    {
        var head = Skeleton.Find("j_kao");
        if (head < 0 || file.Bones.GetValueOrDefault("j_kao") is not { Position: { } origin, Rotation: { } turn })
            return false;

        var distances = new List<float>();
        for (var i = 0; i < _rest.Length; ++i)
            if (IsFaceBone(Skeleton.Bones[i].Name) && file.Bones.GetValueOrDefault(Skeleton.Bones[i].Name).Position is { } saved)
                distances.Add(Vector3.Distance(Vector3.Transform(saved - origin, Quaternion.Conjugate(turn)),
                    GetRelative(_rest[head] with { Scale = Vector3.One }, _rest[i]).Position));

        distances.Sort();
        return distances.Count > 0 && distances[distances.Count / 2] < 0.005f;
    }

    private static BoneTransform Combine(BoneTransform parent, BoneTransform child)
        => new(parent.Position + Vector3.Transform(child.Position * parent.Scale, parent.Rotation),
            Normalize(parent.Rotation * child.Rotation), parent.Scale * child.Scale);

    private static BoneTransform GetRelative(BoneTransform parent, BoneTransform child)
    {
        var back = Quaternion.Conjugate(parent.Rotation);
        return new BoneTransform(Divide(Vector3.Transform(child.Position - parent.Position, back), parent.Scale),
            Normalize(back * child.Rotation), Divide(child.Scale, parent.Scale));
    }

    private static Vector3 Divide(Vector3 value, Vector3 by)
    {
        return new Vector3(Divided(value.X, by.X), Divided(value.Y, by.Y), Divided(value.Z, by.Z));

        static float Divided(float value, float by)
            => Math.Abs(by) < 1e-6f ? value : value / by;
    }

    private static Matrix4x4 ToMatrix(BoneTransform transform)
        => Matrix4x4.CreateScale(transform.Scale) * Matrix4x4.CreateFromQuaternion(transform.Rotation)
           * Matrix4x4.CreateTranslation(transform.Position);
}

/// <summary> Puts the bones of a character together. </summary>
public static class SkeletonBuilder
{
    /// <summary> For bones that a character may lack, the bones to follow instead. The first one that exists is used. </summary>
    /// <remarks> A star stands for the side, _l or _r. </remarks>
    private static readonly (string Start, string[] Followed)[] Neighbours =
    [
        ("j_kami", ["j_kao"]), ("j_ex_h", ["j_kao"]), ("j_ex_met", ["j_kao"]), ("j_f_", ["j_f_face", "j_kao"]),
        ("n_f_", ["j_f_face", "j_kao"]), ("j_ago", ["j_f_ago", "j_kao"]), ("j_mimi", ["j_kao"]), ("j_zer", ["j_kao"]),
        ("n_ear", ["j_mimi*", "j_kao"]), ("j_kao", ["j_kubi", "j_sebo_c"]), ("j_kubi", ["j_sebo_c"]),
        ("j_ex_top", ["j_sebo_c", "j_sebo_b"]), ("j_mune", ["j_sebo_b", "j_sebo_c"]), ("iv_c_mune", ["j_mune*", "j_sebo_b"]),
        ("n_hkata", ["j_ude_a*"]), ("n_kataarmor", ["n_hkata*", "j_ude_a*"]), ("iv_nitoukin", ["j_ude_a*"]),
        ("n_hhiji", ["j_ude_b*"]), ("n_hijisoubi", ["n_hhiji*", "j_ude_b*"]), ("n_hte", ["j_ude_b*"]),
        ("n_buki_tate", ["n_hte*", "j_ude_b*"]), ("n_buki", ["j_te*"]), ("j_hito", ["j_te*"]), ("j_naka", ["j_te*"]),
        ("j_kusu", ["j_te*"]), ("j_ko_", ["j_te*"]), ("j_oya", ["j_te*"]), ("iv_hito", ["j_hito_b*", "j_te*"]),
        ("iv_naka", ["j_naka_b*", "j_te*"]), ("iv_kusu", ["j_kusu_b*", "j_te*"]), ("iv_ko_", ["j_ko_b*", "j_te*"]),
        ("iv_oya", ["j_oya_b*", "j_te*"]), ("j_te", ["j_ude_b*"]), ("j_ude", ["j_sako*", "j_sebo_c"]), ("j_sako", ["j_sebo_c"]),
        ("iv_asi", ["j_asi_e*", "j_asi_d*"]), ("j_asi", ["j_kosi"]), ("n_hizasoubi", ["j_asi_b*"]), ("iv_daitai", ["j_asi_a*"]),
        ("ya_daitai", ["j_asi_a*"]), ("iv_fukubu", ["j_sebo_a", "j_kosi"]), ("j_buki_sebo", ["j_sebo_c"]),
        ("j_sebo", ["j_kosi"])
    ];

    /// <summary> Put skeletons on top of the one of the body. The later ones repeat the bones that they are attached to. </summary>
    public static ViewerSkeleton Merge(ViewerSkeleton body, params IEnumerable<ViewerSkeleton> others)
    {
        var bones = new List<ViewerBone>(body.Bones);
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < bones.Count; ++i)
            numbers.TryAdd(bones[i].Name, i);

        foreach (var other in others)
        {
            foreach (var bone in other.Bones)
            {
                if (numbers.ContainsKey(bone.Name))
                    continue;

                // Parents come first, so that they are always there already.
                var parent = bone.Parent < 0 ? -1 : numbers[other.Bones[bone.Parent].Name];
                numbers.Add(bone.Name, bones.Count);
                bones.Add(bone with { Parent = parent });
            }
        }

        return new ViewerSkeleton(bones);
    }

    /// <summary> The number of a bone, or of the one that it most likely moves with, or -1 without any. </summary>
    public static int FindClosest(ViewerSkeleton skeleton, string name)
    {
        var number = skeleton.Find(name);
        if (number >= 0)
            return number;

        var side = name.EndsWith("_l", StringComparison.Ordinal) || name.EndsWith("_r", StringComparison.Ordinal) ? name[^2..] : "";
        // Chains count up with letters, so that j_sk_b_c_l hangs on j_sk_b_b_l.
        var stem = name[..^side.Length];
        if (stem.Length > 2 && stem[^2] == '_')
            for (var letter = (char)(stem[^1] - 1); letter is >= 'a' and <= 'z'; --letter)
                if ((number = skeleton.Find($"{stem[..^1]}{letter}{side}")) >= 0)
                    return number;

        foreach (var (start, followed) in Neighbours)
        {
            if (!name.StartsWith(start, StringComparison.Ordinal))
                continue;

            foreach (var other in followed)
                if ((number = skeleton.Find(other.Replace("*", side))) >= 0)
                    return number;
        }

        foreach (var other in (string[])["j_kosi", "n_hara", "n_root"])
            if ((number = skeleton.Find(other)) >= 0)
                return number;
        return -1;
    }
}
