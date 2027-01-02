using System.Diagnostics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Penumbra.GameData.Structs;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using BattleNpcSubKind = Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace Dellow.Services.World;

/// <summary>
/// Hides all other players, apart from the kinds of people in the settings. Only this computer sees it.
/// Hidden players stay in the list of the game, so it is still known whom they target. Everything here runs on the main thread.
/// </summary>
internal sealed class CrowdHider : IDisposable
{
    private const VisibilityFlags Invisible = VisibilityFlags.Model | VisibilityFlags.Nameplate;
    // The same limits as for writing down looks: at most about a hundredth of the time.
    private const long ShortestSyncIntervalMs = 250;
    private const long LongestSyncIntervalMs = 2_000;
    private const int IntervalPerDuration = 100;
    private const long CompanyIntervalMs = 3_000;
    private const uint MaximumMembers = 512;

    private readonly Dellow _dellow;
    private readonly CrowdRules _rules = new();
    private readonly List<CrowdEntry> _entries = [];
    private readonly HashSet<nint> _chosen = [];
    // Who was hidden here, by address. The game can hide someone as well, and that is left alone.
    private readonly HashSet<nint> _hidden = [];
    private readonly HashSet<nint> _present = [];
    private IReadOnlySet<nint> _synced = new HashSet<nint>();
    private long _nextSyncCheck;
    private readonly HashSet<ulong> _members = [];
    private long _nextCompanyCheck;
    private bool _hasFailed;

    public CrowdHider(Dellow dellow)
    {
        _dellow = dellow;
        Svc.Framework.Update += OnUpdate;
    }

    private CrowdSettings Settings
        => _dellow.Configuration.Crowd;

    /// <summary> Why nobody is hidden although it is turned on, or null. </summary>
    public string? Problem
        => _hasFailed ? "Something went wrong, so everyone is shown. Turn it off and on again to try it once more." : null;

    public int HiddenPeople { get; private set; }

    public void SetOn(bool isOn)
    {
        _hasFailed = false;
        _dellow.Configuration.HidesCrowd = isOn;
        _dellow.Configuration.Save();
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnUpdate;
        ShowEveryone();
    }

    private void OnUpdate(IFramework framework)
    {
        if (!_dellow.Configuration.HidesCrowd || _hasFailed)
        {
            ShowEveryone();
            return;
        }

        // GPose has copies of everyone, and the game hides the others by itself.
        if (PluginUtil.IsInGpose())
            return;

        // Nobody should miss the other players in a fight together.
        if (!Player.Available || Targeters.IsInDuty || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
            || Svc.Condition[ConditionFlag.LoggingOut])
        {
            ShowEveryone();
            return;
        }

        // Synced people would be hidden for the first seconds.
        if (!_dellow.CanAskSyncPlugins)
            return;

        try
        {
            var now = Environment.TickCount64;
            ReadSynced(now);
            ReadFreeCompany(now);
            ReadEntries();
            _rules.Choose(_entries, now, Settings.StaySeconds * 1000L, _chosen);
            Apply();
        }
        catch (Exception ex)
        {
            // It would be the same in every frame.
            _hasFailed = true;
            PluginLog.Error($"[Crowd] The other players cannot be hidden: {ex}");
            ShowEveryone();
        }
    }

    private void ReadSynced(long now)
    {
        if (!Settings.KeepsSynced || now < _nextSyncCheck)
            return;

        var start = Stopwatch.GetTimestamp();
        _synced = _dellow.IpcManager.GetMarePairedAddresses();
        var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _nextSyncCheck = now + Math.Clamp((long)(duration * IntervalPerDuration), ShortestSyncIntervalMs, LongestSyncIntervalMs);
    }

    /// <summary> The game only has the list after it was opened, and not always all of it. The tags are there without it. </summary>
    private unsafe void ReadFreeCompany(long now)
    {
        if (!Settings.KeepsFreeCompany || now < _nextCompanyCheck)
            return;

        _nextCompanyCheck = now + CompanyIntervalMs;
        var list = InfoProxyFreeCompanyMember.Instance();
        if (list == null || list->CharData == null || list->EntryCount is 0 or > MaximumMembers)
            return;

        _members.Clear();
        foreach (ref readonly var member in list->CharDataSpan)
            if (member.ContentId != 0)
                _members.Add(member.ContentId);
    }

