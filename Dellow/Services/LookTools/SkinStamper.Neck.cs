using System.Threading;
using BCnEncoder.Shared;
using Dellow.Services.ModelViewer;
using Dellow.Services.SnapshotManager;
using Penumbra.GameData.Files;
using static Dellow.Services.LookTools.TextureEditor;

namespace Dellow.Services.LookTools;

/// <param name="Fade"> How far below the neck the body has its own color again, in meters. </param>
/// <param name="IsWholeBody"> Whether the rest of the body gets the usual color of the face, too. </param>
public sealed record NeckMatch(float Fade, bool IsWholeBody)
{
    public const float SmallestFade = 0.03f;
    public const float LargestFade = 0.3f;
    public static readonly NeckMatch Usual = new(0.12f, true);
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
    // The bumps are compared right at the seam, because the neck is round and has another direction a bit further away.
    private static readonly float[] BumpDepths = [0.001f];
    // The same for the direction of the skin, which has a length of one.
    private const float LargestBumpOutlier = 0.25f;
    private const float SmallestBumpChange = 0.025f;
    // Bumps are not the same all around, and no pores are larger than this.
    private const float BumpSpread = 0.007f;
    // The neck has large triangles, so the ones this close to the seam are split up to follow the bumps.
    private const float SplitReach = 0.015f;
    private const float LargestLine = 0.004f;
    private const int MostSplits = 3;
    // Muscles that hardly show would need changes that are much too large.
    private const float SmallestBump = 0.3f;
    // The pattern of the pores and how strong it is.
    private static readonly uint[] PoreIds = [0x4255F2F4, 0x12C6AC9F];
    // How often the pattern repeats on the texture, to the side and up.
    private const uint PoreRepeatId = 0x2E60B071;
    // Pores of another size reflect the light differently, which looks like a line. Nobody sees less than this.
    private const float SmallestPoreChange = 1.04f;
    private const float LargestPoreChange = 6f;
    // The usual skin is read in steps this large on the way down from the neck, in meters. Further away, it is the same everywhere.
    private const float ToneStep = 0.04f;
    private const int ToneSteps = 10;
    // Skin mods paint soft shadows. Where less than this much of the skin is free of tattoos, the rest of the body decides.
    private const float SmallestBareShare = 0.3f;
    private const int MostTonePlaces = 20000;
    // Everything further away from the usual skin is a tattoo, makeup or hair.
    private const float LargestBareChange = 0.5f;
    // Where the face is read if its neck is painted, in meters.
    private const float LargestNeckHeight = 0.12f;
    // Paint can be black, so it needs more than skin does.
    private const float LargestPaintChange = 7f;
    // A painted neck goes on as long as at least this much of the skin has paint, and ends softly. In meters.
    private const float SmallestPaintedShare = 0.6f;
    private const float PaintStep = 0.02f;
    private const float LargestPaintedNeck = 0.24f;
    private const float PaintFade = 0.05f;
    // Slow changes like this are there on the best skins, too, and hide nothing.
    private const float ToneTolerance = 0.04f;
    private const int BandRows = 32;
    // Wide enough for the smaller versions of a texture, which mix points from outside of a piece.
    private const float NeckMargin = 2f;

    /// <param name="Shine"> How much it shines, how rough it is and how much light goes through, or null if that could not be read. </param>
    /// <param name="Direction"> Where the skin points with its bumps, or null if that could not be read. </param>
    private readonly record struct ColorSample(Vector3 Position, Vector3 Normal, Vector3 Color, Vector3? Shine, Vector3? Direction);

    private enum NeckChange
    {
        /// <summary> Logarithms of light. </summary>
        Color,
        Shine,
        /// <summary> Directions in the space of the character. </summary>
        Bumps,
        /// <summary> Logarithms of the light that the paint is replaced with. </summary>
        Paint
    }

    /// <param name="Change"> For colors, the logarithm of what the light has to be multiplied with. Otherwise, what has to be added. </param>
    private readonly record struct NeckPoint(Vector3 Position, Vector3 Change);

    /// <summary> A place anywhere on the skin. </summary>
    /// <param name="Distance"> How far away the seam is, in meters. </param>
    /// <param name="Color"> The logarithm of the light. </param>
    /// <param name="Area"> How much of the skin looks like this. </param>
    private readonly record struct TonePlace(float Distance, Vector3 Color, Vector3? Shine, float Area);

    /// <summary> How the skin away from the seam has to change, so that all of it fits to the face. </summary>
    /// <param name="Steps"> The changes on the way down from the neck. Everything below has the last one. </param>
    private sealed record ToneChange(Vector3[] Steps)
    {
        public static readonly ToneChange None = new([Vector3.Zero]);

