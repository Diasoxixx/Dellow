using Dellow.Services.Bodies;
using Dellow.Services.BodySwap;
using Dellow.Services.ModelViewer;
using Penumbra.GameData.Enums;

namespace Dellow.Services.ClippingFix;

/// <summary>
/// Knows which way is out of the body for the gear of a look, from the whole shape of the body mods that the gear was made for.
/// Creators often leave out the skin below their gear, so what is left of it does not say that everywhere.
/// </summary>
public sealed class BodyGuide
{
    // Gear that is farther away from the body than this hangs freely.
    private const float Reach = 0.05f;

    // Gear that moves a few centimeters away from a crease must not run into itself.
    private const float Width = 0.02f;

    // The bodies that Dellow comes with have no hands and feet, so those are always estimated from the skin.
    private static readonly EquipSlot[] BodySlots = [EquipSlot.Body, EquipSlot.Legs];
    private static readonly EquipSlot[] GearSlots = [EquipSlot.Body, EquipSlot.Legs, EquipSlot.Hands, EquipSlot.Feet];

    private readonly IReadOnlyDictionary<MeshKey, Vector3[]> _outward;

    /// <summary> The names of the bodies, for the user. </summary>
    public string Description { get; }

    private BodyGuide(IReadOnlyDictionary<MeshKey, Vector3[]> outward, string description)
        => (_outward, Description) = (outward, description);

    /// <summary> Which way is out of the body for each point of a mesh, or zero where it is too far away. Null if nothing is known. </summary>
    internal Vector3[]? GetOutward(in MeshKey mesh)
        => _outward.GetValueOrDefault(mesh);

    /// <param name="reader"> Nothing else may use it at the same time. </param>
    /// <returns> Null if none of the bodies are known, and for Lalafell. </returns>
    internal static BodyGuide? Create(SnapshotModelReader reader, BodyRecognizer recognizer)
    {
        var body = reader.ReadBody(recognizer);
        if (body.IsLalafell || BodySlots.Select(body.FindPart).FirstOrDefault(part => part is { IsKnown: true }) is not { } first)
            return null;

        var race = first.Shapes[0].Race;
        var pieces = GearSlots.SelectMany(slot => reader.GetWorn(slot).Where(piece => piece.Slot == slot).Take(1)).Select(piece =>
        {
            var gear = reader.ReadGear(piece, race);
            var own = (body.Pieces.GetValueOrDefault(piece.Slot)?.Parts ?? [])
                .Where(part => part.IsKnown && part.Shapes[0].Race == race && BodySlots.Contains(part.Slot))
                .ToDictionary(part => part.Slot, part => SizeFinder.Find(part.Shapes, gear.Meshes));
            return (Piece: piece, Gear: gear, Own: own);
        }).ToArray();
        // Gear that does not show a part of the body goes over the one that the rest of the look has there.
        var worn = BodySlots.Select(slot => pieces.OrderBy(piece => piece.Piece.Slot != slot)
            .Select(piece => piece.Own.GetValueOrDefault(slot)).FirstOrDefault(own => own != null)).OfType<KnownBody>().ToArray();
        if (worn.Length == 0)
            return null;

        var surfaces = new Dictionary<KnownBody, BodySurface>();
        var outward = new Dictionary<MeshKey, Vector3[]>();
        foreach (var (piece, gear, own) in pieces)
        {
            var below = BodySlots.Select(slot => own.GetValueOrDefault(slot) ?? worn.FirstOrDefault(shape => shape.Slot == slot))
                .OfType<KnownBody>().Select(GetSurface).ToArray();
            foreach (var mesh in gear.Meshes.Where(mesh => mesh.SkinKind == null))
            {
                var directions = new Vector3[mesh.Positions.Length];
                Parallel.For(0, directions.Length, ClippingFixer.Threads, i =>
                {
                    var position = mesh.Positions[i];
                    if (below.Select(surface => (Surface: surface, surface.GetHeight(position)?.Height))
                            .Where(item => item.Height != null).OrderBy(item => MathF.Abs(item.Height!.Value)).FirstOrDefault().Surface is { } closest)
                        directions[i] = closest.GetOutward(position, Width);
                });
                outward[new MeshKey(piece.ModelPath, mesh.MeshIndex)] = Array.ConvertAll(gear.ToCharacter(mesh.MeshIndex, directions),
                    direction => direction.LengthSquared() > 1e-8f ? Vector3.Normalize(direction) : Vector3.Zero);
            }
        }

        return new BodyGuide(outward, string.Join(" and ", worn.Select(shape => shape.FullName).Distinct()));

        BodySurface GetSurface(KnownBody shape)
            => surfaces.TryGetValue(shape, out var known) ? known : surfaces[shape] = new BodySurface(shape, Reach);
    }
}