    private unsafe bool IsWanted(IGameObject other, IGameObject own, uint? highlighted)
    {
        var character = (Character*)other.Address;
        return highlighted == other.EntityId
               || Settings.KeepsTargeters && Targeters.IsTargeting(other, own.GameObjectId)
               || Settings.KeepsSynced && _synced.Contains(other.Address)
               || Settings.KeepsFriends && character->IsFriend
               || Settings.KeepsParty && (character->IsPartyMember || character->IsAllianceMember)
               || Settings.KeepsFreeCompany && IsInFreeCompany(character, (Character*)own.Address);
    }

    private unsafe bool IsInFreeCompany(Character* character, Character* own)
    {
        // The list stays after someone else logged in, and has the own character as well.
        if (_members.Contains(own->ContentId) && _members.Contains(character->ContentId))
            return true;

        return own->FreeCompanyTag[0] != 0 && character->HomeWorld == own->HomeWorld && character->FreeCompanyTag.SequenceEqual(own->FreeCompanyTag);
    }

    private void ReadEntries()
    {
        _entries.Clear();
        var own = Player.Object!;
        var highlighted = _dellow.TargeterWatch.Highlighted;
        // After these come the copies for cutscenes and the windows of the game.
        for (var i = 0; i < ObjectIndex.CutsceneStart.Index; ++i)
        {
            if (Svc.Objects[i] is not { } other || other.Address == own.Address || GetMember(other) is not { } member)
                continue;

            var isWanted = member == CrowdMember.Player && IsWanted(other, own, highlighted);
            _entries.Add(new CrowdEntry(i, other.Address, member, other.EntityId, other.OwnerId, isWanted));
        }
    }

    private static CrowdMember? GetMember(IGameObject other)
        => other.ObjectKind switch
        {
            ObjectKind.Pc => CrowdMember.Player,
            ObjectKind.BattleNpc when other is IBattleNpc { BattleNpcKind: BattleNpcSubKind.Pet or BattleNpcSubKind.Buddy } => CrowdMember.Pet,
            ObjectKind.Companion or ObjectKind.Mount or ObjectKind.Ornament => CrowdMember.Follower,
            _ => (CrowdMember?)null
        };

    private unsafe void Apply()
    {
        _present.Clear();
        HiddenPeople = 0;
        foreach (var entry in _entries)
        {
            _present.Add(entry.Address);
            var gameObject = (GameObject*)entry.Address;
            if (!_chosen.Contains(entry.Address))
            {
                // Also if someone else has this place by now.
                if (_hidden.Remove(entry.Address))
                    gameObject->RenderFlags &= ~Invisible;
                continue;
            }

            // Hidden by the game or another plugin, for example while it is drawn again.
            if (!_hidden.Contains(entry.Address) && (gameObject->RenderFlags & VisibilityFlags.Model) != 0)
                continue;

            _hidden.Add(entry.Address);
            gameObject->RenderFlags |= Invisible;
            if (entry.Member == CrowdMember.Player)
                ++HiddenPeople;
        }

        // They are gone, and their memory may not be theirs anymore.
        _hidden.IntersectWith(_present);
    }

    private unsafe void ShowEveryone()
    {
        if (_hidden.Count == 0)
            return;

        try
        {
            // Only those who are still there. The others were removed from memory.
            for (var i = 0; i < ObjectIndex.CutsceneStart.Index; ++i)
                if (Svc.Objects[i] is { } other && _hidden.Contains(other.Address))
                    ((GameObject*)other.Address)->RenderFlags &= ~Invisible;
        }
        catch (Exception ex)
        {
            PluginLog.Error($"[Crowd] The hidden players could not be shown again: {ex}");
        }

        _hidden.Clear();
        _rules.Forget();
        HiddenPeople = 0;
    }
}
