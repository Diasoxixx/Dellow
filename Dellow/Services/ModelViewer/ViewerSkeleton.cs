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

    /// <summary> The same movement, but made for a body with the bones of this skeleton. </summary>
    public AnimationClip WithRest(ViewerSkeleton skeleton)
        => this with
        {
            Rest = Bones.Select((bone, i) => skeleton.Find(bone) is var number and >= 0 ? skeleton.Bones[number].Rest : Rest[i])
                .ToArray()
        };
}
