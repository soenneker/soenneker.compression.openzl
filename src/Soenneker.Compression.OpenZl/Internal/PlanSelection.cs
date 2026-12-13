using System;
using System.Collections.Generic;

namespace Soenneker.Compression.OpenZl.Internal;

internal sealed class PlanSelection(WireWriter header, int sourceLength, int formatVersion) : IDisposable
{
    private long _bestLength = long.MaxValue;
    public CompressionPlan Best { get; private set; } = CompressionPlan.Store;

    private readonly WireWriter _winner = new();
    public WireWriter Packed { get; } = new();
    public WireWriter Compressed { get; } = new();

    public void Consider(WireWriter? payload, List<GraphNode> nodes)
    {
        CompressionPlan plan = payload is null ? CompressionPlan.Store : new(payload.Written, nodes);
        int payloadLength = plan.Stored?.Length ?? sourceLength;
        if (payloadLength >= _bestLength)
            return;

        header.Reset();
        FrameEncoder.WriteBlockHeader(header, plan, sourceLength, formatVersion);
        long length = (long)header.Length + payloadLength;
        if (length < _bestLength)
        {
            _bestLength = length;
            // Transfer ownership so the next candidate cannot overwrite the winning bytes.
            payload?.Swap(_winner);
            Best = plan;
        }
    }

    public void Dispose()
    {
        _winner.Dispose();
        Packed.Dispose();
        Compressed.Dispose();
    }
}