        public bool IsVisible
            => Steps.Any(step => step != Vector3.Zero);

        public Vector3 Get(float distance)
        {
            var step = Math.Min(distance / ToneStep, Steps.Length - 1);
            var first = (int)step;
            return Vector3.Lerp(Steps[first], Steps[Math.Min(first + 1, Steps.Length - 1)], step - first);
        }
    }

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
            Bumps = FindTexture(reader, Material, ShpkFile.NormalSamplerId);
            _details = Bumps is { } bumps ? OpenNumbers(bumps.Data) : null;
            Mask = FindTexture(reader, Material, ShpkFile.MaskSamplerId);
            _shine = Mask is { } mask ? Open(mask.Data, 0) : null;
        }

        public MtrlFile Material { get; }
        public (int Index, string Path, byte[] Data) Diffuse { get; }
        public (int Index, string Path, byte[] Data)? Mask { get; }
        public (int Index, string Path, byte[] Data)? Bumps { get; }

        /// <summary> The average of the points next to a place. </summary>
        public Vector3 Sample(Vector2 uv)
        {
            var influence = _details == null ? 1f : Read(_details, uv, false).Z;
            return Read(_colors, uv, true) * Vector3.Lerp(Vector3.One, _look.Colors.Skin, influence) * _look.Tint;
        }

        /// <summary> The number for the texture that leads to a light. </summary>
        public Vector3 GetPixel(Vector3 light, Vector2 uv)
        {
            var influence = _details == null ? 1f : Read(_details, uv, false).Z;
            return Vector3.SquareRoot(light / Vector3.Max(Vector3.Lerp(Vector3.One, _look.Colors.Skin, influence) * _look.Tint, new Vector3(0.001f)));
        }

        public Vector3? SampleShine(Vector2 uv)
            => _shine == null ? null : Read(_shine, uv, false);

        /// <summary> The direction of the skin, the way the shader gets it from the model and the texture. </summary>
        public Vector3? SampleDirection(in Triangle triangle, Vector3 weights, Vector2 uv)
        {
            if (_details == null)
                return null;

            var normal = triangle.A.Normal * weights.X + triangle.B.Normal * weights.Y + triangle.C.Normal * weights.Z;
            var upward = triangle.A.Upward * weights.X + triangle.B.Upward * weights.Y + triangle.C.Upward * weights.Z;
            if (GetAxes(normal, upward) is not var (rightward, up))
                return null;

            var shown = triangle.A.Color.X * weights.X + triangle.B.Color.X * weights.Y + triangle.C.Color.X * weights.Z;
            var pixel = Read(_details, uv, false);
            var slope = new Vector2(pixel.X * 2f - 1f, pixel.Y * 2f - 1f) * GetBump(_look, shown);
            var depth = MathF.Sqrt(Math.Clamp(1f - slope.LengthSquared(), 0f, 1f));
            return Vector3.Normalize(rightward * slope.X + up * slope.Y + Vector3.Normalize(normal) * Math.Max(depth, 0.05f));
        }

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

    /// <summary> How strong the bumps are at a point of the model. </summary>
    private static float GetBump(ViewerMaterial look, float shown)
        => 1f + (look.NormalScale - 1f) * shown;

    /// <summary> The directions of the texture on the model, or null if the model does not have them. </summary>
    private static (Vector3 Rightward, Vector3 Upward)? GetAxes(Vector3 normal, Vector4 upward)
    {
        var up = new Vector3(upward.X, upward.Y, upward.Z);
        var right = Vector3.Cross(up, normal) * (upward.W < 0f ? -1f : 1f);
        return up.LengthSquared() < 0.01f || right.LengthSquared() < 0.01f ? null : (Vector3.Normalize(right), Vector3.Normalize(up));
    }

    /// <param name="bodies"> The character as it is, and after that without clothes. </param>
    /// <returns> The changed look, or the same one if there is nothing to change, and a note for the user. </returns>
    public static (SnapshotMixer.Look Look, string Note) MatchNeck(SnapshotModelReader reader, IReadOnlyList<ViewerModel> bodies, NeckMatch match,
        NewFiles newFiles)
    {
        var look = reader.Files.Look;
        var meshes = bodies.SelectMany(body => body.Meshes).Where(mesh => mesh.TakesSkinPictures && !NeckRing.IsRing(mesh)).ToArray();
        if (meshes.Any(mesh => mesh.Material.Surface == ViewerSurface.Fur))
            return (look, "Fur has its own colors, so this does not work for Hrothgar.");

        var skins = meshes.ToLookup(mesh => mesh.Material.Surface == ViewerSurface.Face);
        var body = skins[false].GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.First().Material, Triangles: GetTriangles(group))).ToArray();
        var face = skins[true].GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.First().Material, Triangles: GetTriangles(group))).ToArray();
        if (face.Length == 0)
            return (look, "The skin of the face could not be read.");

        var seams = NeckJoiner.FindSeams(bodies);
        var faceSkins = face.Select(item => (item.Material, Samples: ReadSamples(reader, item.Material, item.Triangles, seams.Face, SampleDepths).ToArray())).ToArray();
        var faceSamples = faceSkins.SelectMany(item => item.Samples).ToArray();
        var faceBumps = face.SelectMany(item => ReadSamples(reader, item.Material, item.Triangles, seams.Face, BumpDepths)).ToArray();
        var bodySamples = new List<ColorSample>();
        var parts = new List<NeckPart>();
        foreach (var (material, triangles) in body)
        {
            var samples = ReadSamples(reader, material, triangles, seams.Body, SampleDepths).ToArray();
            var isSeam = faceSamples.Length >= SmallestSampleCount && samples.Length >= SmallestSampleCount;
            if (isSeam)
                bodySamples.AddRange(samples);
            if (isSeam || match.IsWholeBody)
                parts.Add(new NeckPart(new SkinColors(reader, material), material, triangles,
                    isSeam ? Compare(samples, faceSamples, sample => GetLogarithm(sample.Color), LargestOutlier, NeckSpread) : [],
                    isSeam ? Compare(samples, faceSamples, sample => sample.Shine, LargestShineOutlier, NeckSpread) : [],
                    isSeam ? Compare(ReadSamples(reader, material, triangles, seams.Body, BumpDepths).ToArray(), faceBumps, sample => sample.Direction,
                        LargestBumpOutlier, BumpSpread) : []));
        }

        if (parts.All(part => part.Colors.Length == 0))
            return (look, "The skin of the body does not reach the face, so there is nothing to match.");

        var faceTones = ReadTones(face.Select(item => (new SkinColors(reader, item.Material), item.Triangles)), faceSamples);
        var bodyTones = ReadTones(parts.Select(part => (part.Skin, part.Triangles)), bodySamples);
        var faceTone = GetMedian(faceTones.Select(place => (place.Color, place.Area)));
        var bodyTone = GetMedian(bodyTones.Select(place => (place.Color, place.Area)));
        // Some skins have a black neck or a tattoo there, which says nothing about the color of the skin.
        var faceNeck = GetMedian(faceSamples.Select(sample => (GetLogarithm(sample.Color), 1f)));
        var bodyNeck = GetMedian(bodySamples.Select(sample => (GetLogarithm(sample.Color), 1f)));
        var (isFacePainted, isBodyPainted) = (!IsBare(faceNeck, faceTone), !IsBare(bodyNeck, bodyTone));
        var wantedColor = isFacePainted
            ? GetMedian(faceTones.Where(place => place.Distance < LargestNeckHeight && IsBare(place.Color, faceTone)).Select(place => (place.Color, place.Area)))
            : faceNeck;
        var tone = match.IsWholeBody ? GetTone(bodyTones, bodyTone, place => place.Color, wantedColor) : ToneChange.None;
        var glossTone = match.IsWholeBody && faceSamples.Any(sample => sample.Shine != null)
            ? GetTone(bodyTones, bodyTone, place => place.Shine, GetMedian(faceSamples.Where(sample => sample.Shine != null).Select(sample => (sample.Shine!.Value, 1f))))
            : ToneChange.None;
        // Paint cannot become skin by another color, so it is painted over. Paint of the face goes on and fades out below the seam.
        var paintedLength = isBodyPainted && !isFacePainted ? GetPaintedLength(bodyTones, bodyTone) : 0f;
        if (isFacePainted != isBodyPainted)
            parts = parts.ConvertAll(part => part.Colors.Length == 0 ? part : part with
            {
                Colors = isBodyPainted ? Array.ConvertAll(part.Colors, point => point with { Change = tone.Get(0f) })
                    : Compare(ReadSamples(reader, part.Look, part.Triangles, seams.Body, SampleDepths).ToArray(), faceSamples,
                        sample => GetLogarithm(sample.Color), LargestOutlier, NeckSpread, LargestPaintChange),
                Paint = !isBodyPainted ? [] : Compare(ReadSamples(reader, part.Look, part.Triangles, seams.Body, SampleDepths)
                        .Select(sample => sample with { Color = Vector3.One }).ToArray(), faceSamples,
                    sample => GetLogarithm(sample.Color), LargestOutlier, NeckSpread, LargestPaintChange)
            });

        var colors = parts.SelectMany(part => part.Colors).ToArray();
        var shine = parts.SelectMany(part => part.Shine).ToArray();
        var (color, hasColor) = GetAverage(colors, SmallestChange);
        var (gloss, hasShine) = GetAverage(shine, SmallestShineChange);
        var hasTone = tone.IsVisible || glossTone.IsVisible;
        var (_, hasBumps) = GetAverage(parts.SelectMany(part => part.Bumps).ToArray(), SmallestBumpChange);
        // The one with the most of the seam.
        var faceSkin = faceSkins.MaxBy(item => item.Samples.Length).Material;
        var faceMaterial = new MtrlFile(reader.Files.Read(faceSkin.Path)!);
        var pores = ReadPores(faceMaterial);
        var poreSize = GetPoreSize(faceMaterial, face.First(item => item.Material == faceSkin).Triangles, seams.Face);
        var files = new Dictionary<string, string>(look.Files, StringComparer.OrdinalIgnoreCase);
        var swaps = new Dictionary<string, string>(look.Swaps, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasPores = false;
        foreach (var part in parts)
        {
            // Skin that is not next to the face is only a part of the whole body.
            var hasChanged = (hasColor || tone.IsVisible || paintedLength > 0f) && Change(part, part.Skin.Diffuse, part.Colors.Length > 0 ? part.Colors : colors, tone, NeckChange.Color);
            if ((hasShine || glossTone.IsVisible) && part.Skin.Mask is { } mask)
                hasChanged |= Change(part, mask, part.Shine.Length > 0 ? part.Shine : shine, glossTone, NeckChange.Shine);
            // Away from the neck, the body keeps its own ones.
            if (hasBumps && part.Bumps.Length > 0 && part.Skin.Bumps is { } bumps)
                hasChanged |= Change(part, bumps, part.Bumps, ToneChange.None, NeckChange.Bumps);
            if (WritePores(part.Skin.Material, pores) | WritePoreSize(part.Skin.Material, GetPoreSize(part.Skin.Material, part.Triangles, seams.Body), poreSize))
                hasChanged = hasPores = true;
            if (!hasChanged)
                continue;

            files[part.Look.Path] = newFiles.Add(part.Skin.Material.Write(), look.Files.GetValueOrDefault(part.Look.Path));
            swaps.Remove(part.Look.Path);
        }

        if (!hasColor && !hasShine && !hasBumps && !hasPores && !hasTone)
            return (look, "The body already has the color and the shine of the face.");

        RemoveUnused(reader, newFiles, files, replaced);
        return (look with { Files = files, Swaps = swaps, NewFiles = newFiles }, Describe(hasColor && !isFacePainted && !isBodyPainted ? color : null, hasShine ? gloss : null, hasBumps, tone.Steps[^1], hasTone)
            + (isFacePainted == isBodyPainted ? string.Empty
                : isFacePainted ? " The paint on the neck of the face goes on and fades out on the body."
                    : " The neck of the body was painted, but the one of the face is not, so it has skin now."));

        bool Change(NeckPart part, (int Index, string Path, byte[] Data) texture, NeckPoint[] points, ToneChange tone, NeckChange kind)
        {
            var content = ChangeTexture(texture.Data, part, points, tone, match, kind);
            if (kind == NeckChange.Color && part.Paint.Length > 0 && paintedLength > 0f)
                content = ChangeTexture(content ?? texture.Data, part, part.Paint, new ToneChange([wantedColor]), match, NeckChange.Paint, paintedLength) ?? content;
            if (content == null)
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

    private sealed record NeckPart(SkinColors Skin, ViewerMaterial Look, Triangle[] Triangles, NeckPoint[] Colors, NeckPoint[] Shine, NeckPoint[] Bumps)
    {
        /// <summary> The light of the face next to the paint of the body. </summary>
        public NeckPoint[] Paint { get; init; } = [];
    }

    private static (Vector3 Average, bool IsVisible) GetAverage(NeckPoint[] points, float smallest)
        => points.Length == 0 ? default
            : (points.Aggregate(Vector3.Zero, (sum, point) => sum + point.Change) / points.Length,
                points.Average(point => point.Change.Length()) >= smallest);

    /// <summary> The colors of all of the skin, and how far each of them is from the seam. </summary>
    private static TonePlace[] ReadTones(IEnumerable<(SkinColors Skin, Triangle[] Triangles)> skins, IReadOnlyCollection<ColorSample> seam)
    {
        var all = skins.ToArray();
        var ends = seam.Select(sample => sample.Position).Distinct().ToArray();
        var step = all.Sum(item => item.Triangles.Length) / MostTonePlaces + 1;
        return all.SelectMany(item => item.Triangles.Where((_, index) => index % step == 0).AsParallel().AsOrdered().Select(triangle =>
        {
            var (a, b, c, _) = triangle;
            var (position, uv) = ((a.Position + b.Position + c.Position) / 3f, (a.Uv + b.Uv + c.Uv) / 3f);
            return new TonePlace(ends.Length == 0 ? float.MaxValue : MathF.Sqrt(ends.Min(end => Vector3.DistanceSquared(end, position))),
                GetLogarithm(item.Skin.Sample(uv)), item.Skin.SampleShine(uv),
                Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length());
        })).Where(place => float.IsFinite(place.Area) && float.IsFinite(place.Distance)).ToArray();
    }

    /// <returns> How far down the paint of the neck goes, in meters. </returns>
    private static float GetPaintedLength(TonePlace[] places, Vector3 usual)
    {
        for (var end = 0f; end < LargestPaintedNeck; end += PaintStep)
        {
            var near = places.Where(place => place.Distance >= end && place.Distance < end + PaintStep).ToArray();
            if (near.Where(place => !IsBare(place.Color, usual)).Sum(place => place.Area) < near.Sum(place => place.Area) * SmallestPaintedShare)
                return Math.Max(end, PaintStep);
        }

        return LargestPaintedNeck;
    }

    private static bool IsBare(Vector3 color, Vector3 usual)
        => MathF.Abs(GetLight(color - usual)) < LargestBareChange;

    /// <summary> The one in the middle for each channel, so that tattoos and makeup do not matter. </summary>
    private static Vector3 GetMedian(IEnumerable<(Vector3 Value, float Weight)> values)
    {
        var all = values.ToArray();
        return new Vector3(GetOne(value => value.X), GetOne(value => value.Y), GetOne(value => value.Z));

        float GetOne(Func<Vector3, float> part)
        {
            var sorted = all.Select(item => (Value: part(item.Value), item.Weight)).OrderBy(item => item.Value).ToArray();
            var rest = sorted.Sum(item => item.Weight) / 2f;
            foreach (var (value, weight) in sorted)
                if ((rest -= weight) <= 0f)
                    return value;
            return sorted.Length > 0 ? sorted[^1].Value : 0f;
        }
    }

    /// <summary> Finds how all of the body has to change to look like the skin of the face. </summary>
    /// <param name="usual"> The usual color of the body. </param>
    /// <param name="get"> What to compare. </param>
    /// <param name="wanted"> What the skin of the face has. </param>
    private static ToneChange GetTone(TonePlace[] places, Vector3 usual, Func<TonePlace, Vector3?> get, Vector3 wanted)
    {
        var bare = places.Where(place => IsBare(place.Color, usual) && get(place) != null).ToArray();
        if (bare.Length == 0)
            return ToneChange.None;

        var steps = new Vector3[ToneSteps + 1];
        for (var i = 0; i <= ToneSteps; ++i)
        {
            var (from, to) = ((i - 1) * ToneStep, (i + 1) * ToneStep);
            var near = i == ToneSteps ? [] : bare.Where(place => place.Distance >= from && place.Distance <= to).ToArray();
            var all = places.Where(place => place.Distance >= from && place.Distance <= to).Sum(place => place.Area);
            var found = near.Length >= SmallestSampleCount && near.Sum(place => place.Area) >= all * SmallestBareShare ? near : bare;
            var change = wanted - GetMedian(found.Select(place => (get(place)!.Value, place.Area)));
            var length = change.Length();
            var part = length - ToneTolerance >= SmallestChange ? (length - ToneTolerance) / length : 0f;
            steps[i] = Vector3.Clamp(change * part, new Vector3(-LargestChange), new Vector3(LargestChange));
        }

        return new ToneChange(steps);
    }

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

    /// <returns> In meters, how large the pattern of the pores is next to a seam, or null if there is none. </returns>
    private static float? GetPoreSize(MtrlFile material, Triangle[] triangles, IReadOnlySet<(Vector3, Vector3)> seam)
    {
        var repeats = material.ShaderPackage.Constants.Where(constant => constant.Id == PoreRepeatId)
            .Select(constant => material.GetConstantValue<float>(constant).ToArray()).FirstOrDefault(values => values is [> 0f, > 0f]);
        if (repeats == null)
            return null;

        var near = triangles.Where(triangle => IsAt(triangle.A, triangle.B) || IsAt(triangle.B, triangle.C) || IsAt(triangle.C, triangle.A)).ToArray();
        // Some parts are stretched a lot, mostly on faces with a changed shape, so the usual size counts.
        var sizes = new List<(Vector3 Size, float Area)>();
        // Skin that is not next to the face is measured as a whole.
        foreach (var (a, b, c, _) in near.Length > 0 ? near : triangles)
        {
            var area = Vector3.Cross(b.Position - a.Position, c.Position - a.Position).Length();
            var (first, second) = (b.Uv - a.Uv, c.Uv - a.Uv);
            var size = MathF.Sqrt(area / (MathF.Abs(first.X * second.Y - first.Y * second.X) * repeats[0] * repeats[1]));
            if (float.IsFinite(size) && size > 0f)
                sizes.Add((new Vector3(size), area));
        }

        return sizes.Count > 0 ? GetMedian(sizes).X : null;

        bool IsAt(in ViewerVertex first, in ViewerVertex second)
            => seam.Contains(NeckJoiner.GetLine(first.Position, second.Position));
    }

    /// <returns> Whether something is different now. </returns>
    private static bool WritePoreSize(MtrlFile material, float? size, float? wanted)
    {
        var change = size / wanted ?? 1f;
        if (Math.Max(change, 1f / change) is < SmallestPoreChange or > LargestPoreChange)
            return false;

        foreach (var constant in material.ShaderPackage.Constants.Where(constant => constant.Id == PoreRepeatId))
            foreach (ref var repeat in material.GetConstantValue<float>(constant))
                repeat *= change;
        return true;
    }

    /// <param name="tone"> How the color of the body away from the neck changes. </param>
    private static string Describe(Vector3? color, Vector3? shine, bool hasBumps, Vector3 tone, bool hasTone)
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
        var note = parts.Count > 0 ? $"The body {string.Join(" and ", parts)} than the face at the neck. Now they match."
            : hasBumps || hasTone ? string.Empty : "The body had other pores than the face. Now they match.";
        if (hasTone)
            note += MathF.Round(MathF.Abs(MathF.Exp(-GetLight(tone)) - 1f) * 100f) is >= 1f and var rest
                ? string.Create(CultureInfo.InvariantCulture, $" The {(note.Length > 0 ? "rest" : "skin")} of the body was {rest:0}% {(GetLight(tone) > 0f ? "darker" : "lighter")} and has the color of the face now.")
                : " All of the body has the tone and the shine of the face now.";
        if (hasBumps)
            note += " The light also made a line at the neck, which is gone now.";
        return note.TrimStart();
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
        IReadOnlySet<(Vector3, Vector3)> seam, float[] depths)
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
                    foreach (var depth in depths)
                    {
                        // The part of the way to the third corner.
                        var up = Math.Min(depth / Math.Max(height, 1e-6f), 1f / 3f);
                        var along = (i + 0.5f) / count;
                        var weights = new Vector3((1f - along) * (1f - up), along * (1f - up), up);
                        var uv = a.Uv * weights.X + b.Uv * weights.Y + c.Uv * weights.Z;
                        yield return new ColorSample(a.Position * weights.X + b.Position * weights.Y + c.Position * weights.Z, GetNormal(triangle),
                            colors.Sample(uv), colors.SampleShine(uv),
                            colors.SampleDirection(new Triangle(a, b, c, 0), weights, uv));
                    }
            }
    }

    /// <summary> A place on the texture next to the seam that looks like most of the skin there. </summary>
    /// <param name="meshes"> With the same material. </param>
    public static Vector2? FindUsualPlace(SnapshotModelReader reader, IEnumerable<ViewerMesh> meshes, IReadOnlySet<(Vector3, Vector3)> seam)
    {
        SkinColors? colors = null;
        var found = new List<(Vector2 Uv, Vector3 Color)>();
        foreach (var mesh in meshes)
            foreach (var triangle in GetTriangles(mesh, 0))
                foreach (var (a, b, c) in new[] { (triangle.A, triangle.B, triangle.C), (triangle.B, triangle.C, triangle.A), (triangle.C, triangle.A, triangle.B) })
                    if (seam.Contains(NeckJoiner.GetLine(a.Position, b.Position)))
                    {
                        colors ??= new SkinColors(reader, mesh.Material);
                        var uv = a.Uv * 0.45f + b.Uv * 0.45f + c.Uv * 0.1f;
                        found.Add((uv, colors.Sample(uv)));
                    }

        if (found.Count == 0)
            return null;

        var middle = new Vector3(found.Select(item => item.Color.X).Order().ElementAt(found.Count / 2),
            found.Select(item => item.Color.Y).Order().ElementAt(found.Count / 2), found.Select(item => item.Color.Z).Order().ElementAt(found.Count / 2));
        return found.MinBy(item => Vector3.DistanceSquared(item.Color, middle)).Uv;
    }

    private static Vector3 GetLogarithm(Vector3 color)
        => new(MathF.Log(Math.Max(color.X, 0.002f)), MathF.Log(Math.Max(color.Y, 0.002f)), MathF.Log(Math.Max(color.Z, 0.002f)));

    /// <summary> Finds how the skin of the body has to change at each place of the neck. </summary>
    /// <param name="get"> What to compare. Samples without it do not count. </param>
    /// <param name="largestOutlier"> How far a place can be from the usual change. </param>
    /// <param name="spread"> How far away points still decide together, in meters. </param>
    private static NeckPoint[] Compare(ColorSample[] body, ColorSample[] face, Func<ColorSample, Vector3?> get, float largestOutlier,
        float spread, float largestChange = LargestChange)
    {
        var points = body.Select(sample => (sample.Position, First: Average(body, sample), Second: Average(face, sample)))
            .Where(item => item is { First: not null, Second: not null })
            .Select(item => new NeckPoint(item.Position, item.Second!.Value - item.First!.Value)).ToArray();
        if (points.Length == 0)
            return points;

        var middle = new Vector3(GetMedian(point => point.X), GetMedian(point => point.Y), GetMedian(point => point.Z));
        var (lowest, highest) = (middle - new Vector3(largestOutlier), middle + new Vector3(largestOutlier));
        var limit = new Vector3(largestChange);
        return points.Select(point => point with { Change = Vector3.Clamp(Vector3.Clamp(point.Change, lowest, highest), -limit, limit) }).ToArray();

        float GetMedian(Func<Vector3, float> part)
            => points.Select(point => part(point.Change)).Order().ElementAt(points.Length / 2);

        Vector3? Average(ColorSample[] samples, in ColorSample place)
        {
            var (sum, total) = (Vector3.Zero, 0f);
            foreach (var sample in samples)
            {
                var distance = Vector3.DistanceSquared(sample.Position, place.Position);
                if (distance > spread * spread * 4f || Vector3.Dot(sample.Normal, place.Normal) < 0f || get(sample) is not { } value)
                    continue;

                var weight = MathF.Exp(-distance / (spread * spread));
                sum += value * weight;
                total += weight;
            }

            return total > 0f ? sum / total : null;
        }
    }

    /// <summary> Cuts a triangle into smaller ones if it is next to the seam. </summary>
    private static IEnumerable<Triangle> Split(Triangle triangle, NeckPoint[] points, int count = 0)
    {
        var (a, b, c) = (triangle.A, triangle.B, triangle.C);
        var length = MathF.Sqrt(Math.Max(Vector3.DistanceSquared(a.Position, b.Position),
            Math.Max(Vector3.DistanceSquared(b.Position, c.Position), Vector3.DistanceSquared(c.Position, a.Position))));
        var middle = (a.Position + b.Position + c.Position) / 3f;
        var reach = SplitReach + length;
        if (count >= MostSplits || length <= LargestLine || !points.Any(point => Vector3.DistanceSquared(point.Position, middle) < reach * reach))
            return [triangle];

        var (ab, bc, ca) = (GetMiddle(a, b), GetMiddle(b, c), GetMiddle(c, a));
        return new[] { new Triangle(a, ab, ca, triangle.Shape), new Triangle(ab, b, bc, triangle.Shape), new Triangle(ca, bc, c, triangle.Shape),
            new Triangle(ab, bc, ca, triangle.Shape) }.SelectMany(part => Split(part, points, count + 1));
    }

    private static ViewerVertex GetMiddle(in ViewerVertex a, in ViewerVertex b)
        => a with
        {
            Position = (a.Position + b.Position) / 2f, Normal = (a.Normal + b.Normal) / 2f, Uv = (a.Uv + b.Uv) / 2f, Color = (a.Color + b.Color) / 2f,
            // The last number is only which way the texture goes.
            Upward = new Vector4((a.Upward.X + b.Upward.X) / 2f, (a.Upward.Y + b.Upward.Y) / 2f, (a.Upward.Z + b.Upward.Z) / 2f, a.Upward.W)
        };

    /// <summary> How each point of the skin has to change. Nothing for the points that stay. </summary>
    private static Vector3 GetChange(Vector3 position, NeckPoint[] points, ToneChange tone, NeckMatch match, float smallestSpread)
    {
        var nearest = float.MaxValue;
        foreach (var point in points)
            nearest = Math.Min(nearest, Vector3.DistanceSquared(point.Position, position));
        nearest = MathF.Sqrt(nearest);
        var rest = tone.Get(nearest);
        // The seam itself has all of it.
        var part = 1f - Math.Clamp((nearest - NeckReach) / match.Fade, 0f, 1f);
        if (part <= 0f)
            return rest;

        // Further away, more of the points decide together, so there are no stripes.
        var spread = smallestSpread + nearest;
        var (sum, total) = (Vector3.Zero, 0f);
        foreach (var point in points)
        {
            var weight = MathF.Exp((nearest * nearest - Vector3.DistanceSquared(point.Position, position)) / (spread * spread));
            sum += point.Change * weight;
            total += weight;
        }

        return Vector3.Lerp(rest, sum / total, part * part * (3f - 2f * part));
    }

    /// <param name="paintedLength"> How far down paint is replaced, in meters. </param>
    /// <returns> The texture, or null if none of it changed. </returns>
    private static byte[]? ChangeTexture(byte[] texture, NeckPart part, NeckPoint[] points, ToneChange tone, NeckMatch match, NeckChange kind,
        float paintedLength = 0f)
    {
        var triangles = kind == NeckChange.Bumps ? part.Triangles.SelectMany(triangle => Split(triangle, points)).ToArray() : part.Triangles;
        var isColor = kind == NeckChange.Color;
        // The format with two channels is only for bumps.
        if ((Open(texture) ?? (kind == NeckChange.Bumps ? OpenNumbers(texture) : null)) is not { } colors)
            return kind == NeckChange.Bumps ? null : throw new InvalidDataException("The texture of the skin has a format that Dellow cannot change.");

        var places = triangles.SelectMany(triangle => new[] { triangle.A.Position, triangle.B.Position, triangle.C.Position }).Distinct().ToArray();
        var changes = places.AsParallel().Select(place => (Place: place, Change: GetChange(place, points, tone, match,
                kind == NeckChange.Bumps ? BumpSpread : NeckSpread)))
            .ToDictionary(item => item.Place, item => item.Change);
        // How much of the paint goes away at each place.
        var covers = kind == NeckChange.Paint ? changes.Keys.ToDictionary(place => place, place => 1f - Math.Clamp(
            (MathF.Sqrt(points.Min(point => Vector3.DistanceSquared(point.Position, place))) - paintedLength) / PaintFade, 0f, 1f)) : null;
        if (covers != null)
            triangles = triangles.Where(triangle => covers[triangle.A.Position] + covers[triangle.B.Position] + covers[triangle.C.Position] > 0f).ToArray();
        var changed = triangles.Select(triangle => (Triangle: triangle, A: GetOwn(triangle.A), B: GetOwn(triangle.B),
            C: GetOwn(triangle.C))).Where(item => item.A != default || item.B != default || item.C != default).ToArray();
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
                var shares = covers == null ? null : new float[sums.Length];
                foreach (var i in inBand[band].Distinct())
                {
                    var (triangle, a, b, c) = changed[i];
                    Visit(level, triangle, NeckMargin, first, height, (x, y, weights, distance) =>
                    {
                        // The margin goes on like the edge.
                        weights = Vector3.Clamp(weights, Vector3.Zero, Vector3.One);
                        weights /= weights.X + weights.Y + weights.Z;
                        var weight = distance > 0f ? 0.001f / (1f + distance * distance) : 1f;
                        var index = (y - first) * level.Width + x;
                        sums[index] += new Vector4((a * weights.X + b * weights.Y + c * weights.Z) * weight, weight);
                        if (shares != null)
                            shares[index] += (covers![triangle.A.Position] * weights.X + covers[triangle.B.Position] * weights.Y
                                + covers[triangle.C.Position] * weights.Z) * weight;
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
                        if (shares != null)
                            value = Cover(value, new Vector3(MathF.Exp(change.X), MathF.Exp(change.Y), MathF.Exp(change.Z)),
                                new Vector2((x + 0.5f) / level.Width, (first + y + 0.5f) / level.Height), shares[y * level.Width + x] / sum.W);
                        else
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

        Vector3 Cover(Vector3 value, Vector3 light, Vector2 uv, float share)
        {
            var skin = part.Skin.GetPixel(light, uv);
            // The rest of the body has the color of the face already.
            var difference = MathF.Abs(GetLight(GetLogarithm(value * value) - GetLogarithm(skin * skin)));
            var paint = Math.Clamp((difference - LargestBareChange / 2f) / (LargestBareChange / 2f), 0f, 1f);
            return Vector3.Lerp(value, skin, paint * share);
        }

        Vector3 GetOwn(in ViewerVertex vertex)
        {
            var change = changes[vertex.Position];
            if (kind != NeckChange.Bumps || change == default)
                return change;
            if (GetAxes(vertex.Normal, vertex.Upward) is not var (rightward, upward))
                return default;

            // Slopes go from minus one to one, but the numbers in the texture from zero to one.
            var strength = 0.5f / Math.Max(GetBump(part.Look, vertex.Color.X), SmallestBump);
            return new Vector3(Vector3.Dot(change, rightward), Vector3.Dot(change, upward), 0f) * strength;
        }
    }
}
