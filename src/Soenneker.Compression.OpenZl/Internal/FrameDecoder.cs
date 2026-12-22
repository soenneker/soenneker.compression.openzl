using System;
using System.IO;

namespace Soenneker.Compression.OpenZl.Internal;

internal static class FrameDecoder
{
    public static byte[] Decode(ReadOnlySpan<byte> source, out int consumed, OpenZlOptions options)
    {
        var reader = new WireReader(source);
        OpenZlFrameInfo info = FrameHeader.Read(ref reader, source);
        if (info.OutputTypes.Count != 1 || info.OutputTypes[0] != OpenZlDataType.Serial)
            throw new NotSupportedException("The byte-buffer API requires one serial output.");
        long outputSize = info.OutputSizes[0]!.Value;
        var budget = new DecodeBudget(options);
        // Keep the configured budget unchanged even if the final codec supplies the result directly.
        budget.Reserve(outputSize);
        byte[]? output = null;
        int outputPosition = 0;
        // Six non-overlapping lanes for small graphs, reused for every block.
        const int laneSize = 16;
        Span<int> scratch = stackalloc int[6 * laneSize];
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

                output ??= new byte[(int)outputSize];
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
            GraphNode[] nodes = new GraphNode[nodeCount];
            bool[] regenerated = new bool[streamCount];
            int inputStart = 0, distanceIndex = 0;
            for (int i = 0; i < nodeCount; i++)
            {
                int fixedInputs = CodecDecoder.FixedInputs(ids[i]);
                if (variableInputs[i] != 0 && ids[i] is not (4 or 40 or 41 or 47 or 48)) throw new InvalidDataException("Variable inputs on a fixed-arity codec.");
                int inputCount = checked(fixedInputs + variableInputs[i]);
                int inputEnd = checked(inputStart + inputCount);
                if (inputEnd > streamCount) throw new InvalidDataException("Graph input exceeds stream count.");
                var node = new GraphNode(ids[i], reader.Read(headerSizes[i]).ToArray(), inputCount, outputCounts[i]) { InputStart = inputStart, OutputStart = distanceIndex };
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

                CodecStream[] results = CodecDecoder.Decode(node, inputs, budget);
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
                output ??= new byte[(int)outputSize];
                result.Data.CopyTo(output, outputPosition);
            }
            outputPosition += result.Data.Length;
        }
        if (outputPosition != outputSize) throw new InvalidDataException("OpenZL output size mismatch.");
        consumed = reader.Position;
        return output ?? [];
    }

    private static uint ReadChecksums(ref WireReader reader, OpenZlFrameInfo info, ReadOnlySpan<byte> source, int blockStart)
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
