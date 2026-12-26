using Penumbra.GameData.Structs;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Dellow.Services.SnapshotManager;

public readonly record struct SpreadResult(int Moved, int Failed);

/// <summary> Moves GPose actors that stand inside each other next to each other. Brio does the moving. </summary>
public sealed class ActorSpreader(IIpcManager ipcManager, IActorService actorService)
{
    // Actors that are further apart than this were most likely placed on purpose and stay where they are.
    private const float OverlapDistance = 0.4f;
    private const float Spacing = 1f;
    private const int MaximumPerSide = 2;

    /// <summary> Only for the main thread. </summary>
    /// <param name="placed">
    /// Actors that were just put somewhere on purpose, with their new position. They stay there, and the game may not
    /// show them there yet.
    /// </param>
    public SpreadResult SpreadOut(IReadOnlyDictionary<int, Vector3>? placed = null)
    {
        if (!PluginUtil.IsInGpose())
            return default;

        // The own character comes first, so the others are placed around it.
        var actors = new List<(ICharacter Character, Vector3 Position, Quaternion Rotation)>();
        foreach (var character in actorService.GetSelectableActors()
                     .Where(actorService.IsPerson)
                     .OrderBy(character => character.ObjectIndex == ObjectIndex.GPosePlayer.Index ? 0
                         : placed?.ContainsKey(character.ObjectIndex) == true ? 1 : 2))
            if (TryGetShownPlace(character, out var position, out var rotation))
                actors.Add((character, placed?.GetValueOrDefault(character.ObjectIndex, position) ?? position, rotation));
        if (actors.Count < 2)
            return default;

        var targets = FindPositions(actors.Select(actor => actor.Position).ToArray(), actors[0].Rotation,
            actors.Count(actor => placed?.ContainsKey(actor.Character.ObjectIndex) == true
                                  || actor.Character.ObjectIndex == ObjectIndex.GPosePlayer.Index));
        var moved = 0;
        var failed = 0;
        for (var i = 0; i < targets.Length; i++)
        {
            if (targets[i] is not { } target)
                continue;

            if (ipcManager.MoveBrioActor(actors[i].Character, target - actors[i].Position))
                moved++;
            else
                failed++;
        }

        return new SpreadResult(moved, failed);
    }

    /// <summary> Where actors stand, as seen from the own character. Without that one and those that are not shown. Only for the main thread. </summary>
    public Dictionary<int, ScenePlace> GetPlaces(IEnumerable<ICharacter> characters)
    {
        var result = new Dictionary<int, ScenePlace>();
        if (!TryGetOwnPlace(out var ownPosition, out var ownRotation))
            return result;

        foreach (var character in characters.Where(character => character.ObjectIndex != ObjectIndex.GPosePlayer.Index))
            if (TryGetShownPlace(character, out var position, out var rotation))
                result[character.ObjectIndex] = ScenePlace.Create(ownPosition, ownRotation, position, rotation);
        return result;
    }

    /// <summary> Puts actors where they stood in a scene. The own character stays, as the others stand around it. Only for the main thread. </summary>
    /// <returns> The new positions of those that were moved, and how many could not be moved. </returns>
    public (Dictionary<int, Vector3> Moved, int Failed) MoveToPlaces(
        IReadOnlyCollection<(ICharacter Character, ScenePlace Place)> targets)
    {
        var moved = new Dictionary<int, Vector3>();
        if (!PluginUtil.IsInGpose())
            return (moved, 0);
        if (!TryGetOwnPlace(out var ownPosition, out var ownRotation))
            return (moved, targets.Count);

        var failed = 0;
        foreach (var (character, place) in targets.Where(target => target.Character.ObjectIndex != ObjectIndex.GPosePlayer.Index))
        {
            var target = place.GetWorld(ownPosition, ownRotation);
            if (TryGetShownPlace(character, out var position, out var rotation)
                && ipcManager.MoveBrioActor(character, target.Position - position, target.Rotation * Quaternion.Inverse(rotation)))
                moved[character.ObjectIndex] = target.Position;
            else
                failed++;
        }

        return (moved, failed);
    }

    private static bool TryGetOwnPlace(out Vector3 position, out Quaternion rotation)
    {
        if (Svc.Objects[ObjectIndex.GPosePlayer.Index] is ICharacter own && own.IsValid())
            return TryGetShownPlace(own, out position, out rotation);

        (position, rotation) = (default, Quaternion.Identity);
        return false;
    }

    /// <summary>
    /// Returns a new position for every actor that overlaps an earlier one, and null for those that can stay. They are
    /// placed to both sides of the actor they overlap, and in further rows behind it once a row is full.
    /// </summary>
    /// <param name="fixedCount"> How many of the first ones stay where they are, even if they overlap. </param>
    public static Vector3?[] FindPositions(IReadOnlyList<Vector3> positions, Quaternion facing, int fixedCount = 0)
    {
        var forward = Vector3.Transform(Vector3.UnitZ, facing) with { Y = 0f };
        forward = forward.LengthSquared() < 0.001f ? Vector3.UnitZ : Vector3.Normalize(forward);
        var side = new Vector3(forward.Z, 0f, -forward.X);

        var result = new Vector3?[positions.Count];
        var taken = new List<Vector3>();
        var overlapping = new List<int>();
        for (var i = 0; i < positions.Count; i++)
            if (i >= fixedCount && taken.Exists(other => HorizontalDistance(other, positions[i]) < OverlapDistance))
                overlapping.Add(i);
            else
                taken.Add(positions[i]);

        foreach (var i in overlapping)
        {
            var target = GetPlaces(positions[i], forward, side)
                .First(place => taken.TrueForAll(other => HorizontalDistance(other, place) > Spacing * 0.8f));
            taken.Add(target);
            result[i] = target;
        }

        return result;
    }

    private static IEnumerable<Vector3> GetPlaces(Vector3 center, Vector3 forward, Vector3 side)
    {
        for (var row = 0;; row++)
        {
            // Every other row is shifted by half a place, so that nobody is hidden behind someone else.
            var shift = row % 2 == 0 ? 0f : 0.5f;
            var start = center - forward * (row * Spacing);
            if (shift == 0f)
                yield return start;
            for (var place = 1; place <= MaximumPerSide; place++)
            {
                yield return start + side * ((place - shift) * Spacing);
                yield return start - side * ((place - shift) * Spacing);
            }
        }
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    /// <summary> Where the model is shown, because Brio moves only that and not the game object. </summary>
    private static unsafe bool TryGetShownPlace(ICharacter character, out Vector3 position, out Quaternion rotation)
    {
        position = default;
        rotation = Quaternion.Identity;
        var model = (CharacterBase*)((GameObject*)character.Address)->DrawObject;
        if (model == null)
            return false;

        position = model->Position;
        rotation = model->Rotation;
        return true;
    }
}
