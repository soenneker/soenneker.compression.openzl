using System;
using System.Buffers;
using System.Numerics;

namespace Soenneker.Compression.OpenZl.Internal;

internal sealed class WireWriter : IDisposable
{
    private byte[] _buffer = [];
    public int Length { get; private set; }
    public ReadOnlyMemory<byte> Written => _buffer.AsMemory(0, Length);

    public void Reset() => Length = 0;

    public void Swap(WireWriter other)
    {
        (_buffer, other._buffer) = (other._buffer, _buffer);
        (Length, other.Length) = (other.Length, Length);
    }

    public Span<byte> Append(int size)
    {
        int end = checked(Length + size);
        if (end > _buffer.Length)
        {
            byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(64, end));
            _buffer.AsSpan(0, Length).CopyTo(larger);
            if (_buffer.Length != 0)
                ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }

        Span<byte> result = _buffer.AsSpan(Length, size);
        Length = end;
        return result;
    }

    public void Write(ReadOnlySpan<byte> data) => data.CopyTo(Append(data.Length));

    public void WriteByte(byte value)
    {
        if (Length < _buffer.Length)
            _buffer[Length++] = value;
        else
            Append(1)[0] = value;
    }

    public void Varint(ulong value)
    {
        while (value >= 128) { WriteByte((byte)(value | 128)); value >>= 7; }
        WriteByte((byte)value);
    }

    public void Packed(ReadOnlySpan<int> values, int bits)
    {
        int length = checked((int)(((long)values.Length * bits + 7) / 8));
        Span<byte> buffer = Append(length);
        buffer.Clear();
        for (int i = 0; i < values.Length; i++) Bits.Write(buffer, (long)i * bits, bits, (ulong)values[i]);
    }

    public static byte[] EncodeVarint(ulong value)
    {
        byte[] bytes = new byte[BitOperations.Log2(value) / 7 + 1];
        for (int i = 0; i < bytes.Length - 1; i++)
        {
            bytes[i] = (byte)(value | 128);
            value >>= 7;
        }
        bytes[^1] = (byte)value;
        return bytes;
    }

    public void Dispose()
    {
        if (_buffer.Length != 0)
            ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
        Length = 0;
    }
}
