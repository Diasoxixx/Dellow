using System.Threading;
using Dellow.Services.Bodies;
using Dellow.Services.ClippingFix;
using Dellow.Services.ModelViewer;
using Dellow.Services.OutfitLab;
using Penumbra.GameData.Enums;

namespace Dellow.Services.BodySwap;

/// <param name="Look"> The changed look, or the same one if nothing could be changed. </param>
/// <param name="ChangedPieces"> The names of the pieces that were reshaped. </param>
/// <param name="Problems"> Full sentences for the user about what could not be changed, and why. </param>
internal sealed record BodySwapResult(OutfitLabLook Look, IReadOnlyList<string> ChangedPieces, IReadOnlyList<string> Problems);

/// <summary> Reshapes gear that was made for one body mod, or one size of it, for another one. </summary>
internal static class BodySwapper
{
    public const string LalafellProblem = "Dellow does not reshape gear for Lalafell.";

    // Rings, earrings and hats have nothing to do with the shape of the body, but a necklace lies on the chest.
    private static readonly EquipSlot[] GearSlots = [EquipSlot.Body, EquipSlot.Legs, EquipSlot.Hands, EquipSlot.Feet, EquipSlot.Neck];
    private static readonly EquipSlot[] SkinSlots = [EquipSlot.Body, EquipSlot.Legs, EquipSlot.Hands, EquipSlot.Feet];
    // Creators change the skin in their gear, but it still has to be close to a known body.
    private const float LargestDistance = 0.003f;
    // Less than this cannot be seen.
    private const float SmallestMove = 0.0002f;

    /// <param name="Own"> The bodies that the piece itself was made for. </param>
    private sealed record Piece(ViewerPiece Item, GearBody? Body, BodyGear Gear, IReadOnlyDictionary<EquipSlot, KnownBody> Own);

    /// <param name="To"> The same as before for a part that keeps its shape. </param>
    private readonly record struct Change(KnownBody From, KnownBody To);

    /// <summary> The bodies that a part can get: same part, race and layout of the skin texture as it has now. </summary>
    /// <returns> Nothing if the body there is not known. </returns>
    public static IReadOnlyList<KnownBody> GetChoices(LookBody body, EquipSlot slot, IReadOnlyList<KnownBody> shapes)
    {
        if (body.IsLalafell || body.FindPart(slot) is not { IsKnown: true } part)
            return [];

        var current = part.Shapes[0];
        return shapes.Where(shape => shape.Slot == slot && shape.Race == current.Race && shape.Kind == current.Kind).ToArray();
    }

    /// <param name="reader"> A reader for this look. Nothing else may use it at the same time. </param>
    /// <param name="shapes"> All bodies that are known, including installed ones. </param>
    public static BodySwapResult Apply(OutfitLabLook look, SnapshotModelReader reader, IReadOnlyList<BodyTarget> targets,
        IReadOnlyList<KnownBody> shapes, CancellationToken cancellation = default)
    {
        var body = reader.ReadBody(new BodyRecognizer(shapes));
        if (body.IsLalafell)
            return new BodySwapResult(look, [], [LalafellProblem]);

        var race = SkinSlots.Select(body.FindPart).OfType<BodyPart>().FirstOrDefault()?.Shapes[0].Race;
        if (race == null)
            return new BodySwapResult(look, [], ["Dellow does not know the body of this look, so its gear cannot be reshaped."]);

        var problems = new List<string>();
        var pieces = ReadPieces(reader, body, race.Value, problems, cancellation);
        // What the look has in each place. The piece that belongs there knows it best, but a dress has the legs in it as well.
        var worn = SkinSlots.Select(slot => pieces.OrderBy(piece => piece.Item.Slot != slot)
                .Select(piece => piece.Own.GetValueOrDefault(slot)).FirstOrDefault(own => own != null))
            .OfType<KnownBody>().ToDictionary(own => own.Slot);
        problems.AddRange(targets.Where(target => !worn.ContainsKey(target.Slot))
            .Select(target => $"Dellow does not know the body of this look at the {GetPlace(target.Slot)}, so nothing was changed there."));

        var warps = new List<(Change[] Changes, BodyWarp? Warp)>();
        var moves = new Dictionary<MeshKey, Vector3[]>();
        var changed = new List<string>();
        var bodies = new Dictionary<string, IReadOnlyList<BodyTarget>>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in pieces)
        {
            cancellation.ThrowIfCancellationRequested();
            if (FindReasonToStay(piece, worn, targets) is { } reason)
            {
                problems.Add($"{piece.Item.Name} stays as it is, since {reason}.");
                continue;
            }

            var changes = FindChanges(piece, worn, targets, shapes);
            if (changes.All(change => change.From == change.To))
            {
                if (targets.FirstOrDefault(target => piece.Own.GetValueOrDefault(target.Slot) is { } own && target.Matches(own)) is { } same)
                    problems.Add($"{piece.Item.Name} already fits {piece.Own[same.Slot].FullName}.");
                continue;
            }

            if (GetWarp(changes) is not { } warp)
            {
                problems.Add($"{piece.Item.Name} stays as it is, since the two bodies have too little in common.");
                continue;
            }

            var isChanged = false;
            foreach (var (mesh, own) in piece.Gear.Meshes.Zip(GearWarper.GetMoves(piece.Gear.Meshes, warp, changes[0].From.Kind, cancellation)))
                if (own.Any(move => move.Length() > SmallestMove))
                {
                    moves[new MeshKey(piece.Item.ModelPath, mesh.MeshIndex)] = piece.Gear.ToCharacter(mesh.MeshIndex, own);
                    isChanged = true;
                }

            if (!isChanged)
                continue;

            changed.Add(piece.Item.Name);
            bodies[piece.Item.ModelPath] = changes.Where(change => piece.Own.ContainsKey(change.From.Slot))
                .Select(change => new BodyTarget(change.To.Slot, change.To.Name, change.To.Size)).ToArray();
        }

