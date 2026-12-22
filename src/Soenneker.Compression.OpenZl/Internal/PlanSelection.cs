using System;

namespace Soenneker.Compression.OpenZl.Internal;

internal sealed class PlanSelection : IDisposable
{
    // The encoder is synchronous. Cache one idle set of writers per thread, never their buffers.
    [ThreadStatic]
    private static PlanSelection? _cached;

    private int _sourceLength;
    private int _formatVersion;
    private long _bestLength;

    private PlanSelection() { }

    public static PlanSelection Rent(int sourceLength, int formatVersion)
    {
        PlanSelection plans = _cached ?? new PlanSelection();
        _cached = null;
        plans._sourceLength = sourceLength;
        plans._formatVersion = formatVersion;
        plans._bestLength = long.MaxValue;
        return plans;
    }

    public CompressionPlan Best { get; private set; } = CompressionPlan.Store;

    private readonly WireWriter _winner = new();
    public WireWriter Header { get; } = new();
    public WireWriter Packed { get; } = new();
    public WireWriter Compressed { get; } = new();

    public void Consider(WireWriter? payload, CompressionPlan plan)
    {
        int payloadLength = payload?.Length ?? _sourceLength;
        if (payloadLength >= _bestLength)
            return;

        long length = (long)payloadLength + FrameEncoder.BlockHeaderSize(plan, payloadLength, _formatVersion);
        if (length < _bestLength)
        {
            _bestLength = length;
            // Transfer ownership so the next candidate cannot overwrite the winning bytes.
            if (payload != null)
            {
                plan = plan with { Stored = payload.Written };
                payload.Swap(_winner);
            }
            Best = plan;
        }
    }

    public void Dispose()
    {
        Best = default;
        Header.Dispose();
        _winner.Dispose();
        Packed.Dispose();
        Compressed.Dispose();
        _cached = this;
    }
}
