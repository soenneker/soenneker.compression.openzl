using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace Soenneker.Compression.OpenZl.Internal;

internal static class Lz4Codec
{
    public static byte[] Decode(ReadOnlySpan<byte> source, int outputSize, ref DecodeBudget budget)
    {
        byte[] output = budget.Allocate(outputSize);
        Decode(source, output);
        return output;
    }

    public static void Decode(ReadOnlySpan<byte> source, Span<byte> output)
    {
        int p = 0, q = 0;
        while (p < source.Length)
        {
            int token = source[p++];
            int literals = Length(source, ref p, token >> 4);
            if (literals > source.Length - p || literals > output.Length - q) throw new InvalidDataException("Invalid LZ4 literals.");
            source.Slice(p, literals).CopyTo(output[q..]); p += literals; q += literals;
            if (p == source.Length) break;
            if (p + 2 > source.Length) throw new InvalidDataException("Truncated LZ4 offset.");
            int offset = BinaryPrimitives.ReadUInt16LittleEndian(source[p..]); p += 2;
            int match = checked(Length(source, ref p, token & 15) + 4);
            if (offset == 0 || offset > q || match > output.Length - q) throw new InvalidDataException("Invalid LZ4 match.");
            // A match may reference its own output. Double the initialized prefix on each copy.
            int copied = 0;
            while (copied < match)
            {
                int chunk = Math.Min(match - copied, offset + copied);
                output.Slice(q - offset, chunk).CopyTo(output[(q + copied)..]);
                copied += chunk;
            }
            q += match;
        }
        if (q != output.Length) throw new InvalidDataException("LZ4 output size mismatch.");
    }
    private static int Length(ReadOnlySpan<byte> input, ref int p, int length)
    {
        if (length == 15)
        {
            int next;
            do { if (p == input.Length) throw new InvalidDataException("Truncated LZ4 length."); next = input[p++]; length = checked(length + next); } while (next == 255);
        }
        return length;
    }
    public static void Encode(ReadOnlySpan<byte> input, WireWriter output)
    {
        output.Reset();
        if (input.Length <= 12)
        {
            Span<byte> literals = output.Append(input.Length + 1);
            literals[0] = (byte)(input.Length << 4);
            input.CopyTo(literals[1..]);
            return;
        }

        if (input.Length <= 128)
        {
            Span<int> positions = stackalloc int[256];
            positions.Clear();
            EncodeMatches(input, positions, output, compact: true);
            return;
        }

        if (input.Length <= 512)
        {
            Span<int> positions = stackalloc int[1024];
            positions.Clear();
            EncodeMatches(input, positions, output, compact: true);
            return;
        }

        const int tableSize = 1 << 16;
        int[] table = ArrayPool<int>.Shared.Rent(tableSize);
        try
        {
            Array.Fill(table, -1, 0, tableSize);
            EncodeMatches(input, table, output, compact: false);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(table);
        }
    }

    private static void EncodeMatches(ReadOnlySpan<byte> input, Span<int> table, WireWriter output, bool compact)
    {
        int p = 0, anchor = 0;
        while (p <= input.Length - 12)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(input[p..]);
            int hash = (int)((word * 2654435761U) >> 16);
            int previous;
            if (compact)
            {
                // Store the full hash so collisions select the same match as the large table.
                int slot = hash & (table.Length - 1);
                while (table[slot] != 0 && table[slot] >> 10 != hash)
                    slot = (slot + 1) & (table.Length - 1);
                previous = (table[slot] & 1023) - 1;
                table[slot] = (hash << 10) | (p + 1);
            }
            else
            {
                previous = table[hash];
                table[hash] = p;
            }
            if (previous < 0 || p - previous > 65535 || !input.Slice(previous, 4).SequenceEqual(input.Slice(p, 4))) { p++; continue; }
            int length = 4 + input[(p + 4)..^5].CommonPrefixLength(input[(previous + 4)..]);
            int literal = p - anchor, encodedMatch = length - 4;
            output.WriteByte((byte)((Math.Min(literal, 15) << 4) | Math.Min(encodedMatch, 15)));
            Extra(output, literal); output.Write(input.Slice(anchor, literal));
            int distance = p - previous; output.WriteByte((byte)distance); output.WriteByte((byte)(distance >> 8));
            Extra(output, encodedMatch); p += length; anchor = p;
        }
        int tail = input.Length - anchor;
        output.WriteByte((byte)(Math.Min(tail, 15) << 4)); Extra(output, tail); output.Write(input[anchor..]);
    }
    private static void Extra(WireWriter writer, int value)
    {
        if (value < 15) return;
        value -= 15;
        while (value >= 255) { writer.WriteByte(255); value -= 255; }
        writer.WriteByte((byte)value);
    }
}
