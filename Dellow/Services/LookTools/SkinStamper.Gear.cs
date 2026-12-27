using BCnEncoder.Shared;
using Dellow.Services.ModelViewer;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.MaterialStructs;
using Penumbra.GameData.Structs;
using static Dellow.Services.LookTools.TextureEditor;
using Half = System.Half;

namespace Dellow.Services.LookTools;

/// <summary>
/// The part for gear. Its colors are in a table, and one texture says which row of it each point has. Another texture, which
/// many pieces do not have, is multiplied with that. It cannot make dark fabric bright, so what is below a picture gets
/// white rows of the table that nothing else uses.
/// </summary>
internal static partial class SkinStamper
{
    // The shader only reads a texture of colors with this setting. All gear that comes with such a texture has it.
    private const uint TextureKey = 0xB616DC5A;
    private const uint UsesTexture = 0x600EF9DF;
    // The first number of a point in the index texture is one of 16 pairs of rows, and the second one mixes between both.
    private const int PairCount = ColorTable.NumRows / 2;
    private const int PairStep = byte.MaxValue / (PairCount - 1);
    // Smaller textures would only show spots of a picture.
    private const int SmallestGearTexture = 1024;
    // From the white row around a picture back to the fabric, in pixels of the index texture. The graphics card mixes
    // neighboring pixels of both textures on their own, which would show as a bright line if the change was sudden.
    private const int WhiteMargin = 1;
    private const int FadeMargin = 7;
    // At the end of the fade there is only fabric. The rest of a block gets this too, as each fabric in it makes it larger or worse.
    private const byte FabricDistance = WhiteMargin + FadeMargin;
    private const byte Away = FabricDistance + 1;
    private const float DarkestRow = 0.02f;
    private const float SmallestColor = 0.0001f;
    // A compressed number may be this far off. Halfway to the next pair, it would show another fabric.
    private const int LargestPairError = 6;
    // What a picture may lose before it is worth a note.
    private const float LargestLoss = 0.05f;
    // What nobody would see.
    private const float SmallestLoss = 0.002f;

    /// <summary> Whether the shader and the table of a material are known well enough. </summary>
    public static bool CanChangeGear(MtrlFile material)
        => material is { Table: ColorTable, ShaderPackage.Name: "character.shpk" or "characterlegacy.shpk" };

    /// <summary> The index texture, with the colors that it gives. </summary>
    private sealed class RowMap(int width, int height, ColorRgba32[] pixels, Vector3[] rows)
    {
        public int Width
            => width;

        public int Height
            => height;

        public ColorRgba32[] Pixels
            => pixels;

        public static int GetPair(ColorRgba32 pixel)
            => (pixel.r + PairStep / 2) / PairStep;

        /// <summary> The same as in the shader: the colors of the four closest pixels are mixed, not their numbers. </summary>
        public Vector3 Sample(float placeX, float placeY)
        {
            var (x, y) = (placeX * width - 0.5f, placeY * height - 0.5f);
            var (left, top) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
            return Vector3.Lerp(Vector3.Lerp(Get(left, top), Get(left + 1, top), x - left),
                Vector3.Lerp(Get(left, top + 1), Get(left + 1, top + 1), x - left), y - top);

            Vector3 Get(int column, int row)
                => GetColor(pixels[Wrap(row, height) * width + Wrap(column, width)]);
        }

        public Vector3 GetColor(ColorRgba32 pixel)
        {
            var pair = GetPair(pixel) * 2;
            return Vector3.Lerp(rows[pair + 1], rows[pair], pixel.g / 255f);
        }
    }

