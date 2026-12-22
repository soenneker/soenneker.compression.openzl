namespace Soenneker.Compression.OpenZl.Internal;

internal readonly record struct GraphNode(int Codec, int HeaderStart, int HeaderLength, int InputCount, int OutputCount, int InputStart, int OutputStart);
