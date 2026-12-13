using System;
using System.Collections.Generic;

namespace Soenneker.Compression.OpenZl.Internal;

internal sealed record CompressionPlan(ReadOnlyMemory<byte>? Stored, List<GraphNode> Nodes)
{
    internal static readonly CompressionPlan Store = new(null, []);
}