    private static StampedMaterial? StampGear(SnapshotModelReader reader, string path, ViewerMaterial look,
        ILookup<string, Triangle> triangles, IReadOnlyList<SkinStamp> stamps, bool[] isStamped, ref TextureSharing sharing, ref bool isTooDark)
    {
        var hits = stamps.Index().Where(stamp => stamp.Item.GearPath is { } gear && triangles[gear].Any(triangle => IsBelow(stamp.Item, triangle)))
            .Select(stamp => (stamp.Index, Surface: new Surface(stamp.Item, triangles[stamp.Item.GearPath!].ToArray()), Stamp: stamp.Item)).ToArray();
        if (hits.Length == 0)
            return null;

        var material = new MtrlFile(reader.Files.Read(path) ?? throw new FileNotFoundException("A material is missing."));
        if (!CanChangeGear(material) || look.Rows is not { Length: ColorTable.NumRows } rows
            || FindTexture(reader, material, ShpkFile.IndexSamplerId) is not { } index)
            throw new InvalidDataException("This gear has a material that Dellow cannot change.");

        var (width, height, pixels) = Enlarge(ReadPixels(index.Data)
            ?? throw new InvalidDataException("A texture of the gear has a format that Dellow cannot change."));
        var before = new RowMap(width, height, pixels, rows.Select(row => row.Diffuse).ToArray());
        var covered = Combine(new Level(0, width, height), hits, isStamped, out var isShared);
        sharing |= isShared;
        if (covered.Count == 0)
            return null;

        var distances = GetDistances(covered, width, height);
        var after = AddWhiteRows((ColorTable)material.Table!, material.DyeTable as ColorDyeTable, rows, before, distances,
            material.ShaderPackage.Name == "characterlegacy.shpk", out var newRows);
        var numbers = WriteNumbers(index.Data, before, after);
        var changes = FindChanges(before, after);

        var diffuse = FindTexture(reader, material, ShpkFile.DiffuseSamplerId);
        var colors = Open(diffuse?.Data ?? CreatePlain(4, 4, Enumerable.Repeat(new ColorRgba32(255, 255, 255, 255), 16).ToArray()), SmallestGearTexture)
                     ?? throw new InvalidDataException("The texture of the gear has a format that Dellow cannot change.");
        foreach (var level in colors.Levels)
        {
            var points = Combine(level, hits, isStamped, out _);
            isTooDark |= ChangeGearColors(colors, level, points, before, after, changes) && level == colors.Levels[0];
        }

        var indexNumber = index.Index;
        var name = Path.GetFileName(index.Path);
        var diffuseNumber = diffuse?.Index ?? -1;
        if (diffuse == null)
        {
            // The other textures lie on the gear in the same way.
            var flags = material.ShaderPackage.Samplers.First(sampler => sampler.TextureIndex == indexNumber).Flags;
            ref var sampler = ref material.GetOrAddSampler(ShpkFile.DiffuseSamplerId, string.Empty);
            sampler.Flags = flags;
            diffuseNumber = sampler.TextureIndex;
        }

        material.GetOrAddShaderKey(TextureKey, UsesTexture).Value = UsesTexture;
        return new StampedMaterial(material,
        [
            (diffuseNumber, colors.Data, diffuse?.Path ?? name.Replace("_id.tex", "_d.tex", StringComparison.OrdinalIgnoreCase)),
            (indexNumber, numbers, index.Path)
        ]) { NewRows = newRows };
    }

    /// <summary>
    /// Creates the index texture. A compressed one stays compressed if possible, as it would be four times as large otherwise.
    /// The pixels then get what is left of them, so that the colors can make up for it.
    /// </summary>
    private static byte[] WriteNumbers(byte[] data, RowMap before, RowMap after)
    {
        var (width, height) = (after.Width, after.Height);
        // A small one was enlarged, and not all formats are precise enough.
        if (OpenNumbers(data) is not { } editor || editor.Levels[0].Width != width || editor.Levels[0].Height != height)
            return CreatePlain(width, height, after.Pixels);

        var isLost = false;
        var pixels = after.Pixels.ToArray();
        foreach (var (number, level) in editor.Levels.Index())
            Parallel.For(0, level.Rows, (row, state) =>
            {
                Span<ColorRgba32> block = stackalloc ColorRgba32[BlockPixels];
                Span<ColorRgba32> written = stackalloc ColorRgba32[BlockPixels];
                for (var column = 0; column < level.Columns; ++column)
                {
                    var hasChanged = false;
                    for (var i = 0; i < BlockPixels; ++i)
                    {
                        // Smaller levels have single pixels of the largest one, as nothing in between makes sense.
                        if (GetPixel(level, column, row, i, number) is not { } place || before.Pixels[place].Equals(after.Pixels[place]))
                            continue;

                        if (!hasChanged)
                            editor.ReadBlock(level, column, row, block);
                        hasChanged = true;
                        block[i] = after.Pixels[place];
                    }

                    if (!hasChanged)
                        continue;

                    // The rest has no use, but would make it harder to compress.
                    foreach (ref var pixel in block)
                        pixel = new ColorRgba32((byte)(RowMap.GetPair(pixel) * PairStep), pixel.g, 0, byte.MaxValue);
                    editor.WriteBlock(level, column, row, block);
                    editor.ReadBlock(level, column, row, written);
                    if (number > 0)
                    {
                        // From far away, a single fabric is better than a wrong one.
                        if (IsWrong(written, block))
                        {
                            block.Fill(block[BlockPixels / 2 + BlockSize / 2]);
                            editor.WriteBlock(level, column, row, block);
                        }

                        continue;
                    }

                    if (IsWrong(written, block))
                    {
                        isLost = true;
                        state.Stop();
                        return;
                    }

                    for (var i = 0; i < BlockPixels; ++i)
                        if (GetPixel(level, column, row, i, number) is { } place)
                            pixels[place] = written[i];
                }
            });

        if (isLost)
            return CreatePlain(width, height, after.Pixels);

        pixels.CopyTo(after.Pixels, 0);
        return editor.Data;

        static bool IsWrong(ReadOnlySpan<ColorRgba32> written, ReadOnlySpan<ColorRgba32> wanted)
        {
            for (var i = 0; i < BlockPixels; ++i)
                if (Math.Abs(written[i].r - wanted[i].r) > LargestPairError)
                    return true;
            return false;
        }

        int? GetPixel(Level level, int column, int row, int i, int number)
        {
            var (x, y) = (column * BlockSize + i % BlockSize, row * BlockSize + i / BlockSize);
            return x < level.Width && y < level.Height ? (y << number) * width + (x << number) : null;
        }
    }

