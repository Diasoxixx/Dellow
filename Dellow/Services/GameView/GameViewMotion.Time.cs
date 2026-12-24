using FFXIVClientStructs.Havok.Animation.Playback.Control.Default;
using NativeSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;

namespace Dellow.Services.GameView;

internal sealed unsafe partial class GameViewMotion
{
    private const int MaxControls = 80;
    // The parts of the character have files of their own for the same movement, which are equally long.
    private const float DurationTolerance = 0.05f;
    private const float EndGap = 0.001f;

    private float _time;
    private float? _requestedTime;
    // For the same movement on the next look.
    private float? _pausedTime;

    /// <summary> The length of what the body does now in seconds, or zero if it stands still or is in a pose. </summary>
    public float Duration { get; private set; }

    /// <summary> Where the movement is, in seconds. Setting it is most useful while it is paused. </summary>
    public float Time
    {
        get => _requestedTime ?? _time;
        set => _requestedTime = float.IsFinite(value) ? value : null;
    }

    private void UpdateTime(NativeSkeleton* skeleton)
    {
        var control = _poseFile != null ? null : FindMainControl(skeleton);
        if (control == null)
        {
            Duration = _time = 0f;
            // Stays for an animation that is still loading.
            return;
        }

        Duration = GetDuration(control);
        if (_requestedTime is { } requested && !IsBlending)
        {
            _requestedTime = null;
            var time = Math.Clamp(requested, 0f, Math.Max(Duration - EndGap, 0f));
            for (var part = 0; part < skeleton->PartialSkeletonCount; ++part)
                foreach (var other in GetControls(skeleton, part))
                    if (Math.Abs(GetDuration((hkaDefaultAnimationControl*)other) - Duration) < DurationTolerance)
                        ((hkaDefaultAnimationControl*)other)->LocalTime = time;
        }

        _time = float.IsFinite(control->LocalTime) ? Math.Clamp(control->LocalTime, 0f, Duration) : 0f;
        if (!IsPaused)
            _pausedTime = null;
        else if (!IsBlending)
            _pausedTime = _time;
    }

    /// <summary> The movement of the body that is seen the most, as they fade into each other. </summary>
    private static hkaDefaultAnimationControl* FindMainControl(NativeSkeleton* skeleton)
    {
        hkaDefaultAnimationControl* result = null;
        foreach (var control in GetControls(skeleton, 0))
            if (result == null || ((hkaDefaultAnimationControl*)control)->Weight > result->Weight)
                result = (hkaDefaultAnimationControl*)control;
        return result;
    }

    private static List<nint> GetControls(NativeSkeleton* skeleton, int part)
    {
        var result = new List<nint>();
        var animated = skeleton->PartialSkeletons[part].GetHavokAnimatedSkeleton(0);
        if (animated == null)
            return result;

        var controls = animated->AnimationControls;
        if (controls.Data == null || controls.Length is <= 0 or > MaxControls)
            return result;

        for (var i = 0; i < controls.Length; ++i)
        {
            var control = controls.Data[i].Value;
            if (control != null && GetDuration(control) > 0f)
                result.Add((nint)control);
        }

        return result;
    }

    private static float GetDuration(hkaDefaultAnimationControl* control)
    {
        var binding = control->Binding.ptr;
        var animation = binding == null ? null : binding->Animation.ptr;
        return animation != null && animation->Duration is > 0f and < 3600f ? animation->Duration : 0f;
    }
}
