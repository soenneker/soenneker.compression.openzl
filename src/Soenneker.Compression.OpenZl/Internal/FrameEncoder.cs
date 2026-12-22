using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Soenneker.Compression.OpenZl.Internal;

internal static class FrameEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> source, OpenZlOptions options)
    {
        using var plans = PlanSelection.Rent(source.Length, options.FormatVersion);
        WireWriter header = plans.Header;
        CompressionPlan plan = SelectPlan(source, options, plans);
        int blockStart = WriteHeader(header, source.Length, plan, options);
        byte[] frame = GC.AllocateUninitializedArray<byte>(FrameLength(header, plan, source.Length, options));
        WriteFrame(frame, source, plan, header, blockStart, options);
        return frame;
    }

    public static bool TryEncode(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten, OpenZlOptions options)
    {
        using var plans = PlanSelection.Rent(source.Length, options.FormatVersion);
        WireWriter header = plans.Header;
        CompressionPlan plan = SelectPlan(source, options, plans);
        int blockStart = WriteHeader(header, source.Length, plan, options);
        int length = FrameLength(header, plan, source.Length, options);
        bytesWritten = 0;
        if (destination.Length < length)
            return false;

        WriteFrame(destination[..length], source, plan, header, blockStart, options);
        bytesWritten = length;
        return true;
    }

    private static CompressionPlan SelectPlan(ReadOnlySpan<byte> source, OpenZlOptions options, PlanSelection plans)
    {
        if (options.Mode == OpenZlCompressionMode.Store || (source.IsEmpty && options.Mode == OpenZlCompressionMode.Auto))
            return CompressionPlan.Store;

        if (options.Mode == OpenZlCompressionMode.Auto)
        {
            plans.Consider(null, CompressionPlan.Store);

            if (source.IndexOfAnyExcept(source[0]) < 0)
            {
                // A constant block needs just one byte and a length. LZ4 needs more literals
                // and numeric plans need at least two nodes plus packed data.
                plans.Packed.WriteByte(source[0]);
                plans.Consider(plans.Packed, new(OuterCodec: 44, DecodedLength: source.Length));
                return plans.Best;
            }
        }
        if (options.Mode is OpenZlCompressionMode.Auto or OpenZlCompressionMode.Lz4)
        {
            Lz4Codec.Encode(source, plans.Compressed);
            plans.Consider(plans.Compressed, new(OuterCodec: 62, DecodedLength: source.Length));
        }
        if (options.Mode is OpenZlCompressionMode.Numeric or OpenZlCompressionMode.Auto)
        {
            int firstWidth = options.Mode == OpenZlCompressionMode.Numeric ? options.NumericWidth : 1;
            if (source.Length % firstWidth != 0)
                throw new ArgumentException("Input length must be divisible by NumericWidth.", nameof(source));

            int lastWidth = options.Mode == OpenZlCompressionMode.Numeric ? firstWidth : 8;
            for (int width = firstWidth; width <= lastWidth; width *= 2)
            {
                if (source.Length % width == 0)
                    AddNumeric(plans, source, width, options.Mode == OpenZlCompressionMode.Auto);
            }
        }
        return plans.Best;
    }

    private static void AddNumeric(PlanSelection plans, ReadOnlySpan<byte> source, int width, bool automatic)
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

        // At full width the payload is identical to Store, including after LZ4, with a larger header.
        if (!automatic || maximum < (1UL << (width * 8 - 1)))
            AddPacked(plans, source, width, maximum);
        if (source.IsEmpty) return;

        AddPacked(plans, source, width, deltaMax, delta: true);
        AddPacked(plans, source, width, zigzagMax, delta: true, zigzag: true);
        if (minimum != 0)
            AddPacked(plans, source, width, maximum - minimum, minimum);
    }

    private static ulong Zigzag(ulong delta, int width, ulong mask) =>
        ((delta << 1) ^ unchecked(0UL - (delta >> (width * 8 - 1)))) & mask;

    private static void AddPacked(PlanSelection plans, ReadOnlySpan<byte> source, int width, ulong maximum,
        ulong minimum = 0, bool delta = false, bool zigzag = false)
    {
        int count = source.Length / width - (delta ? 1 : 0);
        int bits = Math.Max(1, 64 - BitOperations.LeadingZeroCount(maximum));
        plans.Packed.Reset();
        Span<byte> data = plans.Packed.Append(checked((int)(((long)count * bits + 7) / 8)));
        ulong pending = 0;
        int pendingBits = 0;
        int written = 0;
        ulong mask = Bits.Mask(width);
        ulong first = delta ? Bits.Number(source[..width]) : 0;
        ulong previous = first;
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
            // Every value fits in bits. Emit full words and retain any high bits for the next word.
            pending |= packed << pendingBits;
            pendingBits += bits;
            if (pendingBits >= 64)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(data[written..], pending);
                written += 8;
                pendingBits -= 64;
                pending = pendingBits == 0 ? 0 : packed >> (bits - pendingBits);
            }
        }
        while (written < data.Length)
        {
            data[written++] = (byte)pending;
            pending >>= 8;
        }
        byte descriptor = (byte)((BitOperations.Log2((uint)width) << 6) | (bits - 1));
        int extra = (int)((long)data.Length * 8 / bits - count);
        var plan = new CompressionPlan(Width: width, Descriptor: descriptor, Extra: (byte)extra,
            BaseValue: delta ? first : minimum, Delta: delta, Zigzag: zigzag);
        plans.Consider(plans.Packed, plan);
        if (data.Length > 16)
        {
            Lz4Codec.Encode(data, plans.Compressed);
            if (plans.Compressed.Length + 4 < data.Length)
                plans.Consider(plans.Compressed, plan with { OuterCodec = 62, DecodedLength = data.Length });
        }
    }

    private static int WriteHeader(WireWriter writer, int sourceLength, in CompressionPlan plan, OpenZlOptions options)
    {
        Span<byte> word = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(word, FrameHeader.Magic + (uint)options.FormatVersion); writer.Write(word);
        ReadOnlySpan<char> comment = options.Comment;
        int commentLength = comment.IsEmpty ? 0 : Encoding.UTF8.GetByteCount(comment);
        if (commentLength > 10000 || (commentLength > 0 && options.FormatVersion < 22)) throw new ArgumentException("Invalid frame comment for the selected version.", nameof(options));
        writer.WriteByte((byte)((options.ContentChecksum ? 1 : 0) | (options.CompressedChecksum ? 2 : 0) | (commentLength > 0 ? 4 : 0)));
        writer.WriteByte(1); writer.Varint((ulong)sourceLength + 1);
        if (commentLength > 0)
        {
            writer.Varint((ulong)commentLength);
            Encoding.UTF8.GetBytes(comment, writer.Append(commentLength));
        }
        if (options.CompressedChecksum) writer.WriteByte((byte)XxHash3.Hash(writer.Written.Span));
        int blockStart = writer.Length;
        WriteBlockHeader(writer, plan, plan.Stored?.Length ?? sourceLength, options.FormatVersion);
        return blockStart;
    }

    private static int FrameLength(WireWriter header, in CompressionPlan plan, int sourceLength, OpenZlOptions options) =>
        checked(header.Length + (plan.Stored?.Length ?? sourceLength) + (options.ContentChecksum ? 4 : 0) +
                (options.CompressedChecksum ? 4 : 0) + 1);

    private static void WriteFrame(Span<byte> frame, ReadOnlySpan<byte> source, in CompressionPlan plan, WireWriter header, int blockStart, OpenZlOptions options)
    {
        // Hash and move the payload before writing the header because source may overlap frame.
        uint checksum = options.ContentChecksum ? (uint)XxHash3.Hash(source) : 0;
        ReadOnlySpan<byte> payload = plan.Stored is { } stored ? stored.Span : source;
        int headerLength = header.Length;
        payload.CopyTo(frame[headerLength..]);
        header.Written.Span.CopyTo(frame);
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

    internal static int BlockHeaderSize(in CompressionPlan plan, int payloadLength, int formatVersion) =>
        WriteBlockHeader(null, plan, payloadLength, formatVersion);

    private static int WriteBlockHeader(WireWriter? writer, in CompressionPlan plan, int payloadLength, int formatVersion)
    {
        // At most five nodes: optional LZ4, bitpack, zigzag, delta and numeric conversion.
        Span<int> codecs = stackalloc int[5];
        Span<int> sizes = stackalloc int[5];
        int count = 0;
        if (plan.OuterCodec != 0)
        {
            codecs[count] = plan.OuterCodec;
            sizes[count++] = BitOperations.Log2((uint)plan.DecodedLength) / 7 + 1;
        }

        if (plan.Width != 0)
        {
            codecs[count] = 28;
            sizes[count++] = plan.Extra == 0 ? 1 : 2;
            if (plan.Zigzag)
            {
                codecs[count] = 3;
                sizes[count++] = 0;
            }
            if (plan.Delta)
            {
                codecs[count] = 1;
                sizes[count++] = plan.Width;
            }
            else if (plan.BaseValue != 0)
            {
                codecs[count] = 35;
                sizes[count++] = plan.Width + 1;
            }
            codecs[count] = 9;
            sizes[count++] = 0;
        }

        int codecBits = formatVersion < 24 ? 6 : 7;
        int distanceBytes = (count * Bits.Width(count + 1) + 7) / 8;
        if (writer == null)
        {
            // Both counts and each nonempty node's header size fit in one varint byte.
            int size = 2 + BitOperations.Log2((uint)payloadLength) / 7 + 1;
            if (count > 0)
            {
                size += 4 + (count * codecBits + 7) / 8 + distanceBytes;
                for (int i = 0; i < count; i++)
                    if (sizes[i] != 0)
                        size += 1 + sizes[i];
            }
            return size;
        }

        int start = writer.Length;
        writer.Varint((ulong)count + 1);
        writer.Varint(1);
        if (count > 0)
        {
            writer.WriteByte(0); // one fixed input per node
            writer.Packed(codecs[..count], codecBits);
            byte flags = 0;
            for (int i = 0; i < count; i++)
                if (sizes[i] != 0)
                    flags |= (byte)(1 << i);
            writer.WriteByte(flags);
            for (int i = 0; i < count; i++)
                if (sizes[i] != 0)
                    writer.Varint((ulong)sizes[i] - 1);

            // No variable inputs, one regenerated stream per node and a linear chain.
            writer.Append(2 + distanceBytes).Clear();
        }
        writer.Varint((ulong)payloadLength);

        if (plan.OuterCodec != 0)
            writer.Varint((ulong)plan.DecodedLength);
        if (plan.Width == 0)
            return writer.Length - start;

        writer.WriteByte(plan.Descriptor);
        if (plan.Extra != 0)
            writer.WriteByte(plan.Extra);
        if (plan.Delta || plan.BaseValue != 0)
        {
            if (!plan.Delta)
                writer.WriteByte((byte)plan.Width);
            Bits.Number(writer.Append(plan.Width), plan.BaseValue);
        }
        return writer.Length - start;
    }
}
