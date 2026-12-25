namespace Dellow.Services.ModelViewer;

/// <summary> Where a bone is, compared to its parent. Scales first, then turns, then moves. </summary>
public readonly record struct BoneTransform(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static readonly BoneTransform Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
}

/// <param name="Parent"> The number of the parent in the same list, or -1. Parents come before their children. </param>
/// <param name="Rest"> The transform in the pose that the models were made in. </param>
public sealed record ViewerBone(string Name, int Parent, BoneTransform Rest);

/// <summary> The bones of a character. </summary>
public sealed class ViewerSkeleton
{
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);

    /// <param name="bones"> Parents have to come before their children. </param>
    public ViewerSkeleton(IReadOnlyList<ViewerBone> bones)
    {
        Bones = bones;
        for (var i = 0; i < bones.Count; ++i)
            _numbers.TryAdd(bones[i].Name, i);
    }

    public IReadOnlyList<ViewerBone> Bones { get; }

    /// <summary> The number of a bone, or -1. </summary>
    public int Find(string name)
        => _numbers.GetValueOrDefault(name, -1);
}

/// <summary> A movement, read out into single pictures. </summary>
/// <param name="Bones"> The names of the bones that it moves. </param>
/// <param name="Frames"> The transforms of all of these bones for the first frame, then for the second one, and so on. </param>
/// <param name="IsAdditive"> Whether it only says how to change another pose. </param>
/// <param name="Rest"> How these bones rest in the skeleton that the movement was made for. </param>
public sealed record AnimationClip(string Name, float FramesPerSecond, IReadOnlyList<string> Bones, BoneTransform[] Frames,
    bool IsAdditive, IReadOnlyList<BoneTransform> Rest)
{
    public int FrameCount
        => Bones.Count == 0 ? 0 : Frames.Length / Bones.Count;

    // Less than this cannot be seen.
    private const float MaximumTurn = 0.5f * MathF.PI / 180f;
    private const float MaximumMove = 0.001f;
    private const float BlendSeconds = 0.3f;

    /// <summary> Whether the end is the same as the start, so that nothing jumps when it repeats. </summary>
    public bool IsSeamless
        => FrameCount < 2 || Enumerable.Range(0, Bones.Count).All(i => IsClose(Frames[i], Frames[^(Bones.Count - i)]));

    /// <summary>
    /// The same movement, but with an end that goes back to the start. Not all that repeat end where they start.
    /// Without this, the character would twitch every time. One that is too short for it becomes a still pose.
    /// </summary>
    public AnimationClip MakeSeamless()
    {
        if (IsSeamless)
            return this;

        var (bones, last) = (Bones.Count, FrameCount - 1);
        var count = (int)(BlendSeconds * FramesPerSecond);
        if (last < count * 2)
            return this with { Frames = Frames[..bones] };

        var frames = Frames.ToArray();
        for (var step = 1; step <= count; ++step)
        {
            var amount = step / (float)count;
            amount *= amount * (3f - 2f * amount);
            for (var i = 0; i < bones; ++i)
            {
                ref var frame = ref frames[(last - count + step) * bones + i];
                var start = Frames[i];
                frame = new BoneTransform(Vector3.Lerp(frame.Position, start.Position, amount),
                    ViewerPose.Normalize(Quaternion.Slerp(frame.Rotation, start.Rotation, amount)),
                    Vector3.Lerp(frame.Scale, start.Scale, amount));
            }
        }

        return this with { Frames = frames };
    }

    private static bool IsClose(BoneTransform left, BoneTransform right)
        => Vector3.Distance(left.Position, right.Position) < MaximumMove && Vector3.Distance(left.Scale, right.Scale) < MaximumMove
            && Math.Abs(Quaternion.Dot(left.Rotation, right.Rotation)) > MathF.Cos(MaximumTurn / 2f) - 1e-6f;

    /// <summary>
    /// How many bones start as far from their parents as they rest. Most bones only turn, so it is almost all of them for the
    /// body that the movement was made for.
    /// </summary>
    public int CountFittingBones()
    {
        var result = 0;
        for (var i = 0; i < Bones.Count && i < Frames.Length; ++i)
        {
            var length = Rest[i].Position.Length();
            if (length > 0.01f && Math.Abs(Frames[i].Position.Length() - length) < Math.Max(length * 0.005f, 0.0002f))
                ++result;
        }

        return result;
    }
}