    /// <summary> Gear with a single row of colors often has only a few pixels, and a picture would be lost between them. </summary>
    private static (int Width, int Height, ColorRgba32[] Pixels) Enlarge((int Width, int Height, ColorRgba32[] Pixels) texture)
    {
        var scale = 1;
        while (Math.Max(texture.Width, texture.Height) * scale < SmallestGearTexture / 2)
            scale *= 2;
        if (scale == 1)
            return texture;

        var (width, height) = (texture.Width * scale, texture.Height * scale);
        var pixels = new ColorRgba32[width * height];
        // The rows of colors are numbers, so nothing in between makes sense.
        for (var y = 0; y < height; ++y)
        for (var x = 0; x < width; ++x)
            pixels[y * width + x] = texture.Pixels[y / scale * texture.Width + x / scale];
        return (width, height, pixels);
    }

    /// <summary> All pictures on a level of the texture together: their light, and how much of the gear they cover. </summary>
    private static Dictionary<int, Vector4[]> Combine(Level level, IReadOnlyList<(int Index, Surface Surface, SkinStamp Stamp)> stamps, bool[] isStamped,
        out TextureSharing sharing)
    {
        sharing = TextureSharing.None;
        var result = new Dictionary<int, Vector4[]>();
        foreach (var (index, surface, stamp) in stamps)
        {
            var blocks = surface.FindPoints(level, out var isShared);
            sharing |= isShared;
            isStamped[index] |= blocks.Count > 0;
            foreach (var (block, points) in blocks)
            {
                if (!result.TryGetValue(block, out var colors))
                    result[block] = colors = new Vector4[BlockPixels];
                for (var i = 0; i < BlockPixels; ++i)
                    if (GetColor(stamp, points[i]) is { W: > 0f } color)
                        colors[i] = colors[i] * (1f - color.W) + color;
            }
        }

        return result;
    }

    /// <summary> How far each pixel is from the pictures. Everything farther than the margin is <see cref="Away"/>. </summary>
    private static byte[] GetDistances(Dictionary<int, Vector4[]> covered, int width, int height)
    {
        var result = new byte[width * height];
        Array.Fill(result, Away);
        var columns = new Level(0, width, height).Columns;
        var edge = new List<int>();
        foreach (var (block, colors) in covered)
            for (var i = 0; i < BlockPixels; ++i)
                if (colors[i].W > 0f && block % columns * BlockSize + i % BlockSize is var x && block / columns * BlockSize + i / BlockSize is var y
                    && x < width && y < height)
                {
                    result[y * width + x] = 0;
                    edge.Add(y * width + x);
                }

        for (byte distance = 1; distance < FabricDistance; ++distance)
        {
            var next = new List<int>();
            foreach (var place in edge)
                for (var i = -1; i <= 1; ++i)
                for (var j = -1; j <= 1; ++j)
                {
                    var neighbor = Wrap(place / width + i, height) * width + Wrap(place % width + j, width);
                    if (result[neighbor] != Away)
                        continue;

                    result[neighbor] = distance;
                    next.Add(neighbor);
                }

            edge = next;
        }

        Parallel.For(0, new Level(0, width, height).Rows, row =>
        {
            for (var left = 0; left < width; left += BlockSize)
            {
                var length = Math.Min(BlockSize, width - left);
                var isNear = false;
                for (var y = row * BlockSize; y < Math.Min((row + 1) * BlockSize, height); ++y)
                    isNear |= result.AsSpan(y * width + left, length).ContainsAnyInRange((byte)0, (byte)(FabricDistance - 1));
                if (isNear)
                    for (var y = row * BlockSize; y < Math.Min((row + 1) * BlockSize, height); ++y)
                        result.AsSpan(y * width + left, length).Replace(Away, FabricDistance);
            }
        });
        return result;
    }

