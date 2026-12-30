using System.Globalization;
using BCnEncoder.Shared;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;
using static Dellow.Services.LookTools.TextureEditor;

namespace Dellow.Services.LookTools;

/// <summary>
/// Puts pictures into the textures of skin and gear. A picture is pressed straight onto it, and every point of the surface below
/// it gets its color. So it is not stretched by the layout of the texture, and continues where one piece of it ends.
/// </summary>
internal static partial class SkinStamper
{
    // Skin that faces to the side fades out, as the picture would be stretched a lot there.
    private const float FadeStart = 0.1f;
    private const float FadeEnd = 0.35f;
    // The graphics card mixes neighboring points of a texture, so the edges of its pieces need a bit more.
    private const float Margin = 1.5f;
    // Below this, the pieces of the texture only touch.
    private const float SharedPart = 0.1f;
    // A picture close to the middle can have only a small part of its other side below it.
    private const float SharedSidePart = 0.02f;
    // In meters. What is this close to the middle of the body is on both sides.
    private const float MiddleWidth = 0.001f;
    // For textures that no other look uses.
    internal const string OwnFolder = "chara/dellow/";

    /// <summary> What else on the character has the same part of the texture as the place below a picture. </summary>
    [Flags]
    public enum TextureSharing
    {
        None = 0,
        OtherSide = 1,
        /// <summary> Fabric that repeats on the same side. </summary>
        Repeated = 2
    }

    /// <param name="Shape"> The number of the body that this is from. The first one that has a place on the texture decides. </param>
    private readonly record struct Triangle(ViewerVertex A, ViewerVertex B, ViewerVertex C, int Shape);

    /// <param name="Distance"> To the piece of the texture that it belongs to, in pixels. </param>
    /// <param name="Place"> On the picture, from zero to one. </param>
    /// <param name="Footprint"> How much of the picture the point covers, as a part of its longer side. </param>
    /// <param name="IsOtherSide"> Whether it is not on the side of the body that the middle of the picture is on. </param>
    private record struct Point(bool IsSet, int Shape, float Distance, bool IsOtherSide, Vector2 Place, float Footprint, float Strength)
    {
        /// <summary> What is inside a piece counts more than the margin of another one, the shown body more than the next, and the outside of
        /// gear more than its lining, which often has the same piece of the texture. </summary>
        public readonly (bool, int, bool, bool, float) Order
            => (Distance > 0f, Shape, IsOtherSide, Strength <= 0f, Distance);
    }

    /// <summary> Finds what is below one picture. The textures of a skin often have the same size, so nothing is looked for twice. </summary>
    private sealed class Surface(SkinStamp stamp, Triangle[] triangles)
    {
        private readonly ILookup<bool, Triangle> _triangles = Split(stamp, triangles);
        private readonly Dictionary<(int, int), (Dictionary<int, Point[]> Blocks, TextureSharing Sharing)> _known = [];

        /// <inheritdoc cref="SkinStamper.FindPoints"/>
        public Dictionary<int, Point[]> FindPoints(Level level, out TextureSharing sharing)
        {
            if (!_known.TryGetValue((level.Width, level.Height), out var known))
                _known[(level.Width, level.Height)] = known = (SkinStamper.FindPoints(level, stamp, _triangles[true], _triangles[false], out var isShared), isShared);
            sharing = known.Sharing;
            return known.Blocks;
        }

        private static ILookup<bool, Triangle> Split(SkinStamp stamp, Triangle[] triangles)
        {
            var projection = new Projection(stamp);
            return triangles.ToLookup(triangle => IsBelow(projection, triangle));
        }
    }

