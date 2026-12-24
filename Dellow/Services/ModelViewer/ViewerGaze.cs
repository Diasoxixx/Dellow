namespace Dellow.Services.ModelViewer;

/// <summary> Where a character looks. </summary>
public enum GazeKind
{
    /// <summary> Where the pose or animation has it look. </summary>
    Natural,
    HeadAndEyes,
    Head,
    Eyes
}

/// <param name="Target"> The point to look at, on the character. </param>
public readonly record struct Gaze(Vector3 Target, GazeKind Kind)
{
    public static readonly Gaze Natural = new(Vector3.Zero, GazeKind.Natural);
}

/// <summary>
/// Turns the neck, the head and the eyes of a character to a point, as far as they can go. The directions only depend on the
/// chest and the point, so doing it twice changes nothing.
/// </summary>
internal sealed class GazeSolver
{
    private const float Degree = MathF.PI / 180f;
    private const string EyePrefix = "j_f_eye";
    // The rest of the turn is up to the head itself.
    private const float NeckPart = 0.4f;
    // The head moves the eyes, so where it has to turn is only known after it did.
    private const int HeadSteps = 3;
    // Closer than that, a character would cross its eyes.
    private const float MinimumEyeDistance = 0.8f;
    private const float MinimumDistance = 0.02f;

    // For faces without eyes that can move.
    private static readonly Vector3 UsualEyes = new(0f, 0.06f, 0.08f);
    private static readonly Limit HeadLimit = new(65f * Degree, 35f * Degree);
    private static readonly Limit EyeLimit = new(24f * Degree, 13f * Degree);

    // Nobody turns the head to someone behind them, so it goes back between these.
    private const float FadeStart = 110f * Degree;
    private const float FadeEnd = 165f * Degree;

    /// <summary> How far something turns to the sides and up or down, in radians. </summary>
    private readonly record struct Limit(float Side, float Height);

    /// <summary> A bone and the ones that go along with it. </summary>
    private readonly record struct Joint(int Bone, int[] Moved);

    private readonly BoneTransform[] _rest;
    private readonly int _chest;
    private readonly Joint? _neck;
    private readonly Joint? _head;
    private readonly Joint[] _eyes;
    // Compared to the head, in the pose that the models were made in.
    private readonly Vector3 _eyeCenter;

    /// <param name="rest"> Where the bones are on the character in the pose that the models were made in. It looks along Z. </param>
    public GazeSolver(ViewerSkeleton skeleton, BoneTransform[] rest)
    {
        _rest = rest;
        _head = Find("j_kao");
        _neck = Find("j_kubi");
        _chest = skeleton.Find("j_sebo_c");
        _eyes = [.. new[] { "l", "r" }.Select(FindEye).OfType<Joint>()];
        _eyeCenter = _head is not { } head ? Vector3.Zero
            : _eyes.Length == 0 ? UsualEyes
            : _eyes.Aggregate(Vector3.Zero, (sum, eye) => sum + rest[eye.Bone].Position) / _eyes.Length - rest[head.Bone].Position;
        return;

        Joint? Find(string name)
            => skeleton.Find(name) is >= 0 and var bone ? new Joint(bone, GetMoved(bone, _ => true)) : null;

        // The eyeball has the center that the eye turns around. The iris follows it, but not the lids.
        Joint? FindEye(string side)
        {
            var parts = new[] { $"{EyePrefix}_{side}", $"{EyePrefix}puru_{side}" }.Select(skeleton.Find).Where(bone => bone >= 0).ToArray();
            return parts.Length == 0 ? null
                : new Joint(parts[0], [.. parts.SelectMany(part => GetMoved(part, name => name.StartsWith(EyePrefix, StringComparison.Ordinal))).Distinct()]);
        }

        int[] GetMoved(int root, Func<string, bool> isPart)
        {
            var moved = new HashSet<int> { root };
            for (var i = root + 1; i < skeleton.Bones.Count; ++i)
                if (moved.Contains(skeleton.Bones[i].Parent) && isPart(skeleton.Bones[i].Name))
                    moved.Add(i);
            return [.. moved];
        }
    }

    /// <summary> Which bones are there, for the log. </summary>
    public string Description
        => $"head {_head != null}, neck {_neck != null}, chest {_chest >= 0}, eyes {_eyes.Length} at {_eyeCenter}";