    /// <summary>
    /// Gives what is below the pictures a pair of rows whose first one is white, and whose second one is like the fabric around
    /// them. Without a free pair, the fabric keeps its row.
    /// </summary>
    private static RowMap AddWhiteRows(ColorTable table, ColorDyeTable? dyes, ViewerColorRow[] shown, RowMap before, byte[] distances, bool isLegacy,
        out List<int> newRows)
    {
        var isUsed = new bool[PairCount];
        // How much of each row there is around the pictures.
        var amounts = new double[ColorTable.NumRows];
        for (var i = 0; i < distances.Length; ++i)
        {
            var pixel = before.Pixels[i];
            var pair = RowMap.GetPair(pixel);
            isUsed[pair] = true;
            if (distances[i] >= FabricDistance)
                continue;

            amounts[pair * 2] += pixel.g / 255d;
            amounts[pair * 2 + 1] += 1d - pixel.g / 255d;
        }

        var rows = shown.Select(row => row.Diffuse).ToArray();
        var next = new int[PairCount];
        Array.Fill(next, -1);
        newRows = [];
        var free = new Queue<int>(Enumerable.Range(0, PairCount).Where(pair => !isUsed[pair]).Reverse());
        foreach (var pair in Enumerable.Range(0, PairCount).Where(pair => amounts[pair * 2] + amounts[pair * 2 + 1] > 0d)
                     .OrderByDescending(pair => amounts[pair * 2] + amounts[pair * 2 + 1]))
        {
            // From an earlier picture.
            if (table[pair * 2].Equals(GetWhite(table[pair * 2 + 1])))
            {
                next[pair] = pair;
                continue;
            }

            var source = amounts[pair * 2] >= amounts[pair * 2 + 1] ? pair * 2 : pair * 2 + 1;
            var fabric = Copy(table[source], shown[source]);
            var white = GetWhite(fabric);
            // An earlier picture on the same fabric has made them already.
            if (Enumerable.Range(0, PairCount).Where(other => isUsed[other] && table[other * 2].Equals(white) && table[other * 2 + 1].Equals(fabric))
                    .Select(other => (int?)other).FirstOrDefault() is { } known)
            {
                next[pair] = known;
                continue;
            }

            if (!free.TryDequeue(out var number))
            {
                // White fabric works as well, but may shine in another way.
                if (IsWhite(table[pair * 2]))
                    next[pair] = pair;
                continue;
            }

            next[pair] = number;
            newRows.AddRange([number * 2, number * 2 + 1]);
            (table[number * 2], table[number * 2 + 1]) = (white, fabric);
            (rows[number * 2], rows[number * 2 + 1]) = (Vector3.One, shown[source].Diffuse);
            if (dyes != null)
                dyes[number * 2] = dyes[number * 2 + 1] = default;
        }

        // Each pair has a fabric of its own, but the same few distances.
        var whiteParts = Enumerable.Range(0, PairCount * Away).Select(i => GetWhitePart(rows[i / Away * 2 + 1], i % Away)).ToArray();
        var pixels = before.Pixels.ToArray();
        for (var i = 0; i < pixels.Length; ++i)
        {
            if (distances[i] == Away || next[RowMap.GetPair(pixels[i])] is not (>= 0 and var pair))
                continue;

            // Where it is not needed, the fabric must not get darker for it.
            if (distances[i] == FabricDistance && !IsBrightEnough(rows[pair * 2 + 1], before.GetColor(pixels[i])))
                continue;

            var part = whiteParts[pair * Away + distances[i]];
            // On top of an earlier picture, the white stays.
            if (pair == RowMap.GetPair(pixels[i]))
                part = Math.Max(part, pixels[i].g);
            pixels[i] = pixels[i] with { r = (byte)(pair * PairStep), g = part };
        }

        return new RowMap(before.Width, before.Height, pixels, rows);

        static bool IsBrightEnough(Vector3 fabric, Vector3 color)
            => color.X <= fabric.X + SmallestLoss && color.Y <= fabric.Y + SmallestLoss && color.Z <= fabric.Z + SmallestLoss;

        // Without anything that would cover or color a picture.
        static ColorTableRow GetWhite(ColorTableRow row)
        {
            row.DiffuseColor = HalfColor.White;
            row.EmissiveColor = HalfColor.Black;
            row.Metalness = Half.Zero;
            row.SphereMapMask = Half.Zero;
            return row;
        }

        static bool IsWhite(ColorTableRow row)
            => row.DiffuseColor.Equals(HalfColor.White) && row.EmissiveColor.Equals(HalfColor.Black) && row.Metalness == Half.Zero;

        // The dyes of the look are in there, as the new rows do not have any.
        ColorTableRow Copy(ColorTableRow row, ViewerColorRow look)
        {
            var strength = isLegacy ? (float)row.Scalar7 : 1f;
            row.DiffuseColor = ToHalf(look.Diffuse);
            row.EmissiveColor = ToHalf(look.Emissive);
            if (strength > 0f)
                row.SpecularColor = ToHalf(look.Specular / strength);
            if (!isLegacy)
                (row.Roughness, row.Metalness) = ((Half)look.Roughness, (Half)look.Metalness);
            return row;
        }

        static HalfColor ToHalf(Vector3 color)
            => new((Half)color.X, (Half)color.Y, (Half)color.Z);
    }

