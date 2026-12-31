using Dalamud.Game.ClientState.Objects.SubKinds;
using ECommons.GameFunctions;
using ECommons.GameHelpers;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Structs;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using Human = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Dellow.Services;

public class ActorService : IActorService
{
    private const int GPoseActorCount = 42;

    private readonly IIpcManager _ipcManager;
    private readonly Configuration _configuration;

    public ActorService(IIpcManager ipcManager, Configuration configuration)
    {
        _ipcManager = ipcManager;
        _configuration = configuration;
    }

    public string GetDisplayName(ICharacter actor)
    {
        if (PluginUtil.IsInGpose())
        {
            var brioName = _ipcManager.GetBrioActorName(actor);
            if (!string.IsNullOrEmpty(brioName)) return brioName;
        }

        return actor.Name.TextValue;
    }

    public unsafe bool IsPerson(ICharacter actor)
    {
        var model = (CharacterBase*)((GameObject*)actor.Address)->DrawObject;
        // There is no model for a moment while the actor is redrawn.
        return model == null
            ? actor is IPlayerCharacter
            : model->GetModelType() == CharacterBase.ModelType.Human;
    }

    /// <summary>
    /// The race and gender that the own character is drawn with, or null while there is no model. The character itself always says
    /// the ones it was created with, also if Glamourer changed them.
    /// </summary>
    public static unsafe (SubRace Clan, bool Female)? GetOwnRace()
    {
        if (Player.Object is not { } player)
            return null;

        var model = (CharacterBase*)((GameObject*)player.Address)->DrawObject;
        if (model == null || model->GetModelType() != CharacterBase.ModelType.Human)
            return null;

        ref var customize = ref ((Human*)model)->Customize;
        return ((SubRace)customize.Tribe, customize.Sex == 1);
    }

    public List<ICharacter> GetSelectableActors()
    {
        if (PluginUtil.IsInGpose())
        {
            var gposeActors = new List<ICharacter>();
            for (var i = ObjectIndex.GPosePlayer.Index;
                 i < ObjectIndex.GPosePlayer.Index + GPoseActorCount;
                 ++i)
            {
                var p = CharacterFactory.Convert(Svc.Objects[i]);
                if (p != null && p.IsValid()) gposeActors.Add(p);
            }

            return gposeActors;
        }

        var localPlayer = Player.Object is IPlayerCharacter player
            ? new[] { player }
            : Enumerable.Empty<IPlayerCharacter>();
        var marePlayers = _ipcManager.GetMarePairedPlayers()
            .OfType<IPlayerCharacter>()
            .Where(p => p.IsValid());

        IEnumerable<ICharacter> selectableActors = localPlayer
            .Cast<ICharacter>()
            .UnionBy(marePlayers.Cast<ICharacter>(), p => p.Address);

        if (_configuration.UseLiveSnapshotData && _configuration.IncludeVisibleTempCollectionActors)
        {
            var tempCollectionActors = Svc.Objects
                .OfType<IPlayerCharacter>()
                // The characters in the windows of the game are not next to the player.
                .Where(c => c.ObjectIndex < ObjectIndex.CutsceneStart.Index && c.IsValid() && c.IsCharacterVisible())
                .Where(c => _ipcManager.PenumbraHasTemporaryCollection(c.ObjectIndex));

            selectableActors = selectableActors.UnionBy(tempCollectionActors, p => p.Address);
        }

        var localAddress = Player.Object?.Address ?? IntPtr.Zero;

        return selectableActors
            .OrderBy(p => p.Address == localAddress ? 0 : 1)
            .ThenBy(p => p.Name.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(p => (ICharacter)p)
            .ToList();
    }
}
