using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Reads a place of the game with everything that is around the point where a character would stand.
/// Can be used from any thread, but only from one at a time.
/// </summary>
/// <param name="readFile"> Reads a file of the game, or returns null if it does not exist. </param>
public sealed class SceneryReader(Func<string, byte[]?> readFile)
{
    private const int MaximumDepth = 4;
    private const int MaximumObjects = 60_000;
    private const int MaximumProblems = 10;

    // What a graphics card can draw many times per second next to the game, and what fits in memory.
    private const long MaximumTriangles = 2_000_000;
    private const int MaximumVertices = 1_000_000;
    private const int MaximumModels = 1500;
    private const long MaximumTextureMemory = 128L * 1024 * 1024;
    private const int NearTextureSize = 1024;
    private const int FarTextureSize = 512;
    private const int SpareTextureSize = 128;
    private static readonly TimeSpan MaximumTime = TimeSpan.FromSeconds(20);

    // In meters.
    private const float NearDistance = 40f;
    private const float MediumDistance = 120f;
    private const float ObjectDistance = 200f;
    private const float FarDistance = 900f;
    // Things that are further away than the object distance have to be this large, compared to how far away they are.
    private const float MinimumFarSize = 0.08f;

    private const uint DiffuseSampler = 0x1E6FEF9C; // g_SamplerColorMap0
    private const uint SecondDiffuseSampler = 0x6968DF0A; // g_SamplerColorMap1
    private const uint NormalSampler = 0xAAB4D9E9; // g_SamplerNormalMap0
    private const uint SecondNormalSampler = 0xDDB3E97F; // g_SamplerNormalMap1
    private const uint OpacityKey = 0xA9A3EE25;
    private const uint OpacityKeyOn = 0x72AAA9AE;

    private static readonly string[] PlantNames = ["tree", "leaf", "leav", "grass", "bush", "plant", "flower", "weed", "ivy"];

