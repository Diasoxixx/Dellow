namespace Dellow.Services.SnapshotManager;

/// <summary> Spawns actors in GPose for looks that nobody is there for. Brio does the spawning. </summary>
public sealed class ActorSpawner(IIpcManager ipcManager)
{
    public const string UnavailableMessage = "Brio is not loaded, or it is too old to spawn actors for Dellow.";

    public bool IsAvailable
        => ipcManager.CanSpawnBrioActors();

    /// <summary> Returns the actor once the game shows it, or null if there is none. Can be called from any thread. </summary>
    public async Task<ICharacter?> SpawnAsync()
    {
        var actor = await Svc.Framework.RunOnFrameworkThread(() => ipcManager.SpawnBrioActor() is { } spawned
            ? CharacterFactory.Convert(Svc.Objects[spawned.ObjectIndex])
            : null).ConfigureAwait(false);

        // Changes that are made before the actor is shown would get lost.
        if (actor != null)
            await SnapshotApplicationService.WaitForRedrawAsync(actor).ConfigureAwait(false);
        return actor;
    }
}
