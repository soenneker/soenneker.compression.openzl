using System;
using System.Buffers;
using System.IO;

namespace Soenneker.Compression.OpenZl.Internal;

internal static class FrameDecoder
{
    public static byte[] Decode(ReadOnlySpan<byte> source, out int consumed, OpenZlOptions options) =>
        DecodeCore(source, out consumed, options, default, false, out _)!;

    public static bool TryDecode(ReadOnlySpan<byte> source, Span<byte> destination, out int written, OpenZlOptions options)
    {
        byte[]? result = DecodeCore(source, out int consumed, options, destination, true, out int length);
        if (consumed != source.Length)
            throw new InvalidDataException("Trailing bytes after the OpenZL frame.");

        written = 0;
        if (length > destination.Length)
            return false;

        result?.AsSpan().CopyTo(destination);
        written = length;
        return true;
    }

    // A null result means a complete single block was validated and copied if it fit.
    // Other graphs keep their private output until all blocks and trailing bytes are checked.
    private static byte[]? DecodeCore(ReadOnlySpan<byte> source, out int consumed, OpenZlOptions options,
        Span<byte> destination, bool useDestination, out int outputSize)
    {
        var reader = new WireReader(source);
        FrameHeader info = FrameHeader.ReadSerial(ref reader, source);
        var budget = new DecodeBudget(options);
        // Keep the configured budget unchanged even if the final codec supplies the result directly.
        budget.Reserve(info.OutputSize);
        outputSize = (int)info.OutputSize;
        byte[]? output = null;
        int outputPosition = 0;
        // Six non-overlapping lanes for small graphs, reused for every block.
        const int laneSize = 16;
        Span<int> scratch = stackalloc int[6 * laneSize];
        Span<GraphNode> smallNodes = stackalloc GraphNode[laneSize];
        Span<bool> smallEdges = stackalloc bool[laneSize];
        while (true)
        {
            int blockStart = reader.Position;
            int encodedCount = reader.Size(options.MaxGraphSize);
            if (encodedCount == 0) break;
            int nodeCount = encodedCount - 1, storedCount = reader.Size(options.MaxGraphSize);
            if (nodeCount == 0 && storedCount == 1)
            {
                int length = reader.Size(options.MaxOutputBytes);
                budget.Reserve(length);
                ReadOnlySpan<byte> bytes = reader.Read(length);
                uint expected = ReadChecksums(ref reader, info, source, blockStart);
                if (length > outputSize - outputPosition)
                    throw new InvalidDataException("Decoded output dimensions mismatch.");
                if (info.ContentChecksum && (uint)XxHash3.Hash(bytes) != expected)
                    throw new InvalidDataException("OpenZL content checksum mismatch.");

                if (useDestination && output == null && length == outputSize && reader.Remaining == 1 && source[^1] == 0)
                {
                    bytes.TryCopyTo(destination);
                    consumed = source.Length;
                    return null;
                }

                output ??= new byte[outputSize];
                bytes.CopyTo(output.AsSpan(outputPosition));
                outputPosition += length;
                continue;
            }

            Span<int> custom = nodeCount <= laneSize ? scratch[..nodeCount] : new int[nodeCount];
            reader.Packed(custom, 1);
            int standardCount = custom.Count(0);
            Span<int> ids = custom[..standardCount];
            reader.Packed(ids, info.FormatVersion < 24 ? 6 : 7);
            if (standardCount != nodeCount)
                throw new NotSupportedException($"Custom OpenZL codec {reader.Size()} requires an application decoder.");
            Span<int> headerSizes = nodeCount <= laneSize ? scratch.Slice(laneSize, nodeCount) : new int[nodeCount];
            ReadLane(ref reader, headerSizes, 0, 1, options.MaxGraphSize);
            Span<int> variableInputs = nodeCount <= laneSize ? scratch.Slice(2 * laneSize, nodeCount) : new int[nodeCount];
            ReadLane(ref reader, variableInputs, 0, 1, options.MaxGraphSize);
            Span<int> outputCounts = nodeCount <= laneSize ? scratch.Slice(3 * laneSize, nodeCount) : new int[nodeCount];
            ReadLane(ref reader, outputCounts, 1, 2, options.MaxGraphSize);
            long totalRegens = 0; foreach (int count in outputCounts) totalRegens += count;
            if (totalRegens + storedCount > options.MaxGraphSize) throw new InvalidDataException("OpenZL graph exceeds configured limits.");
            int streamCount = (int)totalRegens + storedCount;
            Span<int> distances = totalRegens <= laneSize ? scratch.Slice(4 * laneSize, (int)totalRegens) : new int[(int)totalRegens];
            reader.Packed(distances, Bits.Width(streamCount));
            Span<int> storedSizes = storedCount <= laneSize ? scratch.Slice(5 * laneSize, storedCount) : new int[storedCount];
            for (int i = 0; i < storedCount; i++) storedSizes[i] = reader.Size(options.MaxOutputBytes);
            Span<GraphNode> nodes = nodeCount <= laneSize ? smallNodes[..nodeCount] : new GraphNode[nodeCount];
            Span<bool> regenerated = streamCount <= laneSize ? smallEdges[..streamCount] : new bool[streamCount];
            regenerated.Clear();
            int inputStart = 0, distanceIndex = 0;
            for (int i = 0; i < nodeCount; i++)
            {
                int fixedInputs = CodecDecoder.FixedInputs(ids[i]);
                if (variableInputs[i] != 0 && ids[i] is not (4 or 40 or 41 or 47 or 48)) throw new InvalidDataException("Variable inputs on a fixed-arity codec.");
                int inputCount = checked(fixedInputs + variableInputs[i]);
                int inputEnd = checked(inputStart + inputCount);
                if (inputEnd > streamCount) throw new InvalidDataException("Graph input exceeds stream count.");
                var node = new GraphNode(ids[i], reader.Position, headerSizes[i], inputCount, outputCounts[i], inputStart, distanceIndex);
                reader.Read(node.HeaderLength);
                for (int j = 0; j < node.OutputCount; j++)
                {
                    int target = checked(inputEnd + distances[distanceIndex]);
                    if (target >= streamCount || regenerated[target]) throw new InvalidDataException("Invalid graph edge.");
                    regenerated[target] = true;
                    // Replace each consumed distance with its validated absolute stream index.
                    distances[distanceIndex++] = target;
                }
                inputStart = inputEnd; nodes[i] = node;
            }
            if (inputStart != streamCount - 1) throw new InvalidDataException("Graph does not terminate in one output.");
            // Only bypass the general graph when this is the entire frame, including its terminator.
            if (output == null && storedCount == 1 && source[^1] == 0 &&
                reader.Remaining - storedSizes[0] == 1 + (info.ContentChecksum ? 4 : 0) + (info.CompressedChecksum ? 4 : 0) &&
                IsLinearBlock(nodes, ids, source))
            {
                budget.Reserve(storedSizes[0]);
                ReadOnlySpan<byte> payload = reader.Read(storedSizes[0]);
                uint expected = ReadChecksums(ref reader, info, source, blockStart);
                byte[]? decoded = DecodeLinear(nodes, source, payload, budget, outputSize, info.ContentChecksum, expected, destination, useDestination);
                consumed = source.Length;
                return decoded;
            }

            var streams = new CodecStream[streamCount]; int storedIndex = 0;
            for (int i = 0; i < streamCount; i++)
            {
                if (regenerated[i]) continue;
                if (storedIndex >= storedCount) throw new InvalidDataException("Missing stored stream.");
                byte[] data = budget.Allocate(storedSizes[storedIndex++]); reader.Read(data.Length).CopyTo(data);
                streams[i] = new(data);
            }
            if (storedIndex != storedCount) throw new InvalidDataException("Unused stored stream.");
            uint contentHash = ReadChecksums(ref reader, info, source, blockStart);
            foreach (var node in nodes)
            {
                Span<CodecStream> inputs = streams.AsSpan(node.InputStart, node.InputCount);
                foreach (CodecStream input in inputs)
                    if (input is null) throw new InvalidDataException("Graph input has no producer.");

                CodecStream[] results = CodecDecoder.Decode(node, source.Slice(node.HeaderStart, node.HeaderLength), inputs, ref budget);
                inputs.Clear();
                if (results.Length != node.OutputCount) throw new InvalidDataException("Codec output arity mismatch.");
                for (int i = 0; i < results.Length; i++) streams[distances[node.OutputStart + i]] = results[i];
            }
            CodecStream result = streams[^1] ?? throw new InvalidDataException("Missing decoded output.");
            if (result.Type != OpenZlDataType.Serial || result.Data.Length > outputSize - outputPosition) throw new InvalidDataException("Decoded output dimensions mismatch.");
            if (info.ContentChecksum && (uint)XxHash3.Hash(result.Data) != contentHash) throw new InvalidDataException("OpenZL content checksum mismatch.");
            if (output is null && result.Data.Length == outputSize)
                output = result.Data;
            else
            {
                output ??= new byte[outputSize];
                result.Data.CopyTo(output, outputPosition);
            }
            outputPosition += result.Data.Length;
        }
        if (outputPosition != outputSize) throw new InvalidDataException("OpenZL output size mismatch.");
        consumed = reader.Position;
        return output ?? [];
    }

