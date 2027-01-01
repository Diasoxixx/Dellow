using Dalamud.Game.ClientState.Conditions;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace Dellow.Services.World;

/// <summary> Whom other players target. Only for the main thread. </summary>
internal static class Targeters
{
    /// <summary>
    /// Dalamud only tells where the head of another player turns to. Without a model it may not turn anymore, so the target that the
    /// server sends counts as well.
    /// </summary>
    public static unsafe bool IsTargeting(IGameObject other, ulong target)
        => other.TargetObjectId == target || ((Character*)other.Address)->TargetId == target;

    public static bool IsInDuty
        => Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95];
}
