using System.Buffers.Binary;

namespace Dellow.Services.ModelViewer;

/// <summary>
/// Writes a moving picture that repeats forever. Each picture has colors of its own, and only the parts that changed are
/// written. Pictures are written one after another, so that a long clip does not need much memory.
/// </summary>
internal sealed class GifWriter : IDisposable
{
    // One of the 256 is for "stays as it is".
    private const int MaximumColors = 255;
    private const byte Unchanged = 255;
    // Colors are counted with 6 bits for each channel. More of them than that cannot be told apart in a clip.
    private const int ColorBits = 6;
    private const int CellCount = 1 << (ColorBits * 3);
    // Enough to find the colors of a picture.
    private const int CountedPixels = 60_000;
    // Changes that nobody sees only make the file larger.
    private const int SmallestChange = 3;
    private const int MaximumCodes = 4096;
    private const int HashSize = 5003;

    // Mixes two colors where there is none in between. The pattern stays in place, so it does not flicker.
    private static readonly int[] Pattern =
    [
        0, 8, 2, 10,
        12, 4, 14, 6,
        3, 11, 1, 9,
        15, 7, 13, 5
    ];

    private readonly Stream _stream;
    private readonly int _width;
    private readonly int _height;

    // What was in the last picture at the time when the pixel was written.
    private readonly byte[] _written;
    private readonly byte[] _indices;
    private readonly int[] _counts = new int[CellCount];
    private readonly List<int> _usedCells = [];
    // Which color is the closest one, or -1 where nobody asked yet.
    private readonly short[] _closest = new short[CellCount];
    private readonly int[] _hashKeys = new int[HashSize];
    private readonly short[] _hashCodes = new short[HashSize];
    private readonly byte[] _block = new byte[256];
    private int _blockLength;
    private int _bits;
    private int _bitCount;
    private bool _hasPicture;

    /// <param name="stream"> Where the file goes. It is not closed. </param>
    public GifWriter(Stream stream, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(width is > 0 and <= ushort.MaxValue && height is > 0 and <= ushort.MaxValue, true);
        (_stream, _width, _height) = (stream, width, height);
        _written = new byte[width * height * 3];
        _indices = new byte[width * height];

        _stream.Write("GIF89a"u8);
        WriteNumber(width);
        WriteNumber(height);
        // No colors for all pictures together.
        _stream.Write([0x70, 0, 0]);
        // Repeats forever.
        _stream.Write([0x21, 0xFF, 11]);
        _stream.Write("NETSCAPE2.0"u8);
        _stream.Write([3, 1, 0, 0, 0]);
    }

    /// <param name="pixels"> Red, green, blue and one unused byte for each pixel. </param>
    /// <param name="rowSize"> How many bytes there are from one row to the next. </param>
    /// <param name="hundredths"> How long it is shown, in hundredths of a second. </param>
    public void Add(ReadOnlySpan<byte> pixels, int rowSize, int hundredths)
    {
        var colors = FindColors(pixels, rowSize);
        var (left, top, right, bottom) = FillIndices(pixels, rowSize, colors);
        if (right < left)
            // Nothing changed, but the time still has to pass.
            (left, top, right, bottom) = (0, 0, 0, 0);

        // Browsers slow down everything that is faster than this.
        _stream.Write([0x21, 0xF9, 4, 0b0000_0101]);
        WriteNumber(Math.Clamp(hundredths, 2, ushort.MaxValue));
        _stream.Write([Unchanged, 0]);

        _stream.WriteByte(0x2C);
        WriteNumber(left);
        WriteNumber(top);
        WriteNumber(right - left + 1);
        WriteNumber(bottom - top + 1);
        _stream.WriteByte(0b1000_0111);
        Span<byte> table = stackalloc byte[256 * 3];
        for (var i = 0; i < colors.Length; ++i)
            (table[i * 3], table[i * 3 + 1], table[i * 3 + 2]) = colors[i];
        _stream.Write(table);
        WriteIndices(left, top, right, bottom);
        _hasPicture = true;
    }

    /// <summary> Ends the file. </summary>
    public void Dispose()
        => _stream.WriteByte(0x3B);

    private static int GetCell(int red, int green, int blue)
        => (red >> (8 - ColorBits) << (ColorBits * 2)) | (green >> (8 - ColorBits) << ColorBits) | (blue >> (8 - ColorBits));

