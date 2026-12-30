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
    // In meters. The skin this close to the seam gets all of the color.
    private const float NeckReach = 0.006f;
    // Where the colors are read: how far apart along the seam, and how far away from it.
    private const float SampleDistance = 0.005f;
    private static readonly float[] SampleDepths = [0.002f, 0.005f, 0.008f];
    // Points this close decide about the color of a place together, so that the pores do not matter.
    private const float NeckSpread = 0.02f;
    private const int SmallestSampleCount = 12;
    // Tattoos and makeup at the neck are no difference of the skin.
    private const float LargestOutlier = 0.35f;
    private const float LargestChange = 1.4f;
    // Nobody can see less than this.
    private const float SmallestChange = 0.012f;
    // The same for the shine, from zero to one.
    private const float LargestShineOutlier = 0.2f;
    private const float SmallestShineChange = 0.015f;
    // The pattern of the pores and how strong it is. Its size depends on the layout of the texture, so that one stays.
    private static readonly uint[] PoreIds = [0x4255F2F4, 0x12C6AC9F];
    private const int BandRows = 32;
    // Wide enough for the smaller versions of a texture, which mix points from outside of a piece.
    private const float NeckMargin = 2f;

    /// <param name="Shine"> How much it shines, how rough it is and how much light goes through, or null if that could not be read. </param>
    private readonly record struct ColorSample(Vector3 Position, Vector3 Normal, Vector3 Color, Vector3? Shine);

    /// <param name="Change"> For colors, the logarithm of what the light has to be multiplied with. For the shine, what has to be added. </param>
    private readonly record struct NeckPoint(Vector3 Position, Vector3 Change);

    /// <summary> The colors that the shader makes out of the textures of a skin, without light. </summary>
    private sealed class SkinColors
    {
        private readonly TextureEditor _colors;
        private readonly TextureEditor? _details;
        private readonly TextureEditor? _shine;
        private readonly ViewerMaterial _look;

        public SkinColors(SnapshotModelReader reader, ViewerMaterial look)
        {
            _look = look;
            Material = new MtrlFile(reader.Files.Read(look.Path) ?? throw new FileNotFoundException("A material of the skin is missing."));
            Diffuse = FindTexture(reader, Material, ShpkFile.DiffuseSamplerId) ?? throw new FileNotFoundException("A texture of the skin is missing.");
            _colors = OpenNumbers(Diffuse.Data) ?? throw new InvalidDataException("A texture of the skin has a format that Dellow cannot change.");
            _details = FindTexture(reader, Material, ShpkFile.NormalSamplerId) is { } normal ? OpenNumbers(normal.Data) : null;
            Mask = FindTexture(reader, Material, ShpkFile.MaskSamplerId);
            _shine = Mask is { } mask ? Open(mask.Data, 0) : null;
        }

        public MtrlFile Material { get; }
        public (int Index, string Path, byte[] Data) Diffuse { get; }
        public (int Index, string Path, byte[] Data)? Mask { get; }

        /// <summary> The average of the points next to a place. </summary>
        public Vector3 Sample(Vector2 uv)
        {
            var influence = _details == null ? 1f : Read(_details, uv, false).Z;
            return Read(_colors, uv, true) * Vector3.Lerp(Vector3.One, _look.Colors.Skin, influence) * _look.Tint;
        }

        public Vector3? SampleShine(Vector2 uv)
            => _shine == null ? null : Read(_shine, uv, false);

        private static Vector3 Read(TextureEditor texture, Vector2 uv, bool isColor)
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
                sum += isColor ? color * color : color;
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

        var seams = NeckJoiner.FindSeams(bodies);
        var faceSkins = face.Select(item => (item.Material, Samples: ReadSamples(reader, item.Material, item.Triangles, seams.Face).ToArray())).ToArray();
        var faceSamples = faceSkins.SelectMany(item => item.Samples).ToArray();
        var parts = new List<(SkinColors Skin, string Path, Triangle[] Triangles, NeckPoint[] Colors, NeckPoint[] Shine)>();
        foreach (var (material, triangles) in body)
        {
            var samples = ReadSamples(reader, material, triangles, seams.Body).ToArray();
            var isSeam = faceSamples.Length >= SmallestSampleCount && samples.Length >= SmallestSampleCount;
            if (isSeam || match.IsWholeBody)
                parts.Add((new SkinColors(reader, material), material.Path, triangles,
                    isSeam ? Compare(samples, faceSamples, sample => GetLogarithm(sample.Color), LargestOutlier) : [],
                    isSeam ? Compare(samples, faceSamples, sample => sample.Shine, LargestShineOutlier) : []));
        }

        var colors = parts.SelectMany(part => part.Colors).ToArray();
        if (colors.Length == 0)
            return (look, "The skin of the body does not reach the face, so there is nothing to match.");

        var shine = parts.SelectMany(part => part.Shine).ToArray();
        var (color, hasColor) = GetAverage(colors, SmallestChange);
        var (gloss, hasShine) = GetAverage(shine, SmallestShineChange);
        // The one with the most of the seam.
        var pores = ReadPores(new MtrlFile(reader.Files.Read(faceSkins.MaxBy(item => item.Samples.Length).Material.Path)!));
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasPores = false;
        foreach (var part in parts)
        {
            // Skin that is not next to the face is only a part of the whole body.
            var hasChanged = hasColor && Change(part, part.Skin.Diffuse, part.Colors.Length > 0 ? part.Colors : colors, color, true);
            if (hasShine && part.Skin.Mask is { } mask)
                hasChanged |= Change(part, mask, part.Shine.Length > 0 ? part.Shine : shine, gloss, false);
            if (WritePores(part.Skin.Material, pores))
                hasChanged = hasPores = true;
            if (!hasChanged)
                continue;

            files[part.Path] = newFiles.Add(part.Skin.Material.Write(), look.Files.GetValueOrDefault(part.Path));
            swaps.Remove(part.Path);
        }

        if (!hasColor && !hasShine && !hasPores)
            return (look, "The body already has the color and the shine of the face at the neck.");

        RemoveUnused(reader, newFiles, files, replaced);
        return (look with { Files = files, Swaps = swaps, NewFiles = newFiles }, Describe(hasColor ? color : null, hasShine ? gloss : null));

        bool Change((SkinColors Skin, string Path, Triangle[] Triangles, NeckPoint[] Colors, NeckPoint[] Shine) part,
            (int Index, string Path, byte[] Data) texture, NeckPoint[] points, Vector3 average, bool isColor)
        {
            if (ChangeTexture(texture.Data, part.Triangles, points, average, match, isColor) is not { } content)
                return false;

            var hash = newFiles.Add(content, look.Files.GetValueOrDefault(texture.Path));
            var path = $"{OwnFolder}{hash[..16]}/{Path.GetFileName(texture.Path)}";
            files[path] = hash;
            if (texture.Path.StartsWith(OwnFolder, StringComparison.OrdinalIgnoreCase))
                replaced.Add(texture.Path);
            part.Skin.Material.Textures[texture.Index].Path = path;
            part.Skin.Material.Textures[texture.Index].DX11 = false;
            return true;
        }
    }

    private static (Vector3 Average, bool IsVisible) GetAverage(NeckPoint[] points, float smallest)
        => points.Length == 0 ? default
            : (points.Aggregate(Vector3.Zero, (sum, point) => sum + point.Change) / points.Length,
                points.Average(point => point.Change.Length()) >= smallest);

    private static Dictionary<uint, float[]> ReadPores(MtrlFile material)
        => material.ShaderPackage.Constants.Where(constant => PoreIds.Contains(constant.Id))
            .ToDictionary(constant => constant.Id, constant => material.GetConstantValue<float>(constant).ToArray());

    /// <returns> Whether something is different now. </returns>
    private static bool WritePores(MtrlFile material, IReadOnlyDictionary<uint, float[]> pores)
    {
        var hasChanged = false;
        foreach (var constant in material.ShaderPackage.Constants)
        {
            if (!pores.TryGetValue(constant.Id, out var wanted))
                continue;

            var values = material.GetConstantValue<float>(constant);
            if (values.Length != wanted.Length || values.SequenceEqual(wanted))
                continue;

            wanted.CopyTo(values);
            hasChanged = true;
        }

        return hasChanged;
    }

    private static string Describe(Vector3? color, Vector3? shine)
    {
        var parts = new List<string>();
        if (color is { } change)
        {
            var brightness = MathF.Exp(-GetLight(change));
            var percent = MathF.Round(MathF.Abs(brightness - 1f) * 100f);
            parts.Add(percent < 1f ? "had another tone" : string.Create(CultureInfo.InvariantCulture, $"was {percent:0}% {(brightness < 1f ? "darker" : "lighter")}"));
        }

        // Rough skin is dull.
        if (shine is { } gloss)
            parts.Add(gloss.Y > SmallestShineChange ? "shone more" : gloss.Y < -SmallestShineChange ? "shone less" : "had another shine");
        return parts.Count == 0 ? "The body had other pores than the face. Now they match."
            : $"The body {string.Join(" and ", parts)} than the face at the neck. Now they match.";
    }

    /// <summary> Most of them are there twice, with and without clothes. </summary>
    private static Triangle[] GetTriangles(IEnumerable<ViewerMesh> meshes)
        => meshes.SelectMany(mesh => GetTriangles(mesh, 0))
            .DistinctBy(triangle => (triangle.A.Position, triangle.B.Position, triangle.C.Position, triangle.A.Uv, triangle.B.Uv, triangle.C.Uv)).ToArray();

    private static Vector3 GetNormal(in Triangle triangle)
        => triangle.A.Normal + triangle.B.Normal + triangle.C.Normal is var sum && sum.LengthSquared() > 1e-12f ? Vector3.Normalize(sum) : Vector3.UnitY;

    private static float GetLight(Vector3 color)
        => Vector3.Dot(color, new Vector3(0.2126f, 0.7152f, 0.0722f));

    /// <summary> The colors next to a seam. Only from inside of the triangles, since there can be any color next to the pieces of a texture. </summary>
    /// <param name="seam"> The lines of the edge where the skin ends. </param>
    private static IEnumerable<ColorSample> ReadSamples(SnapshotModelReader reader, ViewerMaterial material, IEnumerable<Triangle> triangles,
        IReadOnlySet<(Vector3, Vector3)> seam)
    {
        SkinColors? colors = null;
        foreach (var triangle in triangles)
            foreach (var (a, b, c) in new[] { (triangle.A, triangle.B, triangle.C), (triangle.B, triangle.C, triangle.A), (triangle.C, triangle.A, triangle.B) })
            {
                if (!seam.Contains(NeckJoiner.GetLine(a.Position, b.Position)))
                    continue;

                colors ??= new SkinColors(reader, material);
                var length = Vector3.Distance(a.Position, b.Position);
                var height = Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length() / Math.Max(length, 1e-6f);
                var count = Math.Max(1, (int)(length / SampleDistance));
                for (var i = 0; i < count; ++i)
                    foreach (var depth in SampleDepths)
                    {
                        // The part of the way to the third corner.
                        var up = Math.Min(depth / Math.Max(height, 1e-6f), 1f / 3f);
                        var along = (i + 0.5f) / count;
                        var weights = new Vector3((1f - along) * (1f - up), along * (1f - up), up);
                        var uv = a.Uv * weights.X + b.Uv * weights.Y + c.Uv * weights.Z;
                        yield return new ColorSample(a.Position * weights.X + b.Position * weights.Y + c.Position * weights.Z, GetNormal(triangle),
                            colors.Sample(uv), colors.SampleShine(uv));
                    }
            }
    }

    private static Vector3 GetLogarithm(Vector3 color)
        => new(MathF.Log(Math.Max(color.X, 0.002f)), MathF.Log(Math.Max(color.Y, 0.002f)), MathF.Log(Math.Max(color.Z, 0.002f)));

    /// <summary> Finds how the skin of the body has to change at each place of the neck. </summary>
    /// <param name="get"> What to compare. Samples without it do not count. </param>
    /// <param name="largestOutlier"> How far a place can be from the usual change. </param>
    private static NeckPoint[] Compare(ColorSample[] body, ColorSample[] face, Func<ColorSample, Vector3?> get, float largestOutlier)
    {
        var points = body.Select(sample => (sample.Position, First: Average(body, sample), Second: Average(face, sample)))
            .Where(item => item is { First: not null, Second: not null })
            .Select(item => new NeckPoint(item.Position, item.Second!.Value - item.First!.Value)).ToArray();
        if (points.Length == 0)
            return points;

        var middle = new Vector3(GetMedian(point => point.X), GetMedian(point => point.Y), GetMedian(point => point.Z));
        var (lowest, highest) = (middle - new Vector3(largestOutlier), middle + new Vector3(largestOutlier));
        var limit = new Vector3(LargestChange);
        return points.Select(point => point with { Change = Vector3.Clamp(Vector3.Clamp(point.Change, lowest, highest), -limit, limit) }).ToArray();

        float GetMedian(Func<Vector3, float> part)
            => points.Select(point => part(point.Change)).Order().ElementAt(points.Length / 2);

        Vector3? Average(ColorSample[] samples, in ColorSample place)
        {
            var (sum, total) = (Vector3.Zero, 0f);
            foreach (var sample in samples)
            {
                var distance = Vector3.DistanceSquared(sample.Position, place.Position);
                if (distance > NeckSpread * NeckSpread * 4f || Vector3.Dot(sample.Normal, place.Normal) < 0f || get(sample) is not { } value)
                    continue;

                var weight = MathF.Exp(-distance / (NeckSpread * NeckSpread));
                sum += value * weight;
                total += weight;
            }

            return total > 0f ? sum / total : null;
        }
    }

    /// <summary> How each point of the skin has to change. Nothing for the points that stay. </summary>
    private static Vector3 GetChange(Vector3 position, NeckPoint[] points, Vector3 average, NeckMatch match)
    {
        var nearest = float.MaxValue;
        foreach (var point in points)
            nearest = Math.Min(nearest, Vector3.DistanceSquared(point.Position, position));
        nearest = MathF.Sqrt(nearest);
        var rest = match.IsWholeBody ? average : Vector3.Zero;
        // The seam itself has all of it.
        var part = 1f - Math.Clamp((nearest - NeckReach) / match.Fade, 0f, 1f);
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

    /// <param name="isColor"> Whether the changes are logarithms of light. Otherwise, they are added. </param>
    /// <returns> The texture, or null if none of it changed. </returns>
    private static byte[]? ChangeTexture(byte[] texture, Triangle[] triangles, NeckPoint[] points, Vector3 average, NeckMatch match, bool isColor)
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

                        var change = new Vector3(sum.X, sum.Y, sum.Z) / sum.W;
                        if (!isRead)
                            colors.ReadBlock(level, column, band * BandRows + row, pixels);
                        isRead = true;
                        var pixel = pixels[i];
                        var value = new Vector3(pixel.r, pixel.g, pixel.b) / 255f;
                        // The shader squares the colors, so half of the logarithm is right.
                        value = isColor ? value * new Vector3(MathF.Exp(change.X / 2f), MathF.Exp(change.Y / 2f), MathF.Exp(change.Z / 2f)) : value + change;
                        var next = new ColorRgba32(ToByte(value.X), ToByte(value.Y), ToByte(value.Z), pixel.a);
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
