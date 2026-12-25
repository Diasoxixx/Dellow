using LZ4;

namespace Dellow.Features.Mcdf;

/// <summary>
/// Unpacks what <see cref="LZ4Stream"/> writes. That class itself trusts the file: a damaged one can make it read past the
/// end of its memory, which takes down the game, or ask for gigabytes of memory.
/// </summary>
internal sealed class McdfStream(Stream file) : Stream
{
    // The writer uses parts of 1 MB.
    private const int MaximumChunkSize = 64 * 1024 * 1024;

    private byte[] _chunk = [];
    private int _length;
    private int _position;

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (_position == _length)
            if (!ReadChunk())
                return 0;

        var copied = Math.Min(count, _length - _position);
        Buffer.BlockCopy(_chunk, _position, buffer, offset, copied);
        _position += copied;
        return copied;
    }

    /// <summary> Each chunk starts with its kind, its size, and for packed ones the size that it has in the file. </summary>
    private bool ReadChunk()
    {
        const int packed = 1, passes = 2;
        var kind = ReadNumber(true);
        if (kind < 0)
            return false;

        var length = ReadNumber(false);
        var isPacked = (kind & packed) != 0;
        var stored = isPacked ? ReadNumber(false) : length;
        if (length > MaximumChunkSize || stored > length || (isPacked && kind >> passes != 0))
            throw Damaged();

        var data = new byte[stored];
        file.ReadExactly(data);
        if (isPacked)
        {
            if (_chunk.Length < length)
                _chunk = new byte[length];
            Unpack(data, (int)length);
        }
        else
        {
            _chunk = data;
        }

        _length = (int)length;
        _position = 0;
        return true;
    }

    private void Unpack(byte[] data, int length)
    {
        try
        {
            // Without the length being taken as known, neither the data nor the result can be left.
            if (LZ4Codec.Decode(data, 0, data.Length, _chunk, 0, length) != length)
                throw Damaged();
        }
        catch (ArgumentException)
        {
            throw Damaged();
        }
    }

    /// <summary> Seven bits in each byte, and the highest one says whether there are more. -1 at the end of the file. </summary>
    private long ReadNumber(bool mayEnd)
    {
        var result = 0L;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var next = file.ReadByte();
            if (next < 0)
                return mayEnd && shift == 0 ? -1 : throw new EndOfStreamException("MCDF ended too early.");

            result |= (long)(next & 0x7F) << shift;
            if ((next & 0x80) == 0)
                return result;
        }

        throw Damaged();
    }

    private static InvalidDataException Damaged()
        => new("The file is damaged. Try to get it again.");

    public override bool CanRead
        => true;

    public override bool CanSeek
        => false;

    public override bool CanWrite
        => false;

    public override long Length
        => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    { }

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();
}
