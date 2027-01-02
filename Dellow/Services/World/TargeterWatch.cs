using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using ECommons.GameHelpers;
using Penumbra.GameData.Structs;
using Character = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace Dellow.Services.World;

/// <summary> Fills the list of who targeted the own character. Everything here runs on the main thread. </summary>
internal sealed class TargeterWatch : IDisposable
{
    private const long IntervalMs = 100;
    // Longer than a frame, as the window asks for it again in every one.
    private const long HighlightMs = 150;

    private readonly Dellow _dellow;
    private readonly List<SeenTargeter> _seen = [];
    private long _nextCheck;
    private uint _highlighted;
    private long _highlightEnd;
    private bool _hasFailed;

    public TargeterWatch(Dellow dellow)
    {
        _dellow = dellow;
        Svc.Framework.Update += OnUpdate;
    }

    public TargeterBook Book { get; } = new();

    /// <summary> Who is pointed at in the list, or null. They are shown and get the effect, but are not targeted. </summary>
    public uint? Highlighted
        => Environment.TickCount64 < _highlightEnd ? _highlighted : null;

    public void Highlight(IPlayerCharacter person)
        => (_highlighted, _highlightEnd) = (person.EntityId, Environment.TickCount64 + HighlightMs);

    /// <summary> The person who was seen, or null if they are not near. </summary>
    public static IPlayerCharacter? Find(SeenTargeter wanted)
    {
        // The list asks for every row in every picture, so only the places that players can have are searched.
        for (var i = 0; i < ObjectIndex.CutsceneStart.Index; i += 2)
            if (Svc.Objects[i] is IPlayerCharacter person && person.EntityId == wanted.EntityId)
                return person.Name.TextValue == wanted.Name ? person : null;
        return null;
    }

    public void Dispose()
        => Svc.Framework.Update -= OnUpdate;

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < _nextCheck || _hasFailed)
            return;

        _nextCheck = now + IntervalMs;
        try
        {
            _seen.Clear();
            if (_dellow.Configuration.RemembersTargeters && Player.Available && !Targeters.IsInDuty && !PluginUtil.IsInGpose()
                && !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51])
                ReadSeen();
            Book.Update(_seen, DateTime.Now);
        }
        catch (Exception ex)
        {
            // It would be the same every time.
            _hasFailed = true;
            PluginLog.Error($"[Targeters] Who targets you cannot be written down: {ex}");
        }
    }

    private void ReadSeen()
    {
        var own = Player.Object!;
        // After these come the copies for cutscenes and the windows of the game. Between two players is a minion or mount.
        for (var i = 0; i < ObjectIndex.CutsceneStart.Index; i += 2)
            if (Svc.Objects[i] is IPlayerCharacter person && person.Address != own.Address && Targeters.IsTargeting(person, own.GameObjectId)
                && person.Name.TextValue is { Length: > 0 } name)
                _seen.Add(Describe(person, name));
    }

    public static unsafe SeenTargeter Describe(IPlayerCharacter person, string name)
        => new(name, person.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty, ((Character*)person.Address)->ContentId, person.EntityId);
}