    /// <param name="bodies"> The character as it is, and after that without clothes, so that nothing ends below them. </param>
    /// <returns> The changed look, and a note for the user or null. </returns>
    public static (SnapshotMixer.Look Look, string? Note) Apply(SnapshotModelReader reader, IReadOnlyList<ViewerModel> bodies,
        IReadOnlyList<SkinStamp> stamps, NewFiles newFiles)
    {
        var look = reader.Files.Look;
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        var skins = bodies.Index().SelectMany(body => body.Item.Meshes.Where(mesh => mesh.TakesSkinPictures).Select(mesh => (Mesh: mesh, Shape: body.Index)))
            .GroupBy(item => item.Mesh.Material.Path, StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var isStamped = new bool[stamps.Count];
        var sharing = TextureSharing.None;
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Clothes can have bits of other skin, where it does not matter.
        var middles = stamps.Select(stamp => stamp.GearPath == null ? FindMaterial(bodies[0], stamp.Position) : null).ToArray();
        var isTooDark = false;
        JObject? design = null;
        foreach (var skin in skins)
            Change(skin.Key, () => Stamp(reader, skin.Key, skin.First().Mesh.Material,
                skin.SelectMany(item => GetTriangles(item.Mesh, item.Shape)).ToArray(), stamps, middles, isStamped, ref sharing));
        // Two pieces can share a material.
        foreach (var gear in bodies[0].Meshes.Where(mesh => mesh.TakesGearPictures).GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase))
            Change(gear.Key, () => StampGear(reader, gear.Key, gear.First().Material,
                gear.SelectMany(mesh => GetTriangles(mesh, 0).Select(triangle => (mesh.ModelPath, triangle)))
                    .ToLookup(item => item.ModelPath, item => item.triangle, StringComparer.OrdinalIgnoreCase), stamps, isStamped, ref sharing, ref isTooDark));

        RemoveUnused(reader, newFiles, files, replaced);
        var note = problems.Count > 0 ? $"Some of the pictures could not be added. {problems[0]}"
            : GetNote(stamps, isStamped, sharing)
              ?? (isTooDark ? "This gear uses all of its colors, so a picture on it is darker than it should be." : null);
        return (look with { Design = design ?? look.Design, Files = files, Swaps = swaps, NewFiles = newFiles }, note);

        // Nothing showed the advanced dyes of rows without any use, but now they would color the picture.
        void RemoveDyes(HashSet<uint> keys, IReadOnlyCollection<int> rows)
        {
            var dyes = ((design ?? look.Design)["Materials"] as JObject)?.Properties().Select(property => property.Name)
                .Where(name => uint.TryParse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key)
                               && keys.Contains(key & ~0xFFu) && rows.Contains((int)(key & 0xFF))).ToArray();
            if (dyes is not { Length: > 0 })
                return;

            design ??= (JObject)look.Design.DeepClone();
            foreach (var dye in dyes)
                ((JObject)design["Materials"]!).Remove(dye);
        }

