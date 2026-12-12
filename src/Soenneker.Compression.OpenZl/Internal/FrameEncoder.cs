using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace Soenneker.Compression.OpenZl.Internal;

internal static class FrameEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> source, OpenZlOptions options)
    {
        CompressionPlan plan = SelectPlan(source, options);
        using var header = new WireWriter();
        int blockStart = WriteHeader(header, source.Length, plan, options);
        byte[] frame = new byte[FrameLength(header, plan, source.Length, options)];
        WriteFrame(frame, source, plan, header, blockStart, options);
        return frame;
    }

    public static bool TryEncode(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten, OpenZlOptions options)
    {
        CompressionPlan plan = SelectPlan(source, options);
        using var header = new WireWriter();
        int blockStart = WriteHeader(header, source.Length, plan, options);
        int length = FrameLength(header, plan, source.Length, options);
        bytesWritten = 0;
        if (destination.Length < length)
            return false;

        WriteFrame(destination[..length], source, plan, header, blockStart, options);
        bytesWritten = length;
        return true;
    }

    private static CompressionPlan SelectPlan(ReadOnlySpan<byte> source, OpenZlOptions options)
    {
        if (options.Mode == OpenZlCompressionMode.Store)
            return CompressionPlan.Store;

        using var header = new WireWriter();
        var plans = new PlanSelection(header, source.Length, options.FormatVersion);
        if (options.Mode == OpenZlCompressionMode.Auto)
            plans.Consider(CompressionPlan.Store);
        if (options.Mode is OpenZlCompressionMode.Auto or OpenZlCompressionMode.Lz4)
            plans.Consider(new(Lz4Codec.Encode(source), [new(62, WireWriter.EncodeVarint((ulong)source.Length))]));
        if (options.Mode == OpenZlCompressionMode.Auto && source.Length > 0 && source.IndexOfAnyExcept(source[0]) < 0)
            plans.Consider(new([source[0]], [new(44, WireWriter.EncodeVarint((ulong)source.Length))]));
        if (options.Mode is OpenZlCompressionMode.Numeric or OpenZlCompressionMode.Auto)
        {
            int firstWidth = options.Mode == OpenZlCompressionMode.Numeric ? options.NumericWidth : 1;
            if (source.Length % firstWidth != 0)
                throw new ArgumentException("Input length must be divisible by NumericWidth.", nameof(source));

            int lastWidth = options.Mode == OpenZlCompressionMode.Numeric ? firstWidth : 8;
            for (int width = firstWidth; width <= lastWidth; width *= 2)
            {
                if (source.Length % width == 0)
                    AddNumeric(plans, source, width);
            }
        }
        return plans.Best;
    }

    private static void AddNumeric(PlanSelection plans, ReadOnlySpan<byte> source, int width)
    {
        // Measure each candidate in one pass, then pack directly from the original bytes.
        ulong minimum = ulong.MaxValue, maximum = 0, previous = 0, deltaMax = 0, zigzagMax = 0;
        ulong mask = Bits.Mask(width);
        for (int offset = 0; offset < source.Length; offset += width)
        {
            ulong value = Bits.Number(source.Slice(offset, width));
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
            if (offset != 0)
            {
                ulong delta = unchecked(value - previous) & mask;
                deltaMax = Math.Max(deltaMax, delta);
                zigzagMax = Math.Max(zigzagMax, Zigzag(delta, width, mask));
            }
            previous = value;
        }

        AddPacked(plans, source, width, maximum, [new(9, [])]);
        if (source.IsEmpty) return;

        byte[] first = source[..width].ToArray();
        AddPacked(plans, source, width, deltaMax, [new(1, first), new(9, [])], delta: true);
        AddPacked(plans, source, width, zigzagMax, [new(3, []), new(1, first), new(9, [])], delta: true, zigzag: true);
        if (minimum != 0)
        {
            byte[] header = new byte[1 + width];
            header[0] = (byte)width;
            Bits.Number(header.AsSpan(1), minimum);
            AddPacked(plans, source, width, maximum - minimum, [new(35, header), new(9, [])], minimum);
        }
    }

    private static ulong Zigzag(ulong delta, int width, ulong mask) =>
        ((delta << 1) ^ unchecked(0UL - (delta >> (width * 8 - 1)))) & mask;

    private static void AddPacked(PlanSelection plans, ReadOnlySpan<byte> source, int width, ulong maximum,
        List<GraphNode> tail, ulong minimum = 0, bool delta = false, bool zigzag = false)
    {
        int count = source.Length / width - (delta ? 1 : 0);
        int bits = Math.Max(1, 64 - BitOperations.LeadingZeroCount(maximum));
        byte[] data = new byte[checked((int)(((long)count * bits + 7) / 8))];
        ulong mask = Bits.Mask(width);
        ulong previous = delta ? Bits.Number(source[..width]) : 0;
        int offset = delta ? width : 0;
        for (int i = 0; i < count; i++, offset += width)
        {
            ulong value = Bits.Number(source.Slice(offset, width));
            ulong packed = value - minimum;
            if (delta)
            {
                packed = unchecked(value - previous) & mask;
                if (zigzag) packed = Zigzag(packed, width, mask);
                previous = value;
            }
            Bits.Write(data, (long)i * bits, bits, packed);
        }
        byte descriptor = (byte)((BitOperations.Log2((uint)width) << 6) | (bits - 1));
        int extra = (int)((long)data.Length * 8 / bits - count);
        byte[] header = extra == 0 ? [descriptor] : [descriptor, (byte)extra];
        List<GraphNode> nodes = [new(28, header), .. tail];
        plans.Consider(new(data, nodes));
        if (data.Length > 16)
        {
            byte[] compressed = Lz4Codec.Encode(data);
            if (compressed.Length + 4 < data.Length) plans.Consider(new(compressed, [new(62, WireWriter.EncodeVarint((ulong)data.Length)), .. nodes]));
        }
    }
    private static int WriteHeader(WireWriter writer, int sourceLength, CompressionPlan plan, OpenZlOptions options)
    {
        Span<byte> word = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(word, FrameHeader.Magic + (uint)options.FormatVersion); writer.Write(word);
        byte[] comment = Encoding.UTF8.GetBytes(options.Comment ?? "");
        if (comment.Length > 10000 || (comment.Length > 0 && options.FormatVersion < 22)) throw new ArgumentException("Invalid frame comment for the selected version.", nameof(options));
        writer.WriteByte((byte)((options.ContentChecksum ? 1 : 0) | (options.CompressedChecksum ? 2 : 0) | (comment.Length > 0 ? 4 : 0)));
        writer.WriteByte(1); writer.Varint((ulong)sourceLength + 1);
        if (comment.Length > 0) { writer.Varint((ulong)comment.Length); writer.Write(comment); }
        if (options.CompressedChecksum) writer.WriteByte((byte)XxHash3.Hash(writer.GetBuffer().AsSpan(0, (int)writer.Length)));
        int blockStart = (int)writer.Length;
        WriteBlockHeader(writer, plan, sourceLength, options.FormatVersion);
        return blockStart;
    }

    private static int FrameLength(WireWriter header, CompressionPlan plan, int sourceLength, OpenZlOptions options) =>
        checked((int)header.Length + (plan.Stored?.Length ?? sourceLength) + (options.ContentChecksum ? 4 : 0) +
                (options.CompressedChecksum ? 4 : 0) + 1);

    private static void WriteFrame(Span<byte> frame, ReadOnlySpan<byte> source, CompressionPlan plan, WireWriter header, int blockStart, OpenZlOptions options)
    {
        // Hash and move the payload before writing the header because source may overlap frame.
        uint checksum = options.ContentChecksum ? (uint)XxHash3.Hash(source) : 0;
        ReadOnlySpan<byte> payload = plan.Stored is null ? source : plan.Stored;
        int headerLength = (int)header.Length;
        payload.CopyTo(frame[headerLength..]);
        header.GetBuffer().AsSpan(0, headerLength).CopyTo(frame);
        int offset = headerLength + payload.Length;
        if (options.ContentChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(frame[offset..], checksum);
            offset += 4;
        }
        if (options.CompressedChecksum)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(frame[offset..], (uint)XxHash3.Hash(frame[blockStart..offset]));
            offset += 4;
        }
        frame[offset] = 0;
    }

    internal static void WriteBlockHeader(WireWriter writer, CompressionPlan plan, int sourceLength, int formatVersion)
    {
        int count = plan.Nodes.Count;
        // Encoder plans use at most four nodes (LZ4, bitpack, delta and zigzag).
        Span<int> values = stackalloc int[count];
        values.Clear();
        writer.Varint((ulong)count + 1); writer.Varint(1);
        writer.Packed(values, 1);
        for (int i = 0; i < count; i++) values[i] = plan.Nodes[i].Codec;
        writer.Packed(values, formatVersion < 24 ? 6 : 7);
        for (int i = 0; i < count; i++) values[i] = plan.Nodes[i].Header.Length == 0 ? 0 : 1;
        writer.Packed(values, 1);
        values.Clear();
        foreach (var node in plan.Nodes) if (node.Header.Length > 0) writer.Varint((ulong)node.Header.Length - 1);
        writer.Packed(values, 1); // no variable inputs
        writer.Packed(values, 1); // one regenerated stream per node
        writer.Packed(values, Bits.Width(count + 1)); // linear chain: output immediately follows input
        writer.Varint((ulong)(plan.Stored?.Length ?? sourceLength));
        foreach (var node in plan.Nodes) writer.Write(node.Header);
    }
}
