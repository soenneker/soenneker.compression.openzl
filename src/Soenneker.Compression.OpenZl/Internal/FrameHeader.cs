using System;
using System.IO;
using System.Text;

namespace Soenneker.Compression.OpenZl.Internal;

internal readonly record struct FrameHeader(int FormatVersion, bool ContentChecksum, bool CompressedChecksum, long OutputSize)
{
    public const uint Magic = 0xD7B1A5C0;
    public static OpenZlFrameInfo Read(ref WireReader reader, ReadOnlySpan<byte> source)
    {
        ReadCore(ref reader, source, true, out OpenZlFrameInfo? info);
        return info!;
    }

    public static FrameHeader ReadSerial(ref WireReader reader, ReadOnlySpan<byte> source) =>
        ReadCore(ref reader, source, false, out _);

    private static FrameHeader ReadCore(ref WireReader reader, ReadOnlySpan<byte> source, bool includeMetadata, out OpenZlFrameInfo? info)
    {
        uint magic = reader.UInt32();
        if (magic < Magic || magic > Magic + 63) throw new InvalidDataException("Not an OpenZL frame.");
        int version = (int)(magic - Magic);
        if (version is < 21 or > 27) throw new NotSupportedException($"OpenZL format version {version} is not supported; expected 21–27.");
        byte flags = reader.Byte();
        if ((flags & (version >= 25 ? 0xf0 : 0xf8)) != 0) throw new InvalidDataException("Reserved frame flags are set.");
        if ((flags & 8) != 0) throw new NotSupportedException("Dictionary bundles are not supported.");
        int token = reader.Byte(), count = token & 15;
        if (count == 15) count = (reader.Byte() << 4) + (token >> 4) + 15;
        if (count is < 1 or > 2048) throw new InvalidDataException("Invalid output count.");
        OpenZlDataType[]? types = null;
        long?[]? sizes = null;
        long outputSize;
        if (!includeMetadata && count == 1 && ((token >> 4) & 3) == (int)OpenZlDataType.Serial)
        {
            outputSize = ReadSize(ref reader);
        }
        else
        {
            types = new OpenZlDataType[count];
            int done = 0;
            if ((token & 15) != 15)
                for (; done < Math.Min(count, 2); done++) types[done] = (OpenZlDataType)((token >> (4 + done * 2)) & 3);
            if (done < count)
            {
                Span<int> packed = count - done <= 16 ? stackalloc int[count - done] : new int[count - done];
                reader.Packed(packed, 2);
                for (int i = 0; i < packed.Length; i++) types[done + i] = (OpenZlDataType)packed[i];
            }
            sizes = new long?[count];
            for (int i = 0; i < count; i++)
                sizes[i] = ReadSize(ref reader);
            for (int i = 0; i < count; i++) if (types[i] == OpenZlDataType.String) reader.Varint();
            outputSize = sizes[0]!.Value;
        }
        string? comment = null;
        if ((flags & 4) != 0)
        {
            if (version < 22) throw new InvalidDataException("Comments require version 22.");
            int size = reader.Size(10000);
            if (size == 0) throw new InvalidDataException("Empty comment with comment flag set.");
            ReadOnlySpan<byte> bytes = reader.Read(size);
            if (includeMetadata)
                comment = Encoding.UTF8.GetString(bytes);
        }
        if ((flags & 2) != 0)
        {
            byte hash = (byte)XxHash3.Hash(source[..reader.Position]);
            if (reader.Byte() != hash) throw new InvalidDataException("OpenZL header checksum mismatch.");
        }
        if (!includeMetadata && types != null)
            throw new NotSupportedException("The byte-buffer API requires one serial output.");

        var header = new FrameHeader(version, (flags & 1) != 0, (flags & 2) != 0, outputSize);
        info = includeMetadata
            ? new OpenZlFrameInfo(version, reader.Position, Array.AsReadOnly(types!), Array.AsReadOnly(sizes!), header.ContentChecksum, header.CompressedChecksum, comment)
            : null;
        return header;
    }

    private static long ReadSize(ref WireReader reader)
    {
        ulong size = reader.Varint();
        if (size == 0) throw new NotSupportedException("Frames with unknown output sizes are not supported by this format implementation.");
        if (size - 1 > long.MaxValue) throw new InvalidDataException("Output size overflow.");
        return (long)(size - 1);
    }
}