    /// <summary> Each pixel is brighter than the one before by the same factor, which hides the steps best. </summary>
    private static byte GetWhitePart(Vector3 fabric, int distance)
    {
        if (distance <= WhiteMargin)
            return byte.MaxValue;

        var dark = Math.Max((fabric.X + fabric.Y + fabric.Z) / 3f, DarkestRow);
        var part = (distance - WhiteMargin) / (float)FadeMargin;
        return dark > 0.9f ? ToByte(1f - part) : ToByte((MathF.Pow(dark, part) - dark) / (1f - dark));
    }

    /// <summary> Everything around the pictures gets back the color that it had with the old rows. </summary>
    /// <returns> Whether the picture is darker than it should be. </returns>
    private static bool ChangeGearColors(TextureEditor colors, Level level, Dictionary<int, Vector4[]> covered, RowMap before, RowMap after, bool[] changes)
    {
        var (scaleX, scaleY) = (before.Width / (float)level.Width, before.Height / (float)level.Height);
        var columns = new Level(0, before.Width, before.Height).Columns;
        var (count, lost) = (0, 0);
        Parallel.For(0, level.Rows, row =>
        {
            Span<ColorRgba32> pixels = stackalloc ColorRgba32[BlockPixels];
            for (var column = 0; column < level.Columns; ++column)
            {
                if (!IsNear(column, row))
                    continue;

                var picture = covered.GetValueOrDefault(row * level.Columns + column);
                colors.ReadBlock(level, column, row, pixels);
                var hasChanged = false;
                for (var i = 0; i < BlockPixels; ++i)
                {
                    var (x, y) = ((column * BlockSize + i % BlockSize + 0.5f) / level.Width, (row * BlockSize + i / BlockSize + 0.5f) / level.Height);
                    var (old, next) = (before.Sample(x, y), after.Sample(x, y));
                    var color = picture?[i] ?? Vector4.Zero;
                    if (color.W <= 0f && Vector3.DistanceSquared(old, next) < 1e-10f)
                        continue;

                    var plain = new Vector3(pixels[i].r, pixels[i].g, pixels[i].b) / 255f;
                    var wanted = plain * plain * old * (1f - color.W) + color.AsVector3();
                    var result = Vector3.SquareRoot(Vector3.Clamp(wanted / Vector3.Max(next, new Vector3(SmallestColor)), Vector3.Zero, Vector3.One));
                    if (color.W > 0.5f)
                    {
                        System.Threading.Interlocked.Increment(ref count);
                        var loss = Vector3.SquareRoot(Vector3.Min(wanted, Vector3.One)) - result * Vector3.SquareRoot(next);
                        if (MathF.Max(loss.X, MathF.Max(loss.Y, loss.Z)) > LargestLoss)
                            System.Threading.Interlocked.Increment(ref lost);
                    }

                    pixels[i] = new ColorRgba32(ToByte(result.X), ToByte(result.Y), ToByte(result.Z), pixels[i].a);
                    hasChanged = true;
                }

                if (hasChanged)
                    colors.WriteBlock(level, column, row, pixels);
            }
        });
        return lost > count * SharedPart;

        bool IsNear(int column, int row)
        {
            if (covered.ContainsKey(row * level.Columns + column))
                return true;

            var (left, right) = ((int)MathF.Floor(column * BlockSize * scaleX - 1f), (int)MathF.Ceiling((column + 1) * BlockSize * scaleX + 1f));
            var (top, bottom) = ((int)MathF.Floor(row * BlockSize * scaleY - 1f), (int)MathF.Ceiling((row + 1) * BlockSize * scaleY + 1f));
            (right, bottom) = (Math.Min(right, left + before.Width - 1), Math.Min(bottom, top + before.Height - 1));
            for (var y = top; y <= bottom; y = GetNextBlock(y))
            for (var x = left; x <= right; x = GetNextBlock(x))
                if (changes[Wrap(y, before.Height) / BlockSize * columns + Wrap(x, before.Width) / BlockSize])
                    return true;
            return false;
        }

        // Rounds down, also below zero.
        static int GetNextBlock(int place)
            => (place & -BlockSize) + BlockSize;
    }