    private readonly Dictionary<string, SceneryMaterial?> _materials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewerTexture?> _textures = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, int Detail), LoadedModel?> _models = [];
    private readonly HashSet<string> _problems = [];
    private long _textureMemory;
    private int _vertexCount;

    /// <summary> A mesh in the coordinates of its model. </summary>
    private sealed record LoadedMesh(SceneryVertex[] Vertices, ushort[] Indices, SceneryMaterial Material, Vector3 Minimum,
        Vector3 Maximum);

    private sealed record LoadedModel(List<LoadedMesh> Meshes, float Radius, int TriangleCount);

    private sealed record Placed(LoadedMesh Mesh, List<Matrix4x4> Worlds);

    /// <summary> The file with the objects of a place, or null if its path is not one of a level. </summary>
    internal static string? GetObjectsPath(string levelPath)
        => levelPath.LastIndexOf('/') is > 0 and var end ? $"bg/{levelPath[..end]}/bg.lgb" : null;

    public ViewerScenery Read(SceneryPlace place, CancellationToken token)
    {
        Clear();
        try
        {
            return ReadPlace(place, token);
        }
        finally
        {
            // The result is all that should stay in memory.
            Clear();
        }
    }

    private void Clear()
    {
        _materials.Clear();
        _textures.Clear();
        _models.Clear();
        _problems.Clear();
        (_textureMemory, _vertexCount) = (0, 0);
    }

    private ViewerScenery ReadPlace(SceneryPlace place, CancellationToken token)
    {
        var objectsPath = GetObjectsPath(place.LevelPath) ?? throw new InvalidDataException("The place has no path.");
        var levelFolder = objectsPath[..^"/bg.lgb".Length];
        var folder = levelFolder.EndsWith("/level", StringComparison.Ordinal) ? levelFolder[..^"/level".Length] : levelFolder;

        var found = ReadLayers(objectsPath);
        // These have the points where characters arrive, but nothing that can be seen.
        var others = ReadLayers($"{levelFolder}/planevent.lgb").Concat(ReadLayers($"{levelFolder}/planmap.lgb")).ToList();
        var plates = readFile($"{folder}/bgplate/terrain.tera") is { } terrain
            ? SceneryLayout.ReadTerrain(terrain)
                .Select((position, i) => new SceneryObject(SceneryObjectKind.Model, $"{folder}/bgplate/{i:D4}.mdl",
                    Matrix4x4.CreateTranslation(position))).ToList()
            : [];

        var models = new List<SceneryObject>();
        AddModels(found, Matrix4x4.Identity, 0, models, [], token);
        if (models.Count == 0 && plates.Count == 0)
            throw new FileNotFoundException("The place has nothing to show.");

        var spots = FindSpots([.. others, .. found], models, SceneryCatalog.IsCreation(place.LevelPath));
        var placed = Load(models, plates, spots[0], token);
        if (placed.Count == 0)
            throw new InvalidDataException(_problems.FirstOrDefault() ?? "Nothing of the place could be read.");

        var origin = FindGround(placed, spots);
        token.ThrowIfCancellationRequested();
        var angle = FindOpenView(placed, origin);
        var toOrigin = Matrix4x4.CreateTranslation(-origin) * Matrix4x4.CreateRotationY(angle);
        var (horizon, sky) = GetColors(place.LevelPath, plates.Count > 0 || !HasRoof(placed, origin));
        return new ViewerScenery(CreateMeshes(placed, toOrigin), horizon, sky, [.. _problems]);
    }

    private List<SceneryObject> ReadLayers(string path)
        => readFile(path) is { } data ? SceneryLayout.ReadLayers(data) : [];

    /// <summary> Resolves the groups, which can have other groups in them. </summary>
    private void AddModels(IEnumerable<SceneryObject> objects, Matrix4x4 parent, int depth, List<SceneryObject> result,
        Dictionary<string, List<SceneryObject>> groups, CancellationToken token)
    {
        foreach (var item in objects)
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= MaximumObjects)
                return;

            var world = item.World * parent;
            if (item.Kind == SceneryObjectKind.Model)
            {
                result.Add(item with { World = world });
            }
            else if (item.Kind == SceneryObjectKind.Group && depth < MaximumDepth)
            {
                if (!groups.TryGetValue(item.Path, out var group))
                    groups[item.Path] = group = readFile(item.Path) is { } data ? SceneryLayout.ReadGroup(data) : [];
                AddModels(group, world, depth + 1, result, groups, token);
            }
        }
    }

    /// <summary> Points where a character could stand, best ones first. There is always at least one. </summary>
    private static List<Vector3> FindSpots(IReadOnlyList<SceneryObject> objects, List<SceneryObject> models, bool isCreation)
    {
        const float maximumAetheryteDistance = 60f;
        const int maximumSpots = 24;
        var arrivals = Get(SceneryObjectKind.Arrival);
        var result = new List<Vector3>();
        // Aetherytes are in the middle of cities, while the other arrivals are often in front of a gate.
        foreach (var aetheryte in Get(SceneryObjectKind.Aetheryte))
        {
            result.AddRange(arrivals.Where(arrival => Vector3.Distance(arrival, aetheryte) < maximumAetheryteDistance)
                .OrderBy(arrival => Vector3.Distance(arrival, aetheryte)).Take(1));
            result.Add(aetheryte + new Vector3(0f, 0f, 9f));
        }

        result.AddRange(arrivals);
        result.AddRange(Get(SceneryObjectKind.OtherArrival));
        if (isCreation)
            result.AddRange(Get(SceneryObjectKind.Marker));

        var middle = models.Count == 0
            ? Vector3.Zero
            : new Vector3(GetMedian(model => model.World.M41), GetMedian(model => model.World.M42), GetMedian(model => model.World.M43));
        // Small places are built around their middle, which does not have to be where the coordinates start.
        const float maximumOriginDistance = 100f;
        result.AddRange(middle.Length() < maximumOriginDistance ? [Vector3.Zero, middle] : [middle, Vector3.Zero]);
        return result.Take(maximumSpots).ToList();

        List<Vector3> Get(SceneryObjectKind kind)
            => objects.Where(item => item.Kind == kind).Select(item => item.World.Translation).ToList();

        float GetMedian(Func<SceneryObject, float> get)
            => models.Select(get).Order().ElementAt(models.Count / 2);
    }

    #region Models

    /// <summary> Reads what is close first, until there is enough. </summary>
    private List<Placed> Load(List<SceneryObject> models, List<SceneryObject> plates, Vector3 center, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var result = new Dictionary<LoadedMesh, Placed>(ReferenceEqualityComparer.Instance);
        var triangles = 0L;
        // Pieces of the ground are large, so that the closest ones come before everything else.
        var ordered = plates.Select(item => (Item: item, IsPlate: true, Distance: Math.Max(GetDistance(item) - 100f, 0f)))
            .Concat(models.Select(item => (Item: item, IsPlate: false, Distance: GetDistance(item))))
            .Where(item => item.Distance < FarDistance).OrderBy(item => item.Distance);
        foreach (var (item, isPlate, distance) in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (clock.Elapsed > MaximumTime || triangles >= MaximumTriangles || _vertexCount >= MaximumVertices)
                break;

            var detail = distance < NearDistance ? 0 : distance < MediumDistance ? 1 : 2;
            if (LoadModel(item.Path, detail, distance, token) is not { } model
                || (!isPlate && distance > ObjectDistance && model.Radius * GetScale(item.World) < distance * MinimumFarSize))
                continue;

            triangles += model.TriangleCount;
            foreach (var mesh in model.Meshes)
            {
                if (!result.TryGetValue(mesh, out var placed))
                {
                    result[mesh] = placed = new Placed(mesh, []);
                    // Only what is shown, so that small things far away do not use up the space for mountains.
                    _vertexCount += mesh.Vertices.Length;
                }

                placed.Worlds.Add(item.World);
            }
        }

        return [.. result.Values];

        float GetDistance(SceneryObject item)
            => new Vector2(item.World.M41 - center.X, item.World.M43 - center.Z).Length();

        static float GetScale(in Matrix4x4 world)
            => Math.Max(new Vector3(world.M11, world.M12, world.M13).Length(),
                Math.Max(new Vector3(world.M21, world.M22, world.M23).Length(), new Vector3(world.M31, world.M32, world.M33).Length()));
    }

    private LoadedModel? LoadModel(string path, int detail, float distance, CancellationToken token)
    {
        if (_models.TryGetValue((path, detail), out var known))
            return known;
        if (_models.Count >= MaximumModels)
            return null;

        LoadedModel? result = null;
        try
        {
            if (readFile(path) is { } data)
            {
                var file = new MdlFile(data);
                if (file.LodCount > 0)
                    result = CreateModel(file, Math.Min(detail, Math.Min((int)file.LodCount, file.Lods.Length) - 1), path, distance, token);
            }
            else
            {
                AddProblem(path, "The model is missing.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddProblem(path, ex.Message);
        }

        return _models[(path, detail)] = result;
    }

    private LoadedModel CreateModel(MdlFile file, int detail, string path, float distance, CancellationToken token)
    {
        var meshes = new List<LoadedMesh>();
        var lod = file.Lods[detail];
        // The other meshes are for water, shadows and fog.
        for (int i = lod.MeshIndex; i < Math.Min(lod.MeshIndex + lod.MeshCount, file.Meshes.Length); ++i)
        {
            token.ThrowIfCancellationRequested();
            var mesh = file.Meshes[i];
            if (mesh.VertexCount == 0 || mesh.IndexCount < 3 || mesh.MaterialIndex >= file.Materials.Length
                || i >= file.VertexDeclarations.Length || GetMaterial(file.Materials[mesh.MaterialIndex], distance) is not { } material)
                continue;

            try
            {
                var vertices = ReadVertices(file, i, detail);
                var indices = ReadIndices(file, i, detail);
                if (indices.Length == 0)
                    continue;

                TurnForward(vertices, indices);
                var (minimum, maximum) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
                foreach (var vertex in vertices)
                    (minimum, maximum) = (Vector3.Min(minimum, vertex.Position), Vector3.Max(maximum, vertex.Position));
                meshes.Add(new LoadedMesh(vertices, indices, material, minimum, maximum));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AddProblem(path, ex.Message);
            }
        }

        var radius = meshes.Count == 0 ? 0f : meshes.Max(mesh => Vector3.Max(Vector3.Abs(mesh.Minimum), Vector3.Abs(mesh.Maximum)).Length());
        return new LoadedModel(meshes, radius, meshes.Sum(mesh => mesh.Indices.Length / 3));
    }

    private static SceneryVertex[] ReadVertices(MdlFile file, int meshIndex, int detail)
    {
        var mesh = file.Meshes[meshIndex];
        var elements = file.VertexDeclarations[meshIndex].VertexElements;
        var position = Find(MdlFile.VertexUsage.Position, 0) ?? throw new InvalidDataException("A mesh has no positions.");
        var normal = Find(MdlFile.VertexUsage.Normal, 0);
        var uv = Find(MdlFile.VertexUsage.UV, 0);
        var secondUv = Find(MdlFile.VertexUsage.UV, 1);
        var color = Find(MdlFile.VertexUsage.Color, 0);
        var result = new SceneryVertex[mesh.VertexCount];
        for (var i = 0; i < result.Length; ++i)
        {
            var place = Read(position, i).AsVector3();
            if (!float.IsFinite(place.LengthSquared()))
                throw new InvalidDataException("A mesh has points that are not a number.");

            var direction = Vector3.Zero;
            if (normal is { } element)
            {
                direction = Read(element, i).AsVector3();
                // Directions in bytes use 0 to 1 for -1 to 1.
                if ((MdlFile.VertexType)element.Type is MdlFile.VertexType.NByte4)
                    direction = direction * 2f - Vector3.One;
                direction = direction.LengthSquared() is > 1e-6f and < 1e6f ? Vector3.Normalize(direction) : Vector3.Zero;
            }

            var coordinates = uv is { } first ? Read(first, i) : Vector4.Zero;
            if (secondUv is { } second)
                coordinates = coordinates with { Z = Read(second, i).X, W = Read(second, i).Y };
            result[i] = new SceneryVertex(place, direction, new Vector2(coordinates.X, coordinates.Y),
                new Vector2(coordinates.Z, coordinates.W), color is { } tint ? Read(tint, i) : new Vector4(1f, 1f, 1f, 0f));
        }

        return result;

        MdlStructs.VertexElement? Find(MdlFile.VertexUsage usage, int index)
        {
            foreach (var element in elements)
                if (element.Usage == (byte)usage && element.UsageIndex == index && element.Stream < 3)
                    return element;
            return null;
        }

        Vector4 Read(MdlStructs.VertexElement element, int vertex)
            => ReadElement(file.RemainingData.AsSpan(checked((int)(file.VertexOffset[detail] + mesh.VertexBufferOffset(element.Stream))
                                                             + vertex * mesh.VertexBufferStride(element.Stream) + element.Offset)),
                (MdlFile.VertexType)element.Type);
    }

    private static Vector4 ReadElement(ReadOnlySpan<byte> data, MdlFile.VertexType type)
    {
        return type switch
        {
            MdlFile.VertexType.Single1 => new Vector4(Single(data, 0), 0f, 0f, 0f),
            MdlFile.VertexType.Single2 => new Vector4(Single(data, 0), Single(data, 1), 0f, 0f),
            MdlFile.VertexType.Single3 => new Vector4(Single(data, 0), Single(data, 1), Single(data, 2), 0f),
            MdlFile.VertexType.Single4 => new Vector4(Single(data, 0), Single(data, 1), Single(data, 2), Single(data, 3)),
            MdlFile.VertexType.Half2 => new Vector4(HalfAt(data, 0), HalfAt(data, 1), 0f, 0f),
            MdlFile.VertexType.Half4 => new Vector4(HalfAt(data, 0), HalfAt(data, 1), HalfAt(data, 2), HalfAt(data, 3)),
            MdlFile.VertexType.NByte4 => new Vector4(data[0], data[1], data[2], data[3]) / byte.MaxValue,
            MdlFile.VertexType.UByte4 => new Vector4(data[0], data[1], data[2], data[3]),
            MdlFile.VertexType.NShort2 => new Vector4(Short(data, 0), Short(data, 1), 0f, 0f) / short.MaxValue,
            MdlFile.VertexType.NShort4 => new Vector4(Short(data, 0), Short(data, 1), Short(data, 2), Short(data, 3)) / short.MaxValue,
            MdlFile.VertexType.Short2 => new Vector4(Short(data, 0), Short(data, 1), 0f, 0f),
            MdlFile.VertexType.Short4 => new Vector4(Short(data, 0), Short(data, 1), Short(data, 2), Short(data, 3)),
            _ => throw new InvalidDataException($"A mesh is stored in an unknown way ({type}).")
        };

        static float Single(ReadOnlySpan<byte> data, int index)
            => BinaryPrimitives.ReadSingleLittleEndian(data[(index * 4)..]);

        static float HalfAt(ReadOnlySpan<byte> data, int index)
            => (float)BinaryPrimitives.ReadHalfLittleEndian(data[(index * 2)..]);

        static float Short(ReadOnlySpan<byte> data, int index)
            => BinaryPrimitives.ReadInt16LittleEndian(data[(index * 2)..]);
    }

    private static ushort[] ReadIndices(MdlFile file, int meshIndex, int detail)
    {
        var mesh = file.Meshes[meshIndex];
        var data = file.RemainingData.AsSpan(checked((int)(file.IndexOffset[detail] + mesh.StartIndex * sizeof(ushort))),
            checked((int)mesh.IndexCount * sizeof(ushort)));
        var result = new List<ushort>((int)mesh.IndexCount);
        for (var i = 0; i + 3 <= mesh.IndexCount; i += 3)
        {
            var (a, b, c) = (Read(data, i), Read(data, i + 1), Read(data, i + 2));
            if (a < mesh.VertexCount && b < mesh.VertexCount && c < mesh.VertexCount && a != b && b != c && a != c)
                result.AddRange([a, b, c]);
        }

        return [.. result];

        static ushort Read(ReadOnlySpan<byte> data, int index)
            => BinaryPrimitives.ReadUInt16LittleEndian(data[(index * sizeof(ushort))..]);
    }

    /// <summary> Makes all triangles counterclockwise when seen from the side that the normals point to. </summary>
    private static void TurnForward(SceneryVertex[] vertices, ushort[] indices)
    {
        var balance = 0;
        for (var i = 0; i < indices.Length; i += 3)
        {
            var (a, b, c) = (vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]);
            var facing = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            var side = Vector3.Dot(facing, a.Normal + b.Normal + c.Normal);
            balance += side > 0f ? 1 : side < 0f ? -1 : 0;
        }

        // Without normals, it is the other way around than in this program, as in all models of the game.
        if (balance < 0)
            Flip(indices);
    }

    private static void Flip(ushort[] indices)
    {
        for (var i = 0; i < indices.Length; i += 3)
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
    }

    private static List<SceneryMesh> CreateMeshes(List<Placed> placed, Matrix4x4 toOrigin)
    {
        var result = new List<SceneryMesh>();
        foreach (var (mesh, worlds) in placed)
        {
            // Mirrored ones show the back of their triangles.
            foreach (var group in worlds.Select(world => world * toOrigin).GroupBy(world => world.GetDeterminant() < 0f))
            {
                var indices = mesh.Indices;
                if (group.Key)
                    Flip(indices = [.. indices]);
                result.Add(new SceneryMesh(mesh.Vertices, indices, mesh.Material, [.. group]));
            }
        }

        return result;
    }

    #endregion

    #region Materials

    /// <summary> The material, or null for one that would look wrong. </summary>
    private SceneryMaterial? GetMaterial(string path, float distance)
    {
        path = path.ToLowerInvariant();
        if (_materials.TryGetValue(path, out var known))
            return known;

        SceneryMaterial? result = null;
        try
        {
            if (readFile(path) is { } data)
                result = CreateMaterial(new MtrlFile(data), path, distance);
            else
                AddProblem(path, "The material is missing.");
        }
        catch (Exception ex)
        {
            AddProblem(path, ex.Message);
        }

        return _materials[path] = result;
    }

    private SceneryMaterial? CreateMaterial(MtrlFile file, string path, float distance)
    {
        // All others are for water, light and fog.
        var shader = file.ShaderPackage.Name;
        if (!shader.StartsWith("bg", StringComparison.OrdinalIgnoreCase)
            && !shader.StartsWith("crystal", StringComparison.OrdinalIgnoreCase))
            return null;

        var size = distance < NearDistance ? NearTextureSize : FarTextureSize;
        // The details of a surface can not be seen from further away.
        var hasDetails = distance < MediumDistance;
        var flags = new Penumbra.GameData.Files.MaterialStructs.ShaderFlags(file.ShaderPackage.Flags);
        var diffuse = ReadTexture(file, DiffuseSampler, size);
        var isPlant = PlantNames.Any(name => path.Contains(name, StringComparison.Ordinal));
        return new SceneryMaterial(diffuse, ReadTexture(file, SecondDiffuseSampler, size),
            hasDetails ? ReadTexture(file, NormalSampler, size) : null,
            hasDetails ? ReadTexture(file, SecondNormalSampler, size) : null,
            isPlant || file.ShaderPackage.ShaderKeys.Any(key => key is { Key: OpacityKey, Value: OpacityKeyOn }),
            flags.EnableTransparency, flags.HideBackfaces);
    }

    private ViewerTexture? ReadTexture(MtrlFile file, uint samplerId, int size)
    {
        foreach (var sampler in file.ShaderPackage.Samplers)
            if (sampler.SamplerId == samplerId && sampler.TextureIndex < file.Textures.Length)
                return ReadTexture(file.Textures[sampler.TextureIndex].Path.ToLowerInvariant(), size);
        return null;
    }

    private ViewerTexture? ReadTexture(string path, int size)
    {
        // Materials that lack something use these instead.
        if (path.Length == 0 || path.Contains("/dummy", StringComparison.Ordinal))
            return null;
        if (_textures.TryGetValue(path, out var known))
            return known;

        ViewerTexture? result = null;
        try
        {
            if (readFile(path) is { } data)
            {
                result = Shrink(ViewerTexture.Parse(data), _textureMemory < MaximumTextureMemory ? size : SpareTextureSize);
                _textureMemory += result.Levels.Sum(level => (long)level.Data.Length);
            }
            else
            {
                AddProblem(path, "The texture is missing.");
            }
        }
        catch (Exception ex)
        {
            AddProblem(path, ex.Message);
        }

        return _textures[path] = result;
    }

    /// <summary> Lets go of the large versions of a texture. </summary>
    private static ViewerTexture Shrink(ViewerTexture texture, int size)
    {
        // The sizes of compressed textures have to be whole blocks.
        const int blockSize = 4;
        var first = 0;
        while (first + 1 < texture.Levels.Count && Math.Max(texture.Width, texture.Height) >> first > size
                                                && texture.Width >> (first + 1) >= blockSize
                                                && texture.Height >> (first + 1) >= blockSize
                                                && (texture.Width >> (first + 1)) % blockSize == 0
                                                && (texture.Height >> (first + 1)) % blockSize == 0)
            ++first;
        return first == 0
            ? texture
            : new ViewerTexture(texture.Width >> first, texture.Height >> first, texture.Format,
                texture.Levels.Skip(first).Select(level => level with { Data = level.Data.ToArray() }).ToArray());
    }

    #endregion

    #region Place of the character

    /// <summary> The ground below the first spot that has some. </summary>
    private static Vector3 FindGround(List<Placed> placed, List<Vector3> spots)
    {
        const float maximumClimb = 2f;
        const float maximumDrop = 6f;
        var fallback = (Vector3?)null;
        foreach (var spot in spots)
        {
            var heights = FindHeights(placed, spot, true);
            var close = heights.Where(height => height < spot.Y + maximumClimb && height > spot.Y - maximumDrop).ToArray();
            if (close.Length > 0)
                return spot with { Y = close.MinBy(height => Math.Abs(height - spot.Y)) };
            if (heights.Count > 0)
                fallback ??= spot with { Y = heights.MinBy(height => Math.Abs(height - spot.Y)) };
        }

        return fallback ?? spots[0];
    }

    private static bool HasRoof(List<Placed> placed, Vector3 origin)
    {
        const float maximumHeight = 30f;
        const float step = 1.5f;
        Vector3[] steps = [default, new(step, 0f, 0f), new(-step, 0f, 0f), new(0f, 0f, step), new(0f, 0f, -step)];
        // A lantern or the branch of a tree is not over all of them.
        return steps.All(offset => FindHeights(placed, origin + offset, false)
            .Any(height => height > origin.Y + 2f && height < origin.Y + maximumHeight));
    }

    /// <summary> How high everything is that a vertical line through a point goes through. </summary>
    private static List<float> FindHeights(List<Placed> placed, Vector3 point, bool onlyGround)
    {
        const float minimumFlatness = 0.6f;
        var result = new List<float>();
        foreach (var (mesh, worlds) in placed)
        {
            if (mesh.Material.IsCutOut || mesh.Material.IsTransparent)
                continue;

            foreach (var world in worlds)
            {
                var (minimum, maximum) = GetBounds(mesh, world);
                if (point.X < minimum.X || point.X > maximum.X || point.Z < minimum.Z || point.Z > maximum.Z)
                    continue;

                for (var i = 0; i < mesh.Indices.Length; i += 3)
                {
                    var a = Vector3.Transform(mesh.Vertices[mesh.Indices[i]].Position, world);
                    var b = Vector3.Transform(mesh.Vertices[mesh.Indices[i + 1]].Position, world);
                    var c = Vector3.Transform(mesh.Vertices[mesh.Indices[i + 2]].Position, world);
                    var area = (b.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (b.Z - a.Z);
                    if (Math.Abs(area) < 1e-8f)
                        continue;

                    var second = ((point.X - a.X) * (c.Z - a.Z) - (c.X - a.X) * (point.Z - a.Z)) / area;
                    var third = ((b.X - a.X) * (point.Z - a.Z) - (point.X - a.X) * (b.Z - a.Z)) / area;
                    if (second < 0f || third < 0f || second + third > 1f)
                        continue;

                    if (onlyGround && Math.Abs(Vector3.Normalize(Vector3.Cross(b - a, c - a)).Y) < minimumFlatness)
                        continue;

                    result.Add(a.Y + (b.Y - a.Y) * second + (c.Y - a.Y) * third);
                }
            }
        }

        return result;
    }

    private static (Vector3 Minimum, Vector3 Maximum) GetBounds(LoadedMesh mesh, in Matrix4x4 world)
    {
        var (minimum, maximum) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var i = 0; i < 8; ++i)
        {
            var corner = Vector3.Transform(new Vector3((i & 1) == 0 ? mesh.Minimum.X : mesh.Maximum.X,
                (i & 2) == 0 ? mesh.Minimum.Y : mesh.Maximum.Y, (i & 4) == 0 ? mesh.Minimum.Z : mesh.Maximum.Z), world);
            (minimum, maximum) = (Vector3.Min(minimum, corner), Vector3.Max(maximum, corner));
        }

        return (minimum, maximum);
    }

    /// <summary>
    /// How far to turn the place so that there is much to see behind the character, which looks along the third axis,
    /// and nothing between it and the viewer.
    /// </summary>
    private static float FindOpenView(List<Placed> placed, Vector3 origin)
    {
        const int count = 24;
        const float lowest = 0.7f;
        const float highest = 2.2f;
        const float range = 60f;
        const float viewerDistance = 5f;
        var open = Enumerable.Repeat(range, count).ToArray();
        // What stands out further away makes a view more interesting than an empty horizon.
        var interest = new float[count];
        foreach (var (mesh, worlds) in placed)
        {
            foreach (var world in worlds)
            {
                var (minimum, maximum) = GetBounds(mesh, world);
                var closest = Vector3.Clamp(origin, minimum, maximum) - origin;
                if (new Vector2(closest.X, closest.Z).Length() > range || maximum.Y < origin.Y + lowest)
                    continue;

                for (var i = 0; i < mesh.Indices.Length; i += 3)
                {
                    var a = Vector3.Transform(mesh.Vertices[mesh.Indices[i]].Position, world) - origin;
                    var b = Vector3.Transform(mesh.Vertices[mesh.Indices[i + 1]].Position, world) - origin;
                    var c = Vector3.Transform(mesh.Vertices[mesh.Indices[i + 2]].Position, world) - origin;
                    AddTriangle(a, b, c);
                }
            }
        }

        var best = 0;
        var bestScore = float.MinValue;
        for (var i = 0; i < count; ++i)
        {
            // Around the direction, as a window shows more than a line.
            var behind = Math.Min(open[i], Math.Min(open[(i + 1) % count], open[(i + count - 1) % count]));
            var opposite = (i + count / 2) % count;
            var front = Math.Min(open[opposite], Math.Min(open[(opposite + 1) % count], open[(opposite + count - 1) % count]));
            var score = Math.Min(behind, 25f) + Math.Min(front, viewerDistance) * 6f
                        + MathF.Min(interest[i] + interest[(i + 1) % count] + interest[(i + count - 1) % count], 60f) * 0.25f;
            if (score > bestScore)
                (best, bestScore) = (i, score);
        }

        // Turns that direction to the back.
        return MathF.PI - best * MathF.Tau / count;

        void AddTriangle(Vector3 a, Vector3 b, Vector3 c)
        {
            const float step = 1.5f;
            const int maximumSteps = 24;
            if (Math.Max(a.Y, Math.Max(b.Y, c.Y)) < lowest)
                return;

            var size = Math.Max(Vector3.Distance(a, b), Math.Max(Vector3.Distance(b, c), Vector3.Distance(a, c)));
            var steps = (int)Math.Clamp(size / step, 1f, maximumSteps);
            for (var i = 0; i <= steps; ++i)
                for (var j = 0; i + j <= steps; ++j)
                {
                    var point = a + (b - a) * ((float)i / steps) + (c - a) * ((float)j / steps);
                    var distance = new Vector2(point.X, point.Z).Length();
                    if (point.Y < lowest || distance is > range or < 0.01f)
                        continue;

                    var direction = (int)MathF.Round((MathF.Atan2(point.X, point.Z) + MathF.Tau) / (MathF.Tau / count)) % count;
                    if (point.Y < highest)
                        open[direction] = Math.Min(open[direction], distance);
                    if (distance > viewerDistance * 2f && point.Y > distance * 0.05f)
                        interest[direction] += 0.02f;
                }
        }
    }

    /// <summary> As they are on the screen. The game changes them with the weather and the time, which this does not read. </summary>
    private static (Vector3 Horizon, Vector3 Sky) GetColors(string levelPath, bool isOutdoors)
    {
        if (!isOutdoors)
            return (new Vector3(0.17f, 0.15f, 0.14f), new Vector3(0.08f, 0.07f, 0.08f));
        if (levelPath.Contains("/wil_", StringComparison.OrdinalIgnoreCase))
            return (new Vector3(0.86f, 0.79f, 0.68f), new Vector3(0.36f, 0.57f, 0.82f));
        if (levelPath.Contains("/fst_", StringComparison.OrdinalIgnoreCase))
            return (new Vector3(0.74f, 0.83f, 0.78f), new Vector3(0.36f, 0.58f, 0.76f));
        if (levelPath.Contains("/roc_", StringComparison.OrdinalIgnoreCase))
            return (new Vector3(0.82f, 0.87f, 0.92f), new Vector3(0.52f, 0.66f, 0.82f));
        return (new Vector3(0.75f, 0.85f, 0.93f), new Vector3(0.30f, 0.54f, 0.84f));
    }

    #endregion

    private void AddProblem(string path, string text)
    {
        if (_problems.Count < MaximumProblems)
            _problems.Add($"{Path.GetFileName(path)}: {text}");
        PluginLog.Verbose($"[Viewer] Could not read '{path}': {text}");
    }
}
