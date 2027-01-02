using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Hooking;
using ECommons.GameHelpers;
using Lumina.Excel.Sheets;
using EmoteController = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteController;

namespace Dellow.Services.World;

/// <summary> Fills the list of the emotes that others used on the own character. The game tells about each one when it plays it. </summary>
internal sealed unsafe class EmoteWatch : IDisposable
{
    private readonly Dellow _dellow;
    private readonly Hook<EmoteController.Delegates.PlayEmote>? _hook;
    private bool _hasFailed;

    public EmoteWatch(Dellow dellow)
    {
        _dellow = dellow;
        try
        {
            _hook = Svc.Hook.HookFromAddress<EmoteController.Delegates.PlayEmote>((nint)EmoteController.MemberFunctionPointers.PlayEmote, OnPlayEmote);
            _hook.Enable();
        }
        catch (Exception ex)
        {
            // The rest of the plugin works without it.
            PluginLog.Error($"[Emotes] Emotes cannot be seen in this version of the game: {ex}");
        }
    }

    public EmoteBook Book { get; } = new();

    public bool IsWorking
        => _hook is { IsEnabled: true } && !_hasFailed;

    public void Dispose()
        => _hook?.Dispose();

    private bool OnPlayEmote(EmoteController* controller, uint emoteId, EmoteController.PlayEmoteOption* option)
    {
        // It can be changed or gone after the game has used it.
        var target = option == null ? 0UL : (ulong)option->TargetId;
        var isPlayed = _hook!.Original(controller, emoteId, option);
        try
        {
            if (!_hasFailed && target != 0 && _dellow.Configuration.RemembersEmotes && !PluginUtil.IsInGpose() && controller->OwnerObject != null)
                Write((nint)controller->OwnerObject, emoteId, target);
        }
        catch (Exception ex)
        {
            // Nothing may get out of here into the game, and it would be the same with the next one.
            _hasFailed = true;
            PluginLog.Error($"[Emotes] An emote could not be written down: {ex}");
        }

        return isPlayed;
    }

    private void Write(nint address, uint emoteId, ulong target)
    {
        if (Player.Object is not { } own || target != own.GameObjectId || address == own.Address
            || Svc.Objects.CreateObjectReference(address) is not IPlayerCharacter person || person.Name.TextValue is not { Length: > 0 } name
            || Svc.Data.GetExcelSheet<Emote>().GetRowOrDefault(emoteId) is not { } emote || emote.Name.ExtractText() is not { Length: > 0 } emoteName)
            return;

        Book.Add(TargeterWatch.Describe(person, name), new SeenEmote(emoteId, emoteName, emote.Icon), DateTime.Now);
    }
}
