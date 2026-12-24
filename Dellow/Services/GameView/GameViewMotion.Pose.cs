using Dalamud.Hooking;
using Dellow.Services.ModelViewer;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using NativeSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;

namespace Dellow.Services.GameView;

internal sealed unsafe partial class GameViewMotion
{
    private const int MaxParts = 64;
    private const int MaxPartBones = 2048;

    /// <summary> A part of the skeleton as it was when the pose was prepared. </summary>
    private readonly record struct PosePart(int Index, nint Skeleton, int BoneCount);

    private sealed record Posing(nint Model, GameViewPose Pose, PosePart[] Parts, BoneTransform[][] Transforms);

    private PoseFile? _poseFile;
    // Whether the pose file was used, so that the character has to start to move again after it.
    private bool _holdsPose;
    private bool _hasGazeFailed;
    private bool _hasLoggedGaze;
    private Posing? _posing;
    private GameViewScene? _posedScene;
    // The game works out where the bones are after the main update, and draws right after. The pose has to go in between.
    private Hook<RenderDelegate>? _renderHook;

    // Passes on more than ClientStructs knows about, like Customize+ does, so that nothing the game hands over gets lost.
    private delegate nint RenderDelegate(nint manager, nint second, nint third, nint fourth);

    /// <summary> Holds the character in a pose from a file, or lets go of it. </summary>
    public void SetPose(PoseFile? pose)
    {
        if (pose == _poseFile)
            return;

        Problem = null;
        _hasFailed = false;
        _poseFile = pose;
    }

    /// <summary> What Customize+ and the character creation change, so that it does not happen twice with some files. </summary>
    public BodyShape? Shape
    {
        get;
        set
        {
            if (ReferenceEquals(field, value))
                return;
            field = value;
            _posing = null;
        }
    }

    private bool Looks
        => Gaze.Kind != GazeKind.Natural && !_hasGazeFailed && float.IsFinite(Gaze.Target.LengthSquared());

    /// <summary> Starts to change the bones once there is a pose, or something to look at. </summary>
    private void UpdatePoseHook(GameViewScene scene)
    {
        if (_poseFile == null && !Looks)
            return;

        _holdsPose |= _poseFile != null;

        _posedScene = scene;
        if (_renderHook != null)
            return;

        var address = (nint)RenderManager.MemberFunctionPointers.Render;
        if (address == nint.Zero)
            throw new InvalidOperationException("The game has another way to draw.");

        // Made anew for each pose, as the newest one is the first to run. Customize+ uses the same place, and has to come after.
        // It knows itself, so that the game can go on even if the hook was removed in the meantime.
        Hook<RenderDelegate>? hook = null;
        hook = Svc.Hook.HookFromAddress<RenderDelegate>(address, (manager, second, third, fourth) =>
        {
            PoseBeforeRender();
            return hook!.OriginalDisposeSafe(manager, second, third, fourth);
        });
        _renderHook = hook;
        hook.Enable();
    }

    private void StopPosing()
    {
        _renderHook?.Dispose();
        _renderHook = null;
        _posedScene = null;
        _posing = null;
    }