    /// <summary> In which blocks of the index texture there is a pixel with other numbers than before. </summary>
    private static bool[] FindChanges(RowMap before, RowMap after)
    {
        var level = new Level(0, before.Width, before.Height);
        var result = new bool[level.Columns * level.Rows];
        Parallel.For(0, level.Rows, row =>
        {
            for (var y = row * BlockSize; y < Math.Min((row + 1) * BlockSize, before.Height); ++y)
            for (var x = 0; x < before.Width; ++x)
                if (!before.Pixels[y * before.Width + x].Equals(after.Pixels[y * before.Width + x]))
                    result[row * level.Columns + x / BlockSize] = true;
        });
        return result;
    }

    /// <summary> A quick look at where the pictures are, without changing any texture. </summary>
    /// <returns> For each picture, whether there is anything below it, and what else has the same part of the texture. </returns>
    public static (bool IsPlaced, TextureSharing Sharing)[] Check(ViewerModel model, IReadOnlyList<SkinStamp> stamps)
    {
        const int size = 512;
        return stamps.Select(stamp =>
        {
            var material = stamp.GearPath == null ? FindMaterial(model, stamp.Position) : null;
            var isPlaced = false;
            var sharing = TextureSharing.None;
            foreach (var meshes in model.Meshes.Where(mesh => TakesPicture(mesh, stamp)).GroupBy(mesh => mesh.Material.Path, StringComparer.OrdinalIgnoreCase))
            {
                var blocks = new Surface(stamp, meshes.SelectMany(mesh => GetTriangles(mesh, 0)).ToArray()).FindPoints(new Level(0, size, size), out var isShared);
                isPlaced |= blocks.Count > 0;
                if (material == null || meshes.Key.Equals(material, StringComparison.OrdinalIgnoreCase))
                    sharing |= isShared;
            }

            return (isPlaced, sharing);
        }).ToArray();
    }

    private static bool TakesPicture(ViewerMesh mesh, SkinStamp stamp)
        => stamp.GearPath == null ? mesh.TakesSkinPictures
            : mesh.TakesGearPictures && mesh.ModelPath.Equals(stamp.GearPath, StringComparison.OrdinalIgnoreCase);

    /// <summary> What to know about the pictures, or null. </summary>
    public static string? GetNote(IReadOnlyList<SkinStamp> stamps, IEnumerable<bool> arePlaced, TextureSharing sharing)
        => stamps.Zip(arePlaced).Where(item => !item.Second).Select(item => item.First).FirstOrDefault() is { } missing
            ? missing.GearPath == null ? "A picture is not on any skin. Place it again." : "A picture is not on any gear. Place it again, or try another piece."
            : sharing.HasFlag(TextureSharing.Repeated) ? "The fabric of this gear repeats, so once it is saved, the picture is there several times."
            : null;
}
