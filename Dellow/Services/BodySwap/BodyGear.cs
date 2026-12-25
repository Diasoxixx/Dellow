using Dellow.Services.ModelViewer;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace Dellow.Services.BodySwap;

/// <summary> A piece of gear in the race that the bodies are known for. </summary>
internal sealed class BodyGear
{
    private readonly IReadOnlyDictionary<int, TransformMatrix[]> _toBody;
    private readonly IReadOnlyDictionary<int, TransformMatrix[]> _toCharacter;

    public IReadOnlyList<GearMesh> Meshes { get; }

    /// <param name="toBody"> How its points get into the race of the bodies. Without any, they are in it already. </param>
    /// <param name="toCharacter"> The same for the race of the character. </param>
    public BodyGear(MdlFile model, IReadOnlyDictionary<int, TransformMatrix[]> toBody, IReadOnlyDictionary<int, TransformMatrix[]> toCharacter)
    {
        (_toBody, _toCharacter) = (toBody, toCharacter);
        Meshes = SnapshotModelReader.ReadGearMeshes(model).Select(mesh => toBody.TryGetValue(mesh.MeshIndex, out var matrices)
            ? mesh with { Positions = mesh.Positions.Zip(matrices, (position, matrix) => matrix * new Vector4(position, 1f)).ToArray() }
            : mesh).ToArray();
    }

    /// <summary> Turns moves in the race of the bodies into moves on the character. </summary>
    public Vector3[] ToCharacter(int meshIndex, Vector3[] moves)
    {
        if (_toBody.TryGetValue(meshIndex, out var toBody))
            moves = moves.Zip(toBody, (move, matrix) => matrix.TryInvert(out var back) ? back * new Vector4(move, 0f) : move).ToArray();
        return _toCharacter.TryGetValue(meshIndex, out var toCharacter)
            ? moves.Zip(toCharacter, (move, matrix) => matrix * new Vector4(move, 0f)).ToArray()
            : moves;
    }
}