        cancellation.ThrowIfCancellationRequested();
        if (moves.Count > 0)
            look = GearReshaper.Apply(reader, moves, look.Problems);
        foreach (var (path, own) in bodies)
            if (own.Count > 0 && look.Look.Files.TryGetValue(path, out var hash))
                look.NewFiles.SetBodies(hash, own);
        return new BodySwapResult(look, changed, problems);

        // Most pieces of a look are for the same body.
        BodyWarp? GetWarp(Change[] changes)
        {
            foreach (var (known, warp) in warps)
                if (known.SequenceEqual(changes))
                    return warp;

            var parts = changes.Select(change => change.From == change.To ? BodyWarp.CreateStill(change.From) : BodyWarp.Create(change.From, change.To))
                .ToArray();
            var result = parts.Contains(null) ? null : BodyWarp.Combine(parts.OfType<BodyWarp>().ToArray());
            warps.Add((changes, result));
            return result;
        }
    }

    private static List<Piece> ReadPieces(SnapshotModelReader reader, LookBody body, GenderRace race, List<string> problems,
        CancellationToken cancellation)
    {
        var result = new List<Piece>();
        foreach (var item in GearSlots.SelectMany(reader.GetWorn).DistinctBy(item => item.ModelPath, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var gear = reader.ReadGear(item, race);
                var own = reader.GetWorn(item.Slot)[0] == item ? body.Pieces.GetValueOrDefault(item.Slot) : null;
                var parts = own != null && own.Kind == body.Kind
                    ? own.Parts.Where(part => part.Shapes[0].Race == race && (part.IsKnown || part.Distance <= LargestDistance))
                    : [];
                result.Add(new Piece(item, own, gear, parts.ToDictionary(part => part.Slot, part => SizeFinder.Find(part.Shapes, gear.Meshes))));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                PluginLog.Warning($"The model '{item.ModelPath}' could not be read for another body: {ex}");
                problems.Add($"{item.Name} could not be read, so it stays as it is.");
            }
        }

        return result;
    }

    /// <summary> Why a piece of gear cannot be reshaped, or null if it can. </summary>
    private static string? FindReasonToStay(Piece piece, IReadOnlyDictionary<EquipSlot, KnownBody> worn, IReadOnlyList<BodyTarget> targets)
    {
        // Gear without skin goes along with the body of the others.
        if (piece.Body is not { HasSkin: true } body || targets.FirstOrDefault(target => target.Slot == piece.Item.Slot) is not { } target
                                                     || !worn.TryGetValue(target.Slot, out var other))
            return null;
        if (body.Kind != other.Kind)
            return $"its skin is for {BodyKinds.GetName(body.Kind, body.IsFemale)} textures, and {target.Name} needs the ones for {BodyKinds.GetName(other.Kind, body.IsFemale)}";

        return piece.Own.Count == 0 ? "Dellow does not know the body that it was made for" : null;
    }

    /// <summary> What happens to each part of the body below a piece of gear. </summary>
    private static Change[] FindChanges(Piece piece, IReadOnlyDictionary<EquipSlot, KnownBody> worn, IReadOnlyList<BodyTarget> targets,
        IReadOnlyList<KnownBody> shapes)
    {
        var result = new List<Change>();
        foreach (var slot in SkinSlots)
            if ((piece.Own.GetValueOrDefault(slot) ?? worn.GetValueOrDefault(slot)) is { } from)
            {
                var target = targets.FirstOrDefault(target => target.Slot == slot);
                result.Add(new Change(from, shapes.FirstOrDefault(shape => target?.Matches(shape) == true && shape.Kind == from.Kind
                                                                                                         && shape.Race == from.Race) ?? from));
            }

        // The parts next to the ones that change stay where they are, also if nobody knows them.
        foreach (var slot in new[] { EquipSlot.Body, EquipSlot.Legs }.Where(slot => result.All(change => change.From.Slot != slot)))
            if (shapes.FirstOrDefault(shape => shape.Slot == slot && result.Exists(change => change.From.Family == shape.Family
                    && change.From.Kind == shape.Kind && change.From.Race == shape.Race)) is { } neighbor)
                result.Add(new Change(neighbor, neighbor));
        return result.ToArray();
    }

    private static string GetPlace(EquipSlot slot)
        => slot switch
        {
            EquipSlot.Body => "chest",
            EquipSlot.Legs => "legs",
            EquipSlot.Hands => "hands",
            _ => "feet"
        };
}