    /// <param name="bones"> Where the bones are on the character. They are changed. </param>
    public void Apply(BoneTransform[] bones, Gaze gaze)
    {
        if (gaze.Kind == GazeKind.Natural || _head is not { } head || !float.IsFinite(gaze.Target.LengthSquared()))
            return;

        if (gaze.Kind != GazeKind.Eyes)
        {
            var body = GetTurn(bones, _chest >= 0 ? _chest : 0);
            for (var step = 0; step < HeadSteps; ++step)
            {
                if (GetDirection(GetEyeCenter(bones, head.Bone), gaze.Target, body, HeadLimit) is not { } wanted)
                    break;
                if (_neck is { } neck && step == 0)
                    TurnTo(bones, neck, GetForward(bones, neck.Bone), Lean(body, wanted));
                TurnTo(bones, head, GetForward(bones, head.Bone), wanted);
            }
        }

        if (gaze.Kind == GazeKind.Head)
            return;

        var face = GetTurn(bones, head.Bone);
        var center = GetEyeCenter(bones, head.Bone);
        var target = gaze.Target;
        var distance = Vector3.Distance(target, center);
        if (distance is > MinimumDistance and < MinimumEyeDistance)
            target = center + (target - center) * (MinimumEyeDistance / distance);
        foreach (var eye in _eyes)
            if (GetDirection(bones[eye.Bone].Position, target, face, EyeLimit) is { } wanted)
                TurnTo(bones, eye, GetForward(bones, eye.Bone), wanted);
    }

    private Vector3 GetEyeCenter(BoneTransform[] bones, int head)
        => bones[head].Position + Vector3.Transform(_eyeCenter * bones[head].Scale, GetTurn(bones, head));

    /// <summary> How a bone is turned compared to the pose that the models were made in. </summary>
    private Quaternion GetTurn(BoneTransform[] bones, int bone)
        => ViewerPose.Normalize(bones[bone].Rotation * Quaternion.Conjugate(_rest[bone].Rotation));

    private Vector3 GetForward(BoneTransform[] bones, int bone)
        => Vector3.Transform(Vector3.UnitZ, GetTurn(bones, bone));

    /// <summary> The neck only goes a part of the way from the chest. </summary>
    private static Vector3 Lean(Quaternion body, Vector3 wanted)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, body);
        return Vector3.Transform(forward, Quaternion.Slerp(Quaternion.Identity, GetShortestTurn(forward, wanted), NeckPart));
    }

    /// <summary> The direction to a point, but not further from the front than the limit. </summary>
    private static Vector3? GetDirection(Vector3 from, Vector3 target, Quaternion front, Limit limit)
    {
        var distance = Vector3.Distance(from, target);
        if (!(distance > MinimumDistance))
            return null;

        var direction = Vector3.Transform((target - from) / distance, Quaternion.Conjugate(front));
        var angle = MathF.Acos(Math.Clamp(direction.Z, -1f, 1f));
        var side = new Vector2(direction.X, direction.Y);
        if (side.LengthSquared() < 1e-10f)
            return Vector3.Transform(Vector3.UnitZ, front);

        side = Vector2.Normalize(side);
        var most = 1f / new Vector2(side.X / limit.Side, side.Y / limit.Height).Length();
        var fade = Math.Clamp((angle - FadeStart) / (FadeEnd - FadeStart), 0f, 1f);
        angle = Math.Min(angle, most) * (1f - fade * fade * (3f - 2f * fade));
        return Vector3.Transform(new Vector3(side * MathF.Sin(angle), MathF.Cos(angle)), front);
    }

    private static void TurnTo(BoneTransform[] bones, Joint joint, Vector3 from, Vector3 to)
    {
        var turn = GetShortestTurn(from, to);
        var center = bones[joint.Bone].Position;
        foreach (var number in joint.Moved)
        {
            var bone = bones[number];
            bones[number] = bone with
            {
                Position = center + Vector3.Transform(bone.Position - center, turn),
                Rotation = ViewerPose.Normalize(turn * bone.Rotation)
            };
        }
    }

    /// <summary> Does not tilt anything, so a head that leans to the side still does. </summary>
    private static Quaternion GetShortestTurn(Vector3 from, Vector3 to)
    {
        var dot = Vector3.Dot(from, to);
        // There is no shortest way to the opposite direction.
        return dot < -0.9999f ? Quaternion.Identity : ViewerPose.Normalize(new Quaternion(Vector3.Cross(from, to), 1f + dot));
    }
}