    private void PoseBeforeRender()
    {
        try
        {
            if (Svc.Framework.IsInFrameworkUpdateThread && (_poseFile != null || Looks) && _posedScene is { } scene)
                Pose(scene, _poseFile);
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Game view] The pose could not be used: {ex}");
            Problem = _poseFile != null
                ? "The pose does not work on this character."
                : "This character cannot look at the camera.";
            // The hook is running right now, so it only goes away with the next update.
            _hasGazeFailed = true;
            _poseFile = null;
        }
    }

    private void Pose(GameViewScene scene, PoseFile? file)
    {
        // It may have changed since the last update.
        if (!TryGetModel(scene, out var character, out var model) || _shown != ((nint)character, (nint)model))
            return;

        var skeleton = model->Skeleton;
        if (_posing is not { } posing || posing.Model != (nint)model || !IsSame(skeleton, posing.Parts))
        {
            if (Prepare(skeleton, (nint)model) is not { } prepared)
                return;
            _posing = posing = prepared;
        }

        foreach (var (number, part) in posing.Parts.Index())
        {
            var bones = GetBones(GetPose(skeleton, part.Index), part.BoneCount);
            if (bones.IsEmpty)
                return;
            for (var i = 0; i < bones.Length; ++i)
                posing.Transforms[number][i] = Read(bones[i]);
        }

        if (!posing.Pose.Apply(file, GetGaze(skeleton), posing.Transforms))
            return;

        foreach (var (number, part) in posing.Parts.Index())
        {
            var bones = GetBones(GetPose(skeleton, part.Index), part.BoneCount);
            for (var i = 0; i < bones.Length; ++i)
            {
                var (position, rotation, _) = posing.Transforms[number][i];
                ref var bone = ref bones[i];
                (bone.Translation.X, bone.Translation.Y, bone.Translation.Z) = (position.X, position.Y, position.Z);
                (bone.Rotation.X, bone.Rotation.Y, bone.Rotation.Z, bone.Rotation.W) = (rotation.X, rotation.Y, rotation.Z, rotation.W);
            }
        }
    }

    /// <summary> What to look at from the place of the character, which can also be turned, taller or smaller. </summary>
    private Gaze GetGaze(NativeSkeleton* skeleton)
    {
        if (!Looks)
            return Gaze.Natural;

        ref var transform = ref skeleton->Transform;
        var scale = new Vector3(transform.Scale.X, transform.Scale.Y, transform.Scale.Z);
        if (scale is not { X: > 0.05f and < 20f, Y: > 0.05f and < 20f, Z: > 0.05f and < 20f })
            scale = Vector3.One;
        var turn = ViewerPose.Normalize(new Quaternion(transform.Rotation.X, transform.Rotation.Y, transform.Rotation.Z,
            transform.Rotation.W));
        var position = new Vector3(transform.Position.X, transform.Position.Y, transform.Position.Z);
        var target = Vector3.Transform(Gaze.Target - position, Quaternion.Conjugate(turn)) / scale;
        if (!_hasLoggedGaze)
        {
            _hasLoggedGaze = true;
            PluginLog.Information($"[Game view] Looking at the camera: {target}, size {scale}, {_posing?.Pose.GazeDescription}");
        }

        return Gaze with { Target = target };
    }

    /// <summary> Reads the bones, or returns null as long as some of them are missing. </summary>
    private Posing? Prepare(NativeSkeleton* skeleton, nint model)
    {
        var parts = new List<PosePart>();
        var bones = new List<GameViewSkeletonPart>();
        for (var index = 0; index < skeleton->PartialSkeletonCount; ++index)
        {
            var pose = GetPose(skeleton, index);
            var rig = pose == null ? null : pose->Skeleton;
            if (rig == null)
            {
                // Without a body, there is nothing that the other parts could hang on.
                if (index == 0)
                    return null;
                continue;
            }

            var count = rig->Bones.Length;
            if (count is <= 0 or > MaxPartBones || rig->ParentIndices.Length != count || rig->ReferencePose.Length != count
                || rig->Bones.Data == null || rig->ParentIndices.Data == null
                || rig->ReferencePose.Data == null)
                throw new InvalidDataException($"Part {index} of the skeleton has {count} bones that do not fit together.");

            // The game is still building it.
            if (pose->ModelPose.Length != count)
                return null;

            var read = new ViewerBone[count];
            for (var i = 0; i < count; ++i)
            {
                var parent = rig->ParentIndices.Data[i];
                if (parent >= i || parent < -1)
                    throw new InvalidDataException($"Part {index} of the skeleton has its bones in another order.");
                // A name for each, as those without one would all be the same bone.
                var name = rig->Bones.Data[i].Name.String is { Length: > 0 } known ? known : $"unnamed_{index}_{i}";
                read[i] = new ViewerBone(name, parent, Read(rig->ReferencePose.Data[i]));
            }

            parts.Add(new PosePart(index, (nint)rig, count));
            bones.Add(new GameViewSkeletonPart(read));
        }

        return new Posing(model, new GameViewPose(bones, Shape), [.. parts],
            parts.Select(part => new BoneTransform[part.BoneCount]).ToArray());
    }

    private static bool IsSame(NativeSkeleton* skeleton, PosePart[] parts)
    {
        var number = 0;
        for (var index = 0; index < skeleton->PartialSkeletonCount; ++index)
        {
            var pose = GetPose(skeleton, index);
            if (pose == null || pose->Skeleton == null)
                continue;
            if (number >= parts.Length || parts[number++] != new PosePart(index, (nint)pose->Skeleton, pose->ModelPose.Length))
                return false;
        }

        return number == parts.Length;
    }

    private static hkaPose* GetPose(NativeSkeleton* skeleton, int index)
        => skeleton->PartialSkeletons[index].GetHavokPose(0);

    /// <summary> Where the bones are on the character. The game knows then that they were changed. </summary>
    private static Span<hkQsTransformf> GetBones(hkaPose* pose, int count)
    {
        if (pose == null)
            return [];

        var bones = pose->AccessSyncedPoseModelSpace();
        return bones == null || bones->Data == null || bones->Length != count ? [] : new Span<hkQsTransformf>(bones->Data, count);
    }

    private static BoneTransform Read(in hkQsTransformf bone)
        => new(new Vector3(bone.Translation.X, bone.Translation.Y, bone.Translation.Z),
            ViewerPose.Normalize(new Quaternion(bone.Rotation.X, bone.Rotation.Y, bone.Rotation.Z, bone.Rotation.W)),
            new Vector3(bone.Scale.X, bone.Scale.Y, bone.Scale.Z));
}