    private static int GetChannel(int cell, int channel)
        => (cell >> (ColorBits * (2 - channel))) & ((1 << ColorBits) - 1);

    /// <summary> Splits the colors of the picture into groups until there are enough, and takes the middle of each. </summary>
    private (byte Red, byte Green, byte Blue)[] FindColors(ReadOnlySpan<byte> pixels, int rowSize)
    {
        foreach (var cell in _usedCells)
            _counts[cell] = 0;
        _usedCells.Clear();
        // A number of its own for the rows, so that no column is left out.
        var step = Math.Max(1, _width * _height / CountedPixels);
        for (var y = 0; y < _height; ++y)
            for (var x = y * 7 % step; x < _width; x += step)
            {
                var at = y * rowSize + x * 4;
                var cell = GetCell(pixels[at], pixels[at + 1], pixels[at + 2]);
                if (_counts[cell]++ == 0)
                    _usedCells.Add(cell);
            }

        var cells = _usedCells.ToArray();
        var groups = new PriorityQueue<(int Start, int Length, int Channel), double>();
        AddGroup(0, cells.Length);
        var done = new List<(int Start, int Length)>();
        while (groups.Count > 0 && groups.Count + done.Count < MaximumColors)
        {
            var (start, length, channel) = groups.Dequeue();
            if (length < 2)
            {
                done.Add((start, length));
                continue;
            }

            var group = cells.AsSpan(start, length);
            group.Sort((a, b) => GetChannel(a, channel).CompareTo(GetChannel(b, channel)));
            long total = 0;
            foreach (var cell in group)
                total += _counts[cell];
            var first = 0;
            long sum = 0;
            while (first < length - 1 && (first == 0 || sum + _counts[group[first]] / 2 < total / 2))
                sum += _counts[group[first++]];
            AddGroup(start, first);
            AddGroup(start + first, length - first);
        }

        done.AddRange(groups.UnorderedItems.Select(item => (item.Element.Start, item.Element.Length)));
        var colors = new (byte, byte, byte)[done.Count];
        for (var i = 0; i < colors.Length; ++i)
            colors[i] = GetMiddle(cells.AsSpan(done[i].Start, done[i].Length));
        Array.Fill(_closest, (short)-1);
        return colors;

        void AddGroup(int start, int length)
        {
            var (bestChannel, bestSpread) = (0, 0d);
            for (var channel = 0; channel < 3; ++channel)
            {
                double count = 0, sum = 0, squares = 0;
                foreach (var cell in cells.AsSpan(start, length))
                {
                    double value = GetChannel(cell, channel);
                    count += _counts[cell];
                    sum += value * _counts[cell];
                    squares += value * value * _counts[cell];
                }

                var spread = squares - sum * sum / count;
                if (spread > bestSpread)
                    (bestChannel, bestSpread) = (channel, spread);
            }

            groups.Enqueue((start, length, bestChannel), -bestSpread);
        }
    }

    private (byte, byte, byte) GetMiddle(ReadOnlySpan<int> cells)
    {
        Span<double> sums = stackalloc double[3];
        sums.Clear();
        double count = 0;
        foreach (var cell in cells)
        {
            count += _counts[cell];
            for (var channel = 0; channel < 3; ++channel)
                sums[channel] += (double)GetChannel(cell, channel) * _counts[cell];
        }

        // Black and white stay black and white.
        const double scale = 255d / ((1 << ColorBits) - 1);
        return ((byte)Math.Round(sums[0] / count * scale), (byte)Math.Round(sums[1] / count * scale), (byte)Math.Round(sums[2] / count * scale));
    }

