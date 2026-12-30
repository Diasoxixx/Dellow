using System.Threading;
using BCnEncoder.Shared;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Files;
using static Dellow.Services.LookTools.TextureEditor;

namespace Dellow.Services.LookTools;

/// <param name="Fade"> How far below the neck the body has its own color again, in meters. </param>
/// <param name="IsWholeBody"> Whether the rest of the body gets the average change, too. </param>
public sealed record NeckMatch(float Fade, bool IsWholeBody)
{
    public const float SmallestFade = 0.03f;
    public const float LargestFade = 0.3f;
    public static readonly NeckMatch Usual = new(0.12f, false);
}

/// <summary>
/// The part that gives the skin of the body the color of the face where they meet. A face and a body of different mods often have
/// other colors. Only the texture of the body changes, by a factor, so tattoos and pores stay.
/// </summary>
internal static partial class SkinStamper
{
    // In meters. The neck of a body and a face can overlap or have a small gap.
    private const float NeckReach = 0.012f;
    // Points this close decide about the color of a place together, so that the pores do not matter.
    private const float NeckSpread = 0.02f;
    private const float SmallestTurn = 0.3f;
    private const int SmallestSampleCount = 12;
    // Tattoos and makeup at the neck are no difference of the skin.
    private const float LargestOutlier = 0.35f;
    private const float LargestChange = 1.4f;
    // The inside of the mouth can reach down into the neck. It is much darker than skin, and the teeth are much brighter.
    private const float LargestContrast = 2.5f;
    private const int UsualSampleCount = 2000;
    // Nobody can see less than this.
    private const float SmallestChange = 0.025f;
    private const int BandRows = 32;
    // Wide enough for the smaller versions of a texture, which mix points from outside of a piece.
    private const float NeckMargin = 2f;

    private readonly record struct ColorSample(Vector3 Position, Vector3 Normal, Vector3 Color);

    /// <param name="Change"> The logarithm of what the light has to be multiplied with. </param>
    private readonly record struct NeckPoint(Vector3 Position, Vector3 Change);

    /// <summary> The colors that the shader makes out of the textures of a skin, without light. </summary>
    private sealed class SkinColors
    {
        private readonly TextureEditor _colors;
        private readonly TextureEditor? _details;
        private readonly ViewerMaterial _look;

        public SkinColors(SnapshotModelReader reader, ViewerMaterial look)
        {
            _look = look;
            Material = new MtrlFile(reader.Files.Read(look.Path) ?? throw new FileNotFoundException("A material of the skin is missing."));
            Diffuse = FindTexture(reader, Material, ShpkFile.DiffuseSamplerId) ?? throw new FileNotFoundException("A texture of the skin is missing.");
            _colors = OpenNumbers(Diffuse.Data) ?? throw new InvalidDataException("A texture of the skin has a format that Dellow cannot change.");
            _details = FindTexture(reader, Material, ShpkFile.NormalSamplerId) is { } normal ? OpenNumbers(normal.Data) : null;
        }

        public MtrlFile Material { get; }
        public (int Index, string Path, byte[] Data) Diffuse { get; }

        /// <summary> The average of the points next to a place. </summary>
        public Vector3 Sample(Vector2 uv)
        {
            var influence = _details == null ? 1f : Read(_details, uv, 1f, false).Z;
            return Read(_colors, uv, 2f, true) * Vector3.Lerp(Vector3.One, _look.Colors.Skin, influence) * _look.Tint;
        }

