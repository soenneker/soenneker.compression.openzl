using System;

namespace Soenneker.Compression.OpenZl.Internal;

// A candidate only needs the parameters of the linear graph this encoder can produce.
// Keep the first value for delta coding or the minimum for offset coding in BaseValue.
internal readonly record struct CompressionPlan(
    ReadOnlyMemory<byte>? Stored = null,
    int OuterCodec = 0,
    int DecodedLength = 0,
    int Width = 0,
    byte Descriptor = 0,
    byte Extra = 0,
    ulong BaseValue = 0,
    bool Delta = false,
    bool Zigzag = false)
{
    internal static readonly CompressionPlan Store = default;
}
