namespace Soenneker.Compression.OpenZl.Internal;

internal sealed class PlanSelection(WireWriter header, int sourceLength, int formatVersion)
{
    private long _bestLength = long.MaxValue;
    public CompressionPlan Best { get; private set; } = CompressionPlan.Store;

    public void Consider(CompressionPlan plan)
    {
        int payloadLength = plan.Stored?.Length ?? sourceLength;
        if (payloadLength >= _bestLength)
            return;

        header.SetLength(0);
        FrameEncoder.WriteBlockHeader(header, plan, sourceLength, formatVersion);
        long length = header.Length + payloadLength;
        if (length < _bestLength)
        {
            _bestLength = length;
            Best = plan;
        }
    }
}