        private static Vector3 Read(TextureEditor texture, Vector2 uv, float exponent, bool isColor)
        {
            var level = texture.Levels[0];
            var (x, y) = ((int)MathF.Floor((uv.X - MathF.Floor(uv.X)) * level.Width), (int)MathF.Floor((uv.Y - MathF.Floor(uv.Y)) * level.Height));
            (x, y) = (Math.Clamp(x, 0, level.Width - 1), Math.Clamp(y, 0, level.Height - 1));
            Span<ColorRgba32> pixels = stackalloc ColorRgba32[BlockPixels];
            texture.ReadBlock(level, x / BlockSize, y / BlockSize, pixels);
            var sum = Vector3.Zero;
            var count = 0;
            for (var i = 0; i < BlockPixels; ++i)
            {
                // The last block of a tiny texture is not full.
                if (x / BlockSize * BlockSize + i % BlockSize >= level.Width || y / BlockSize * BlockSize + i / BlockSize >= level.Height)
                    continue;

                var color = new Vector3(pixels[i].r, pixels[i].g, pixels[i].b) / byte.MaxValue;
                sum += isColor && exponent > 1f ? color * color : color;
                ++count;
            }

            return sum / Math.Max(count, 1);
        }
    }

    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    /// <returns> The changed look, or the same one if there is nothing to change, and a note for the user. </returns>
    public static (SnapshotMixer.Look Look, string Note) MatchNeck(SnapshotModelReader reader, IReadOnlyList<ViewerModel> bodies, NeckMatch match,
        NewFiles newFiles)
    {
        var look = reader.Files.Look;
        var meshes = bodies.SelectMany(body => body.Meshes).Where(mesh => mesh.TakesSkinPictures).ToArray();
        if (meshes.Any(mesh => mesh.Material.Surface == ViewerSurface.Fur))
            return (look, "Fur has its own colors, so this does not work for Hrothgar.");

        // The model between them can have either skin.
        var skins = meshes.ToLookup(mesh => mesh.Material.Surface == ViewerSurface.Face);
        var body = skins[false].GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.First().Material, Triangles: GetTriangles(group))).ToArray();
        var face = skins[true].GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.First().Material, Triangles: GetTriangles(group))).ToArray();
        if (face.Length == 0)
            return (look, "The skin of the face could not be read.");

        var faceColors = face.SelectMany(item => ReadSkin(reader, item.Material, item.Triangles,
            FindNear(item.Triangles, body.SelectMany(other => other.Triangles)))).ToArray();
        var parts = new List<(SkinColors Skin, Triangle[] Triangles, NeckPoint[] Points)>();
        foreach (var (material, triangles) in body)
        {
            var near = FindNear(triangles, face.SelectMany(item => item.Triangles));
            var samples = ReadSkin(reader, material, near, near);
            var points = faceColors.Length < SmallestSampleCount || samples.Length < SmallestSampleCount ? [] : Compare(samples, faceColors);
            if (points.Length > 0 || match.IsWholeBody)
                parts.Add((new SkinColors(reader, material), triangles, points));
        }

        if (parts.Sum(part => part.Points.Length) == 0)
            return (look, "The skin of the body does not reach the face, so there is nothing to match.");

        var all = parts.SelectMany(part => part.Points).ToArray();
        var average = all.Aggregate(Vector3.Zero, (sum, point) => sum + point.Change) / all.Length;
        if (all.Average(point => Vector3.Abs(point.Change).Length()) < SmallestChange)
            return (look, "The body already has the color of the face at the neck.");

        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Several materials often share a texture.
        foreach (var (skin, triangles, points) in parts)
        {
            // Skin that is not next to the face is only a part of the whole body.
            var near = points.Length > 0 ? points : all;
            if (ChangeColors(skin.Diffuse.Data, triangles, near, average, match) is not { } content)
                continue;

            var hash = newFiles.Add(content, look.Files.GetValueOrDefault(skin.Diffuse.Path));
            var path = $"{OwnFolder}{hash[..16]}/{Path.GetFileName(skin.Diffuse.Path)}";
            files[path] = hash;
            if (skin.Diffuse.Path.StartsWith(OwnFolder, StringComparison.OrdinalIgnoreCase))
                replaced.Add(skin.Diffuse.Path);
            skin.Material.Textures[skin.Diffuse.Index].Path = path;
            skin.Material.Textures[skin.Diffuse.Index].DX11 = false;
            var materialPath = body.First(item => item.Triangles == triangles).Material.Path;
            files[materialPath] = newFiles.Add(skin.Material.Write(), look.Files.GetValueOrDefault(materialPath));
            swaps.Remove(materialPath);
        }

        RemoveUnused(reader, newFiles, files, replaced);
        return (look with { Files = files, Swaps = swaps, NewFiles = newFiles }, Describe(average));
    }

    private static string Describe(Vector3 change)
    {
        var brightness = MathF.Exp(-GetLight(change));
        var percent = MathF.Round(MathF.Abs(brightness - 1f) * 100f);
        return percent < 1f ? "The body had another tone than the face at the neck. Now they match."
            : string.Create(CultureInfo.InvariantCulture, $"The body was {(brightness < 1f ? "darker" : "lighter")} than the face at the neck, by {percent:0}%. Now they match.");
    }

    /// <summary> Most of them are there twice, with and without clothes. </summary>
    private static Triangle[] GetTriangles(IEnumerable<ViewerMesh> meshes)
        => meshes.SelectMany(mesh => GetTriangles(mesh, 0))
            .DistinctBy(triangle => (triangle.A.Position, triangle.B.Position, triangle.C.Position, triangle.A.Uv, triangle.B.Uv, triangle.C.Uv)).ToArray();

    /// <summary> The triangles that are next to the other skin, and face the same way. </summary>
    private static Triangle[] FindNear(IEnumerable<Triangle> triangles, IEnumerable<Triangle> others)
    {
        var cells = others.SelectMany(triangle => new[] { triangle.A, triangle.B, triangle.C }).Select(vertex => (vertex.Position, vertex.Normal))
            .Distinct().ToLookup(vertex => GetCell(vertex.Position));
        return triangles.Where(triangle =>
        {
            var center = (triangle.A.Position + triangle.B.Position + triangle.C.Position) / 3f;
            var normal = GetNormal(triangle);
            var (x, y, z) = GetCell(center);
            for (var i = x - 1; i <= x + 1; ++i)
            for (var j = y - 1; j <= y + 1; ++j)
            for (var k = z - 1; k <= z + 1; ++k)
                foreach (var (position, other) in cells[(i, j, k)])
                    if (Vector3.DistanceSquared(position, center) < NeckReach * NeckReach
                        && Vector3.Dot(normal, other) > SmallestTurn * other.Length())
                        return true;
            return false;
        }).ToArray();

        static (int, int, int) GetCell(Vector3 position)
            => ((int)MathF.Floor(position.X / NeckReach), (int)MathF.Floor(position.Y / NeckReach), (int)MathF.Floor(position.Z / NeckReach));
    }

    private static Vector3 GetNormal(in Triangle triangle)
        => triangle.A.Normal + triangle.B.Normal + triangle.C.Normal is var sum && sum.LengthSquared() > 1e-12f ? Vector3.Normalize(sum) : Vector3.UnitY;

    /// <summary> The colors next to the seam, without the ones that are no skin. </summary>
    /// <param name="all"> The triangles that tell what color the skin has. The neck of a body can already have another one than the rest. </param>
    private static ColorSample[] ReadSkin(SnapshotModelReader reader, ViewerMaterial material, Triangle[] all, Triangle[] near)
    {
        if (near.Length == 0)
            return [];

        var step = Math.Max(1, all.Length / UsualSampleCount);
        var usual = ReadSamples(reader, material, all.Where((_, index) => index % step == 0))
            .Zip(all.Where((_, index) => index % step == 0), (sample, triangle) => (Light: GetLight(sample.Color),
                Area: Vector3.Cross(triangle.B.Position - triangle.A.Position, triangle.C.Position - triangle.A.Position).Length()))
            .OrderBy(item => item.Light).ToArray();
        var rest = usual.Sum(item => item.Area) / 2f;
        var middle = usual.FirstOrDefault(item => (rest -= item.Area) <= 0f, usual[^1]).Light;
        return ReadSamples(reader, material, near)
            .Where(sample => GetLight(sample.Color) is var light && light > middle / LargestContrast && light < middle * LargestContrast).ToArray();
    }

    private static float GetLight(Vector3 color)
        => Vector3.Dot(color, new Vector3(0.2126f, 0.7152f, 0.0722f));

    /// <summary> Only from inside of the triangles, since there can be any color next to the pieces of a texture. </summary>
    private static IEnumerable<ColorSample> ReadSamples(SnapshotModelReader reader, ViewerMaterial material, IEnumerable<Triangle> triangles)
    {
        SkinColors? colors = null;
        foreach (var triangle in triangles)
        {
            colors ??= new SkinColors(reader, material);
            var center = (triangle.A.Uv + triangle.B.Uv + triangle.C.Uv) / 3f;
            yield return new ColorSample((triangle.A.Position + triangle.B.Position + triangle.C.Position) / 3f, GetNormal(triangle), colors.Sample(center));
        }
    }

    /// <summary> Finds how the color of the body has to change at each place of the neck. </summary>
    private static NeckPoint[] Compare(ColorSample[] body, ColorSample[] face)
    {
        var points = body.Select(sample => (sample.Position, First: Average(body, sample), Second: Average(face, sample)))
            .Where(item => item is { First: not null, Second: not null })
            .Select(item => new NeckPoint(item.Position, Log(item.Second!.Value) - Log(item.First!.Value))).ToArray();
        if (points.Length == 0)
            return points;

        var middle = new Vector3(GetMedian(point => point.X), GetMedian(point => point.Y), GetMedian(point => point.Z));
        var (lowest, highest) = (middle - new Vector3(LargestOutlier), middle + new Vector3(LargestOutlier));
        var limit = new Vector3(LargestChange);
        return points.Select(point => point with { Change = Vector3.Clamp(Vector3.Clamp(point.Change, lowest, highest), -limit, limit) }).ToArray();

        float GetMedian(Func<Vector3, float> get)
            => points.Select(point => get(point.Change)).Order().ElementAt(points.Length / 2);

        static Vector3 Log(Vector3 color)
            => new(MathF.Log(Math.Max(color.X, 0.002f)), MathF.Log(Math.Max(color.Y, 0.002f)), MathF.Log(Math.Max(color.Z, 0.002f)));

        static Vector3? Average(ColorSample[] samples, in ColorSample place)
        {
            var (sum, total) = (Vector3.Zero, 0f);
            foreach (var sample in samples)
            {
                var distance = Vector3.DistanceSquared(sample.Position, place.Position);
                if (distance > NeckSpread * NeckSpread * 4f || Vector3.Dot(sample.Normal, place.Normal) < 0f)
                    continue;

                var weight = MathF.Exp(-distance / (NeckSpread * NeckSpread));
                sum += sample.Color * weight;
                total += weight;
            }

            return total > 0f ? sum / total : null;
        }
    }

    /// <summary> What each point of the skin has to be multiplied with, as a logarithm. Nothing for the points that stay. </summary>
    private static Vector3 GetChange(Vector3 position, NeckPoint[] points, Vector3 average, NeckMatch match)
    {
        var nearest = float.MaxValue;
        foreach (var point in points)
            nearest = Math.Min(nearest, Vector3.DistanceSquared(point.Position, position));
        nearest = MathF.Sqrt(nearest);
        var rest = match.IsWholeBody ? average : Vector3.Zero;
        // The seam itself has all of it.
        var part = 1f - Math.Clamp((nearest - NeckReach / 2f) / match.Fade, 0f, 1f);
        if (part <= 0f)
            return rest;

        // Further away, more of the points decide together, so there are no stripes.
        var spread = NeckSpread + nearest;
        var (sum, total) = (Vector3.Zero, 0f);
        foreach (var point in points)
        {
            var weight = MathF.Exp((nearest * nearest - Vector3.DistanceSquared(point.Position, position)) / (spread * spread));
            sum += point.Change * weight;
            total += weight;
        }

        return Vector3.Lerp(rest, sum / total, part * part * (3f - 2f * part));
    }

    /// <returns> The texture, or null if none of it changed. </returns>
    private static byte[]? ChangeColors(byte[] texture, Triangle[] triangles, NeckPoint[] points, Vector3 average, NeckMatch match)
    {
        var colors = Open(texture) ?? throw new InvalidDataException("The texture of the skin has a format that Dellow cannot change.");
        var places = triangles.SelectMany(triangle => new[] { triangle.A.Position, triangle.B.Position, triangle.C.Position }).Distinct().ToArray();
        var changes = places.AsParallel().Select(place => (Place: place, Change: GetChange(place, points, average, match)))
            .ToDictionary(item => item.Place, item => item.Change);
        var changed = triangles.Select(triangle => (Triangle: triangle, A: changes[triangle.A.Position], B: changes[triangle.B.Position],
            C: changes[triangle.C.Position])).Where(item => item.A != default || item.B != default || item.C != default).ToArray();
        if (changed.Length == 0)
            return null;

        var hasChanged = false;
        foreach (var level in colors.Levels)
        {
            // All of a large texture at once would need a lot of memory.
            var bands = Enumerable.Range(0, (level.Rows + BandRows - 1) / BandRows).ToArray();
            var inBand = Array.ConvertAll(bands, _ => new List<int>());
            for (var i = 0; i < changed.Length; ++i)
            {
                var (a, b, c) = GetPixels(level, changed[i].Triangle);
                var (top, bottom) = (Math.Min(a.Y, Math.Min(b.Y, c.Y)) - NeckMargin, Math.Max(a.Y, Math.Max(b.Y, c.Y)) + NeckMargin);
                if (!float.IsFinite(top + bottom) || bottom - top > level.Height + NeckMargin * 2f + 1f)
                    continue;

                var last = -1;
                for (var row = (int)MathF.Floor(top / BlockSize); row <= bottom / BlockSize; ++row)
                    if (Wrap(row, level.Rows) / BandRows is var band && band != last)
                        inBand[last = band].Add(i);
            }

            Parallel.ForEach(bands.Where(band => inBand[band].Count > 0), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, band =>
            {
                var first = band * BandRows * BlockSize;
                var height = Math.Min(BandRows * BlockSize, level.Height - first);
                // The change, and how sure it is: points inside of a triangle count much more than the ones next to it.
                var sums = new Vector4[level.Width * height];
                foreach (var i in inBand[band].Distinct())
                {
                    var (triangle, a, b, c) = changed[i];
                    Visit(level, triangle, NeckMargin, first, height, (x, y, weights, distance) =>
                    {
                        // The margin goes on like the edge.
                        weights = Vector3.Clamp(weights, Vector3.Zero, Vector3.One);
                        weights /= weights.X + weights.Y + weights.Z;
                        var weight = distance > 0f ? 0.001f / (1f + distance * distance) : 1f;
                        sums[(y - first) * level.Width + x] += new Vector4((a * weights.X + b * weights.Y + c * weights.Z) * weight, weight);
                    });
                }

                Span<ColorRgba32> pixels = stackalloc ColorRgba32[BlockPixels];
                for (var row = 0; row < (height + BlockSize - 1) / BlockSize; ++row)
                for (var column = 0; column < level.Columns; ++column)
                {
                    var isRead = false;
                    var isDifferent = false;
                    for (var i = 0; i < BlockPixels; ++i)
                    {
                        var (x, y) = (column * BlockSize + i % BlockSize, row * BlockSize + i / BlockSize);
                        if (x >= level.Width || y >= height || sums[y * level.Width + x] is not { W: > 0f } sum)
                            continue;

                        // The shader squares the texture, so half of the logarithm is right.
                        var change = new Vector3(sum.X, sum.Y, sum.Z) / sum.W / 2f;
                        if (!isRead)
                            colors.ReadBlock(level, column, band * BandRows + row, pixels);
                        isRead = true;
                        var pixel = pixels[i];
                        var next = new ColorRgba32(ToByte(pixel.r / 255f * MathF.Exp(change.X)), ToByte(pixel.g / 255f * MathF.Exp(change.Y)),
                            ToByte(pixel.b / 255f * MathF.Exp(change.Z)), pixel.a);
                        isDifferent |= !next.Equals(pixel);
                        pixels[i] = next;
                    }

                    if (!isDifferent)
                        continue;

                    colors.WriteBlock(level, column, band * BandRows + row, pixels);
                    Volatile.Write(ref hasChanged, true);
                }
            });
        }

        return hasChanged ? colors.Data : null;
    }
}
