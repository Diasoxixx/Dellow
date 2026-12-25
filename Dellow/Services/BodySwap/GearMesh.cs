namespace Dellow.Services.BodySwap;

/// <summary> A mesh of a piece of gear, in the race that bodies are known for. </summary>
/// <param name="MeshIndex"> The number of the mesh in the model. </param>
/// <param name="Indices"> Three for each triangle. </param>
/// <param name="SkinKind"> The layout of its skin texture, or null if it is not skin. See <see cref="Bodies.BodyKinds"/>. </param>
/// <param name="Bones"> The bone that each point follows, or null if there is more than one. </param>
internal sealed record GearMesh(int MeshIndex, Vector3[] Positions, Vector2[] Uvs, ushort[] Indices, string? SkinKind, string?[] Bones);