    private static bool IsLinearBlock(ReadOnlySpan<GraphNode> nodes, ReadOnlySpan<int> ids, ReadOnlySpan<byte> source)
    {
        if (nodes.Length == 1)
            return nodes[0].OutputCount == 1 && ids[0] is 44 or 62;

        if (ids is [62, ..])
        {
            ids = ids[1..];
            nodes = nodes[1..];
        }

        if (ids is not ([28, 9] or [28, 1, 9] or [28, 3, 1, 9] or [28, 35, 9]))
            return false;

        // Each supported codec takes one input. Graph validation already established a single
        // terminal stream and unique forward edges, so every output goes to the next node.
        if (nodes[0].HeaderLength is not (1 or 2) || nodes[^1].HeaderLength != 0)
            return false;
        int width = 1 << (source[nodes[0].HeaderStart] >> 6);
        return ids[^2] switch
        {
            1 => nodes[^2].HeaderLength == width && (ids.Length != 4 || nodes[1].HeaderLength == 0),
            35 => nodes[1].HeaderLength == width + 1 && source[nodes[1].HeaderStart] == width,
            _ => true
        };
    }

    private static byte[]? DecodeLinear(ReadOnlySpan<GraphNode> nodes, ReadOnlySpan<byte> source, ReadOnlySpan<byte> payload,
        DecodeBudget budget, int outputSize, bool checkContent, uint expected, Span<byte> destination, bool useDestination)
    {
        var first = nodes[0];
        var header = new WireReader(source.Slice(first.HeaderStart, first.HeaderLength));
        int size;
        if (first.Codec == 44)
        {
            if (payload.Length != 1) throw new InvalidDataException("Invalid codec input.");
            ulong copies = header.Varint();
            header.End();
            if (copies > int.MaxValue) throw new InvalidDataException("Invalid codec input.");
            size = (int)copies;
            budget.Reserve(size);
        }
        else if (first.Codec == 62)
        {
            size = header.Size();
            header.End();
            budget.Reserve(size);
        }
        else
            size = 0;

        byte[]? intermediate = null;
        byte[]? rented = null;
        try
        {
            if (first.Codec == 62 && nodes.Length > 1)
            {
                intermediate = ArrayPool<byte>.Shared.Rent(size);
                Span<byte> packed = intermediate.AsSpan(0, size);
                Lz4Codec.Decode(payload, packed);
                payload = packed;
                nodes = nodes[1..];
            }

            int bits = 0, width = 0;
            bool delta = false, zigzag = false;
            ulong initial = 0;
            if (nodes[0].Codec == 28)
            {
                var descriptor = source.Slice(nodes[0].HeaderStart, nodes[0].HeaderLength);
                long count = CodecDecoder.PackedCount(descriptor, payload.Length, 28, out bits, out width);
                // Preserve cumulative limits for all intermediate streams, even the fused ones.
                budget.Reserve(count * width);
                zigzag = nodes[1].Codec == 3;
                if (zigzag)
                    budget.Reserve(count * width);
                GraphNode transform = nodes[^2];
                delta = transform.Codec == 1;
                if (delta || transform.Codec == 35)
                {
                    if (delta)
                        count++;
                    initial = Bits.Number(source.Slice(transform.HeaderStart + (delta ? 0 : 1), width));
                    budget.Reserve(count * width);
                }
                size = checked((int)(count * width));
            }

            if (useDestination && !checkContent && nodes[0].Codec == 44 && size == outputSize)
            {
                if (size <= destination.Length)
                    destination[..size].Fill(payload[0]);
                return null;
            }

            byte[]? result = useDestination ? null : GC.AllocateUninitializedArray<byte>(size);
            Span<byte> data = result != null ? result : size <= 1024 ? stackalloc byte[size] :
                (rented = ArrayPool<byte>.Shared.Rent(size)).AsSpan(0, size);
            if (nodes[0].Codec == 44)
                data.Fill(payload[0]);
            else if (nodes[0].Codec == 62)
                Lz4Codec.Decode(payload, data);
            else
                CodecDecoder.UnpackNumeric(payload, data, bits, width, delta, zigzag, initial);

            if (size > outputSize)
                throw new InvalidDataException("Decoded output dimensions mismatch.");
            if (checkContent && (uint)XxHash3.Hash(data) != expected)
                throw new InvalidDataException("OpenZL content checksum mismatch.");
            if (size != outputSize)
                throw new InvalidDataException("OpenZL output size mismatch.");

            if (useDestination)
                data.TryCopyTo(destination);
            return result;
        }
        finally
        {
            if (intermediate != null)
                ArrayPool<byte>.Shared.Return(intermediate);
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static uint ReadChecksums(ref WireReader reader, FrameHeader info, ReadOnlySpan<byte> source, int blockStart)
    {
        uint contentHash = info.ContentChecksum ? reader.UInt32() : 0;
        if (info.CompressedChecksum)
        {
            uint actual = (uint)XxHash3.Hash(source.Slice(blockStart, reader.Position - blockStart));
            if (reader.UInt32() != actual) throw new InvalidDataException("OpenZL compressed checksum mismatch.");
        }
        return contentHash;
    }

    private static void ReadLane(ref WireReader reader, scoped Span<int> values, int zero, int bias, int limit)
    {
        reader.Packed(values, 1);
        for (int i = 0; i < values.Length; i++) values[i] = values[i] == 0 ? zero : checked(reader.Size(limit - bias) + bias);
    }
}