        void Change(string material, Func<StampedMaterial?> stamp)
        {
            try
            {
                if (stamp() is not { } result)
                    return;

                foreach (var (index, content, original) in result.Textures)
                {
                    var hash = newFiles.Add(content, look.Files.GetValueOrDefault(original));
                    // Other materials can use the same texture without the picture.
                    var path = $"{OwnFolder}{hash[..16]}/{Path.GetFileName(original)}";
                    files[path] = hash;
                    if (original.StartsWith(OwnFolder, StringComparison.OrdinalIgnoreCase))
                        replaced.Add(original);
                    result.Material.Textures[index].Path = path;
                    result.Material.Textures[index].DX11 = false;
                }

                if (result.NewRows.Count > 0)
                    RemoveDyes(reader.GetDyeKeys(material), result.NewRows);
                files[material] = newFiles.Add(result.Material.Write(), look.Files.GetValueOrDefault(material));
                swaps.Remove(material);
            }
            catch (Exception ex)
            {
                PluginLog.Error($"[Stamp] '{material}' could not be changed: {ex}");
                problems.Add(ex.Message);
            }
        }
    }

    /// <summary>
    /// The textures of an earlier picture are large, and nothing shows them anymore once there is another one on the same skin.
    /// Without this, every new version of a look would keep the ones of all versions before it.
    /// </summary>
    /// <param name="replaced"> Textures that only Dellow knows, and that some of the skin does not use anymore. </param>
    private static void RemoveUnused(SnapshotModelReader reader, NewFiles newFiles, Dictionary<string, string> files, HashSet<string> replaced)
    {
        if (replaced.Count == 0)
            return;

        try
        {
            foreach (var (path, hash) in files.Where(file => file.Key.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)))
                if ((newFiles.GetValueOrDefault(hash) ?? reader.Files.Read(path)) is { } data)
                    foreach (var texture in new MtrlFile(data).Textures)
                    {
                        GamePaths.Tex.HandleDx11Path(texture, out var other);
                        replaced.Remove(other);
                        replaced.Remove(texture.Path);
                    }
        }
        catch (Exception ex)
        {
            // It may be one of the materials that still use them.
            PluginLog.Warning($"[Stamp] The textures of an earlier picture stay in the look: {ex.Message}");
            return;
        }

        foreach (var path in replaced)
            files.Remove(path);
    }

    private static string? FindMaterial(ViewerModel body, Vector3 position)
        => body.Meshes.Where(mesh => mesh.TakesSkinPictures).Where(mesh => mesh.Vertices.Length > 0)
            .MinBy(mesh => mesh.Vertices.Min(vertex => Vector3.DistanceSquared(vertex.Position, position)))?.Material.Path;

    private static IEnumerable<Triangle> GetTriangles(ViewerMesh mesh, int shape)
    {
        for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
            yield return new Triangle(mesh.Vertices[mesh.Indices[i]], mesh.Vertices[mesh.Indices[i + 1]], mesh.Vertices[mesh.Indices[i + 2]], shape);
    }

    private sealed record StampedMaterial(MtrlFile Material, IReadOnlyList<(int Index, byte[] Content, string Original)> Textures)
    {
        /// <summary> Rows of the table that had no use before. </summary>
        public IReadOnlyCollection<int> NewRows { get; init; } = [];
    }

    private static StampedMaterial? Stamp(SnapshotModelReader reader, string path, ViewerMaterial look, Triangle[] triangles,
        IReadOnlyList<SkinStamp> stamps, string?[] middles, bool[] isStamped, ref TextureSharing sharing)
    {
        // Most materials have nothing below a picture, and do not have to be read.
        var hits = stamps.Index().Where(stamp => stamp.Item.GearPath == null && triangles.Any(triangle => IsBelow(stamp.Item, triangle))).ToArray();
        if (hits.Length == 0)
            return null;

        var material = new MtrlFile(reader.Files.Read(path) ?? throw new FileNotFoundException("A material is missing."));
        if (FindTexture(reader, material, ShpkFile.DiffuseSamplerId) is not { } diffuse)
            throw new FileNotFoundException("The texture of the skin is missing.");

        var colors = Open(diffuse.Data) ?? throw new InvalidDataException("The texture of the skin has a format that Dellow cannot change.");
        var normal = FindTexture(reader, material, ShpkFile.NormalSamplerId);
        var details = normal is { } found ? TextureEditor.Open(found.Data) : null;
        var hasChanged = false;
        foreach (var (index, stamp) in hits)
        {
            var surface = new Surface(stamp, triangles);
            hasChanged |= isStamped[index] |= ChangeColors(colors, details, look, stamp, surface, out var isShared);
            if (path.Equals(middles[index], StringComparison.OrdinalIgnoreCase))
                sharing |= isShared;
            if (details != null)
                ChangeDetails(details, look, stamp, surface);
        }

        if (!hasChanged)
            return null;

        var textures = new List<(int, byte[], string)> { (diffuse.Index, colors.Data, diffuse.Path) };
        if (details != null)
            textures.Add((normal!.Value.Index, details.Data, normal.Value.Path));
        return new StampedMaterial(material, textures);
    }

    private static (int Index, string Path, byte[] Data)? FindTexture(SnapshotModelReader reader, MtrlFile material, uint samplerId)
    {
        foreach (var sampler in material.ShaderPackage.Samplers)
        {
            if (sampler.SamplerId != samplerId || sampler.TextureIndex >= material.Textures.Length)
                continue;

            var texture = material.Textures[sampler.TextureIndex];
            GamePaths.Tex.HandleDx11Path(texture, out var path);
            foreach (var candidate in new[] { path, texture.Path })
                if (reader.Files.Read(candidate) is { } data)
                    return (sampler.TextureIndex, candidate, data);
        }

        return null;
    }

    /// <summary> The shader colors the skin, so the texture gets what looks like the picture after that. </summary>
    private static bool ChangeColors(TextureEditor colors, TextureEditor? details, ViewerMaterial look, SkinStamp stamp, Surface surface,
        out TextureSharing sharing)
    {
        sharing = TextureSharing.None;
        var skin = Vector3.Max(look.Colors.Skin, new Vector3(0.001f));
        var tint = Vector3.Max(look.Tint, new Vector3(0.001f));
        var hasChanged = false;
        foreach (var level in colors.Levels)
        {
            var blocks = surface.FindPoints(level, out var isShared);
            if (level == colors.Levels[0])
                sharing |= isShared;
            hasChanged |= blocks.Count > 0;
            var detailLevel = details?.Levels.MinBy(item => Math.Abs(item.Width - level.Width)) ?? default;
            Parallel.ForEach(blocks, block =>
            {
                var (column, row) = (block.Key % level.Columns, block.Key / level.Columns);
                Span<ColorRgba32> pixels = stackalloc ColorRgba32[BlockPixels];
                Span<ColorRgba32> normals = stackalloc ColorRgba32[BlockPixels];
                var normalBlock = (-1, -1);
                colors.ReadBlock(level, column, row, pixels);
                for (var i = 0; i < BlockPixels; ++i)
                {
                    if (GetColor(stamp, block.Value[i]) is not { W: > 0f } color)
                        continue;

                    var influence = 0f;
                    if (details != null)
                    {
                        var x = (int)((column * BlockSize + i % BlockSize + 0.5f) / level.Width * detailLevel.Width);
                        var y = (int)((row * BlockSize + i / BlockSize + 0.5f) / level.Height * detailLevel.Height);
                        if (normalBlock != (x / BlockSize, y / BlockSize))
                        {
                            normalBlock = (x / BlockSize, y / BlockSize);
                            details.ReadBlock(detailLevel, normalBlock.Item1, normalBlock.Item2, normals);
                        }

                        influence = normals[y % BlockSize * BlockSize + x % BlockSize].b / 255f;
                    }

                    var pixel = pixels[i];
                    var plain = new Vector3(pixel.r, pixel.g, pixel.b) / 255f;
                    var before = plain * plain * Vector3.Lerp(Vector3.One, skin, influence);
                    var after = before * (1f - color.W) + new Vector3(color.X, color.Y, color.Z) / tint;
                    // The influence is lowered as well, because light colors would not be possible otherwise.
                    after = Vector3.SquareRoot(Vector3.Clamp(after / Vector3.Lerp(Vector3.One, skin, influence * (1f - color.W)),
                        Vector3.Zero, Vector3.One));
                    pixels[i] = new ColorRgba32(ToByte(after.X), ToByte(after.Y), ToByte(after.Z), pixel.a);
                }

                colors.WriteBlock(level, column, row, pixels);
            });
        }

        return hasChanged;
    }

    /// <summary> Takes the color of the skin and of the lips or fur out of what is below the picture. </summary>
    private static void ChangeDetails(TextureEditor details, ViewerMaterial look, SkinStamp stamp, Surface surface)
    {
        var hasLayer = look.Surface is ViewerSurface.Face or ViewerSurface.Fur;
        foreach (var level in details.Levels)
            Parallel.ForEach(surface.FindPoints(level, out _), block =>
            {
                var (column, row) = (block.Key % level.Columns, block.Key / level.Columns);
                Span<ColorRgba32> pixels = stackalloc ColorRgba32[BlockPixels];
                details.ReadBlock(level, column, row, pixels);
                var hasChanged = false;
                for (var i = 0; i < BlockPixels; ++i)
                {
                    if (GetColor(stamp, block.Value[i]) is not { W: > 0f } color)
                        continue;

                    var pixel = pixels[i];
                    var changed = new ColorRgba32(pixel.r, pixel.g, ToByte(pixel.b / 255f * (1f - color.W)),
                        hasLayer ? ToByte(pixel.a / 255f * (1f - color.W)) : pixel.a);
                    hasChanged |= !changed.Equals(pixel);
                    pixels[i] = changed;
                }

                if (hasChanged)
                    details.WriteBlock(level, column, row, pixels);
            });
    }

    private static byte ToByte(float value)
        => (byte)Math.Clamp(MathF.Round(value * byte.MaxValue), 0f, byte.MaxValue);

    /// <returns> The color as light, multiplied with how much of the skin it covers, which is the last number. </returns>
    private static Vector4 GetColor(SkinStamp stamp, Point point)
        => point.IsSet
            ? stamp.Picture.Sample(point.Place, point.Footprint * Math.Max(stamp.Picture.Width, stamp.Picture.Height)) * point.Strength
            : Vector4.Zero;

    /// <summary> A quick check that can say yes too often, but never no by mistake. </summary>
    private static bool IsBelow(SkinStamp stamp, in Triangle triangle)
        => IsBelow(new Projection(stamp), triangle);

    private static bool IsBelow(in Projection projection, in Triangle triangle)
    {
        var (a, b, c) = (projection.Apply(triangle.A.Position), projection.Apply(triangle.B.Position), projection.Apply(triangle.C.Position));
        var (minimum, maximum) = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
        return minimum is { X: < 1f, Y: < 1f, Z: < 1f } && maximum is { X: > -1f, Y: > -1f, Z: > -1f }
               && (projection.GetStrength(triangle.A.Normal) > 0f || projection.GetStrength(triangle.B.Normal) > 0f
                                                                  || projection.GetStrength(triangle.C.Normal) > 0f);
    }

    /// <summary> Where a point is below the picture. Everything that it covers is between -1 and 1. </summary>
    private readonly struct Projection
    {
        private readonly Vector3 _position;
        private readonly Vector3 _right;
        private readonly Vector3 _up;
        private readonly Vector3 _forward;
        private readonly Vector3 _normal;
        private readonly float _strength;

        public Projection(SkinStamp stamp)
        {
            var projection = stamp.GetProjection();
            (_position, _right, _up, _forward, _normal, _strength) = (projection.Position.AsVector3(), projection.Right.AsVector3(),
                projection.Up.AsVector3(), projection.Forward.AsVector3(), projection.Normal.AsVector3(), projection.Right.W);
        }

        public Vector3 Apply(Vector3 point)
            => new(Vector3.Dot(point - _position, _right), Vector3.Dot(point - _position, _up), Vector3.Dot(point - _position, _forward));

        public float GetStrength(Vector3 normal)
        {
            var part = Math.Clamp((Vector3.Dot(normal, _normal) / Math.Max(normal.Length(), 1e-6f) - FadeStart) / (FadeEnd - FadeStart), 0f, 1f);
            return part * part * (3f - 2f * part) * _strength;
        }
    }

    /// <summary> Finds what is below the picture on a level of the texture. </summary>
    /// <param name="below"> What can be below the picture. </param>
    /// <param name="others"> The rest of the skin. </param>
    /// <param name="sharing"> What else has the same part of the texture. </param>
    /// <returns> The points of each block that has any. </returns>
    private static Dictionary<int, Point[]> FindPoints(Level level, SkinStamp stamp, IEnumerable<Triangle> below,
        IEnumerable<Triangle> others, out TextureSharing sharing)
    {
        var projection = new Projection(stamp);
        var blocks = new Dictionary<int, Point[]>();
        var (mirrored, repeated) = (0, 0);
        foreach (var triangle in below)
        {
            var (a, b, c) = (projection.Apply(triangle.A.Position), projection.Apply(triangle.B.Position), projection.Apply(triangle.C.Position));
            var footprint = GetFootprint(level, triangle, stamp.Size);
            var isOtherSide = IsOtherSide(stamp, triangle);
            Visit(level, triangle, Margin, (x, y, weights, distance) =>
            {
                var place = a * weights.X + b * weights.Y + c * weights.Z;
                if (MathF.Abs(place.X) >= 1f || MathF.Abs(place.Y) >= 1f || MathF.Abs(place.Z) >= 1f)
                    return;

                var normal = triangle.A.Normal * weights.X + triangle.B.Normal * weights.Y + triangle.C.Normal * weights.Z;
                var key = y / BlockSize * level.Columns + x / BlockSize;
                if (!blocks.TryGetValue(key, out var points))
                    blocks[key] = points = new Point[BlockPixels];
                ref var point = ref points[y % BlockSize * BlockSize + x % BlockSize];
                var next = new Point(true, triangle.Shape, distance, isOtherSide, new Vector2(place.X + 1f, 1f - place.Y) / 2f, footprint,
                    projection.GetStrength(normal));
                // Many faces and the bodies of the game have the same texture on both sides.
                mirrored += point.IsSet && point.IsOtherSide != isOtherSide && point.Distance + distance <= 0f ? 1 : 0;
                if (!point.IsSet || next.Order.CompareTo(point.Order) < 0)
                    point = next;
            });
        }

        sharing = TextureSharing.None;
        if (blocks.Count == 0)
            return blocks;

        // The margin must not reach into a piece of the texture that is somewhere else on the body.
        var hasPoints = new bool[level.Columns * level.Rows];
        foreach (var block in blocks.Keys)
            hasPoints[block] = true;
        foreach (var triangle in others.Where(triangle => IsNear(level, triangle, hasPoints)))
        {
            var isOtherSide = IsOtherSide(stamp, triangle);
            var isAway = !isOtherSide && stamp.GearPath != null && IsAway(stamp, triangle);
            Visit(level, triangle, 0f, (x, y, _, _) =>
            {
                if (!blocks.TryGetValue(y / BlockSize * level.Columns + x / BlockSize, out var points))
                    return;

                ref var point = ref points[y % BlockSize * BlockSize + x % BlockSize];
                if (point.IsSet && (point.Distance > 0f || point.Shape > triangle.Shape && !isOtherSide))
                    point = default;
                else if (point.IsSet && isOtherSide)
                    ++mirrored;
                else if (point.IsSet && isAway)
                    ++repeated;
            });
        }

        var count = blocks.Values.Sum(points => points.Count(point => point.IsSet));
        sharing = (mirrored > count * SharedSidePart ? TextureSharing.OtherSide : TextureSharing.None) | (repeated > count * SharedPart ? TextureSharing.Repeated : TextureSharing.None);
        return blocks;
    }

    /// <summary> The lining and a second layer often have the same texture, but they are close to the picture. </summary>
    private static bool IsAway(SkinStamp stamp, in Triangle triangle)
        => Vector3.Distance((triangle.A.Position + triangle.B.Position + triangle.C.Position) / 3f, stamp.Position) > stamp.Size;

    private static bool IsOtherSide(SkinStamp stamp, in Triangle triangle)
        => (triangle.A.Position.X + triangle.B.Position.X + triangle.C.Position.X) * (stamp.Position.X < 0f ? -1f : 1f) < -MiddleWidth * 3f;

    /// <summary> Most triangles are on other parts of the texture, and going through their pixels would take long. </summary>
    private static bool IsNear(Level level, in Triangle triangle, bool[] blocks)
    {
        var (a, b, c) = GetPixels(level, triangle);
        var (minimum, maximum) = (Vector2.Min(a, Vector2.Min(b, c)) / BlockSize, Vector2.Max(a, Vector2.Max(b, c)) / BlockSize);
        if (!float.IsFinite(minimum.X + minimum.Y + maximum.X + maximum.Y))
            return false;
        if (maximum.X - minimum.X > level.Columns || maximum.Y - minimum.Y > level.Rows)
            return true;

        // The last block can be smaller, so this looks a bit further.
        for (var y = (int)MathF.Floor(minimum.Y) - 1; y <= maximum.Y + 1f; ++y)
        for (var x = (int)MathF.Floor(minimum.X) - 1; x <= maximum.X + 1f; ++x)
            if (blocks[Wrap(y, level.Rows) * level.Columns + Wrap(x, level.Columns)])
                return true;
        return false;
    }

    private static (Vector2 A, Vector2 B, Vector2 C) GetPixels(Level level, in Triangle triangle)
    {
        var scale = new Vector2(level.Width, level.Height);
        // Textures repeat, and some models use that.
        var tile = (triangle.A.Uv + triangle.B.Uv + triangle.C.Uv) / 3f;
        tile = new Vector2(MathF.Floor(tile.X), MathF.Floor(tile.Y));
        return ((triangle.A.Uv - tile) * scale, (triangle.B.Uv - tile) * scale, (triangle.C.Uv - tile) * scale);
    }

    private static float GetFootprint(Level level, in Triangle triangle, float size)
    {
        var area = Vector3.Cross(triangle.B.Position - triangle.A.Position, triangle.C.Position - triangle.A.Position).Length();
        var (first, second) = ((triangle.B.Uv - triangle.A.Uv) * new Vector2(level.Width, level.Height),
            (triangle.C.Uv - triangle.A.Uv) * new Vector2(level.Width, level.Height));
        var pixels = MathF.Abs(first.X * second.Y - first.Y * second.X);
        return pixels < 1e-6f ? 1f : MathF.Sqrt(area / pixels) / Math.Max(size, 1e-6f);
    }

    private delegate void PixelAction(int x, int y, Vector3 weights, float distance);

    /// <summary> Goes through the pixels of a triangle on the texture, and those that are close to it. </summary>
    private static void Visit(Level level, in Triangle triangle, float margin, PixelAction action)
        => Visit(level, triangle, margin, 0, level.Height, action);

    /// <param name="top"> The first row of pixels to visit. </param>
    /// <param name="height"> How many rows to visit. </param>
    private static void Visit(Level level, in Triangle triangle, float margin, int top, int height, PixelAction action)
    {
        var (a, b, c) = GetPixels(level, triangle);
        var area = Cross(b - a, c - a);
        if (MathF.Abs(area) < 1e-6f || !float.IsFinite(area))
            return;

        var minimum = Vector2.Min(a, Vector2.Min(b, c)) - new Vector2(margin + 0.5f);
        var maximum = Vector2.Max(a, Vector2.Max(b, c)) + new Vector2(margin - 0.5f);
        // Nothing sensible is this large.
        if (maximum.X - minimum.X > level.Width + 8f || maximum.Y - minimum.Y > level.Height + 8f)
            return;

        for (var y = (int)MathF.Ceiling(minimum.Y); y <= maximum.Y; ++y)
        {
            var row = Wrap(y, level.Height);
            if (row < top || row >= top + height)
                continue;

            for (var x = (int)MathF.Ceiling(minimum.X); x <= maximum.X; ++x)
            {
                var pixel = new Vector2(x + 0.5f, y + 0.5f);
                var weights = new Vector3(Cross(b - pixel, c - pixel), Cross(c - pixel, a - pixel), Cross(a - pixel, b - pixel)) / area;
                var distance = 0f;
                if (weights.X < 0f || weights.Y < 0f || weights.Z < 0f)
                {
                    if (margin <= 0f)
                        continue;

                    distance = MathF.Sqrt(Math.Min(GetDistance(pixel, a, b), Math.Min(GetDistance(pixel, b, c), GetDistance(pixel, c, a))));
                    if (distance > margin)
                        continue;
                }

                action(Wrap(x, level.Width), row, weights, distance);
            }
        }
    }

    private static int Wrap(int value, int size)
        => (value % size + size) % size;

    private static float Cross(Vector2 first, Vector2 second)
        => first.X * second.Y - first.Y * second.X;

    /// <summary> The square of how far a point is from a line. </summary>
    private static float GetDistance(Vector2 point, Vector2 start, Vector2 end)
    {
        var line = end - start;
        var part = Math.Clamp(Vector2.Dot(point - start, line) / Math.Max(line.LengthSquared(), 1e-12f), 0f, 1f);
        return Vector2.DistanceSquared(point, start + line * part);
    }
}
