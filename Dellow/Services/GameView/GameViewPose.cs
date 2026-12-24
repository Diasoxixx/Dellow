using Dellow.Services.ModelViewer;

namespace Dellow.Services.GameView;

/// <summary> The bones of one of the skeletons that the game puts together to a character. </summary>
/// <param name="Bones"> With where they rest compared to their parents. </param>
internal sealed record GameViewSkeletonPart(IReadOnlyList<ViewerBone> Bones);

/// <summary>
/// Works out where the bones of a character go for a pose from a file, or to look at something. The game has skeletons of their
/// own for the face, the hair and some gear, which repeat the bones that they hang on. Here they are one, so that they always
/// stay together.
/// </summary>
internal sealed class GameViewPose
{
    private readonly ViewerPose _pose;
    private readonly int[][] _numbers;
    private readonly BoneTransform[] _current;
    private readonly BoneTransform[] _before;
    private readonly bool[] _isKnown;

    public GameViewPose(IReadOnlyList<GameViewSkeletonPart> parts, BodyShape? shape)
    {
        if (parts.Count == 0)
            throw new InvalidDataException("The character has no skeleton.");

        var skeletons = parts.Select(part => new ViewerSkeleton(part.Bones)).ToArray();
        var skeleton = SkeletonBuilder.Merge(skeletons[0], skeletons.Skip(1));
        _pose = new ViewerPose(skeleton);
        if (shape != null)
            _pose.ApplyShape(shape);
        _numbers = parts.Select(part => part.Bones.Select(bone => skeleton.Find(bone.Name)).ToArray()).ToArray();
        _current = new BoneTransform[skeleton.Bones.Count];
        _before = new BoneTransform[_current.Length];
        _isKnown = new bool[_current.Length];
    }

    public string GazeDescription
        => _pose.GazeDescription;

    /// <summary> Changes where the bones are now to where they are in the file. Others go along with their parents. </summary>
    /// <param name="file"> Without one, only what the character needs to look somewhere moves. </param>
    /// <param name="parts"> For every part and bone, where it is on the character. Their sizes stay the same. </param>
    /// <returns> False if the bones make no sense. Nothing is changed then. </returns>
    public bool Apply(PoseFile? file, Gaze gaze, BoneTransform[][] parts)
    {
        Array.Clear(_isKnown);
        for (var part = 0; part < _numbers.Length; ++part)
            for (var i = 0; i < _numbers[part].Length; ++i)
            {
                var number = _numbers[part][i];
                // The body comes first and has the bones that the others repeat.
                if (_isKnown[number])
                    continue;
                _isKnown[number] = true;
                _current[number] = parts[part][i];
                if (!IsUsable(_current[number]))
                    return false;
            }

        _current.CopyTo(_before, 0);
        var result = _current;
        if (file != null)
        {
            _pose.Take(_current);
            _pose.ApplyFile(file, true);
            result = _pose.GetUnshapedTransforms();
        }

        _pose.Look(result, gaze);
        if (!result.All(IsUsable))
            return false;

        for (var part = 0; part < _numbers.Length; ++part)
            for (var i = 0; i < _numbers[part].Length; ++i)
            {
                var number = _numbers[part][i];
                var transform = result[number];
                if (file == null && transform == _before[number])
                    continue;
                parts[part][i] = parts[part][i] with { Position = transform.Position, Rotation = transform.Rotation };
            }

        return true;
    }

    private static bool IsUsable(BoneTransform transform)
        => float.IsFinite(transform.Position.LengthSquared()) && transform.Position.LengthSquared() < 1e6f
           && transform.Rotation.LengthSquared() is > 0.5f and < 2f
           && float.IsFinite(transform.Scale.LengthSquared()) && transform.Scale.LengthSquared() < 1e6f;
}
