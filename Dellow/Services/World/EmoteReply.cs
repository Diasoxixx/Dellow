using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace Dellow.Services.World;

/// <summary> Uses an emote on the one who used it on the own character. Only after a click or a command, never by itself. </summary>
internal static class EmoteReply
{
    public static void Use(EmoteEntry entry)
        => Svc.Framework.RunOnTick(() =>
        {
            try
            {
                if (TryUse(entry) is { } problem)
                    Notify.Error(problem);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Emotes] An emote could not be used: {ex}");
                Notify.Error("The emote could not be used.");
            }
        });

    /// <returns> What is in the way, or null. </returns>
    private static unsafe string? TryUse(EmoteEntry entry)
    {
        var (name, emoteName) = (entry.Person.Name, entry.Emote.Name);
        if (!Player.Available || TargeterWatch.Find(entry.Person) is not { } person)
            return $"{name} is not near you anymore.";

        var state = UIState.Instance();
        var emotes = EmoteManager.Instance();
        var agent = AgentEmote.Instance();
        if (state == null || emotes == null || agent == null)
            return "The emote could not be used.";

        var id = FindUsable(entry.Emote);
        if (!state->IsEmoteUnlocked(id))
            return $"You do not have the emote \"{emoteName}\" yet.";
        if (!emotes->CanExecuteEmote(id))
            return $"You cannot use \"{emoteName}\" right now.";

        // The game uses an emote on the target, and prefers a soft target.
        Svc.Targets.SoftTarget = null;
        Svc.Targets.Target = person;
        agent->ExecuteEmote(id, null, true, true);
        return null;
    }

    /// <summary> Some emotes look different from far away or for a small target. Players can only use the one that has a command. </summary>
    private static ushort FindUsable(SeenEmote emote)
    {
        var sheet = Svc.Data.GetExcelSheet<Emote>();
        if (sheet.GetRowOrDefault(emote.Id) is not { TextCommand.RowId: 0 })
            return (ushort)emote.Id;

        foreach (var other in sheet)
            if (other.TextCommand.RowId != 0 && other.Name.ExtractText() == emote.Name)
                return (ushort)other.RowId;
        return (ushort)emote.Id;
    }
}