    /// <summary> Chooses the color of each pixel, and finds the part of the picture that changed. </summary>
    private (int Left, int Top, int Right, int Bottom) FillIndices(ReadOnlySpan<byte> pixels, int rowSize,
        (byte Red, byte Green, byte Blue)[] colors)
    {
        var (left, top, right, bottom) = (_width, _height, -1, -1);
        for (var y = 0; y < _height; ++y)
            for (var x = 0; x < _width; ++x)
            {
                var at = y * rowSize + x * 4;
                var index = y * _width + x;
                var (red, green, blue) = (pixels[at], pixels[at + 1], pixels[at + 2]);
                var written = _written.AsSpan(index * 3, 3);
                if (_hasPicture && Math.Abs(red - written[0]) < SmallestChange && Math.Abs(green - written[1]) < SmallestChange
                    && Math.Abs(blue - written[2]) < SmallestChange)
                {
                    _indices[index] = Unchanged;
                    continue;
                }

                (written[0], written[1], written[2]) = (red, green, blue);
                // From -4 to 3.5, which is about the distance between two of the colors.
                var offset = Pattern[(y & 3) * 4 + (x & 3)] / 2 - 4;
                var cell = GetCell(Math.Clamp(red + offset, 0, 255), Math.Clamp(green + offset, 0, 255), Math.Clamp(blue + offset, 0, 255));
                var closest = _closest[cell];
                if (closest < 0)
                    _closest[cell] = closest = FindClosest(cell, colors);
                _indices[index] = (byte)closest;
                (left, right) = (Math.Min(left, x), Math.Max(right, x));
                (top, bottom) = (Math.Min(top, y), Math.Max(bottom, y));
            }

        return (left, top, right, bottom);
    }

    private static short FindClosest(int cell, (byte Red, byte Green, byte Blue)[] colors)
    {
        const int scale = 255;
        const int maximum = (1 << ColorBits) - 1;
        var red = GetChannel(cell, 0) * scale / maximum;
        var green = GetChannel(cell, 1) * scale / maximum;
        var blue = GetChannel(cell, 2) * scale / maximum;
        var (best, bestDistance) = (0, int.MaxValue);
        for (var i = 0; i < colors.Length; ++i)
        {
            var (r, g, b) = (colors[i].Red - red, colors[i].Green - green, colors[i].Blue - blue);
            // Eyes see differences in green the best.
            var distance = r * r * 3 + g * g * 6 + b * b * 2;
            if (distance < bestDistance)
                (best, bestDistance) = (i, distance);
        }

        return (short)best;
    }

    /// <summary> Packs the picture the way the format wants it (LZW). </summary>
    private void WriteIndices(int left, int top, int right, int bottom)
    {
        const int clear = 256;
        const int end = 257;
        _stream.WriteByte(8);
        (_blockLength, _bits, _bitCount) = (0, 0, 0);
        var size = 9;
        var next = end + 1;
        Array.Fill(_hashKeys, -1);
        WriteCode(clear, size);
        var current = (int)_indices[top * _width + left];
        for (var y = top; y <= bottom; ++y)
            for (var x = y == top ? left + 1 : left; x <= right; ++x)
            {
                var index = _indices[y * _width + x];
                var key = (current << 8) | index;
                var slot = key % HashSize;
                while (_hashKeys[slot] != -1 && _hashKeys[slot] != key)
                    slot = slot + 1 == HashSize ? 0 : slot + 1;
                if (_hashKeys[slot] == key)
                {
                    current = _hashCodes[slot];
                    continue;
                }

                WriteCode(current, size);
                current = index;
                if (next < MaximumCodes)
                {
                    // Whoever reads this knows each code one step later.
                    if (next == 1 << size)
                        ++size;
                    (_hashKeys[slot], _hashCodes[slot]) = (key, (short)next++);
                    continue;
                }

                WriteCode(clear, size);
                Array.Fill(_hashKeys, -1);
                (size, next) = (9, end + 1);
            }

        WriteCode(current, size);
        // The reader has one more by now.
        if (next == 1 << size && size < 12)
            ++size;
        WriteCode(end, size);
        if (_bitCount > 0)
            WriteByte((byte)_bits);
        WriteBlock();
        _stream.WriteByte(0);
    }

    private void WriteCode(int code, int size)
    {
        _bits |= code << _bitCount;
        _bitCount += size;
        while (_bitCount >= 8)
        {
            WriteByte((byte)_bits);
            _bits >>= 8;
            _bitCount -= 8;
        }
    }

    private void WriteByte(byte value)
    {
        _block[_blockLength++] = value;
        if (_blockLength == 255)
            WriteBlock();
    }

    private void WriteBlock()
    {
        if (_blockLength == 0)
            return;

        _stream.WriteByte((byte)_blockLength);
        _stream.Write(_block, 0, _blockLength);
        _blockLength = 0;
    }

    private void WriteNumber(int number)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)number);
        _stream.Write(bytes);
    }
}
