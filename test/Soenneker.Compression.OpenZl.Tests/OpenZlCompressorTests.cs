using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Soenneker.Compression.OpenZl.Tests;

public sealed class OpenZlCompressorTests
{
    [Test]
    [Arguments(OpenZlCompressionMode.Auto)]
    [Arguments(OpenZlCompressionMode.Store)]
    [Arguments(OpenZlCompressionMode.Lz4)]
    [Arguments(OpenZlCompressionMode.Numeric)]
    public async Task TryDecompress_accepts_overlap_and_leaves_failed_destinations_untouched(OpenZlCompressionMode mode)
    {
        var compressor = new OpenZlCompressor();
        var input = new byte[4096];
        if (mode != OpenZlCompressionMode.Auto)
            for (int i = 0; i < input.Length; i++)
                input[i] = (byte)(i / 4);

        byte[] frame = compressor.Compress(input, new OpenZlOptions { Mode = mode, Comment = "test", CompressedChecksum = false });
        var buffer = new byte[Math.Max(frame.Length, input.Length)];
        frame.CopyTo(buffer, 0);
        await Assert.That(compressor.TryDecompress(buffer.AsSpan(0, frame.Length), buffer, out int written)).IsTrue();
        await Assert.That(written).IsEqualTo(input.Length);
        await Assert.That(buffer.AsSpan(0, written).SequenceEqual(input)).IsTrue();

        Array.Fill(buffer, (byte)0xA5);
        await Assert.That(compressor.TryDecompress(frame, buffer.AsSpan(0, input.Length - 1), out written)).IsFalse();
        await Assert.That(written).IsEqualTo(0);
        await Assert.That(buffer.AsSpan().IndexOfAnyExcept((byte)0xA5)).IsEqualTo(-1);

        byte[] trailing = [.. frame, 0];
        frame[^2] ^= 1; // Corrupt the content checksum.
        foreach (byte[] invalid in new[] { frame, trailing })
        {
            try
            {
                compressor.TryDecompress(invalid, buffer, out _);
                throw new Exception("Invalid frame was accepted.");
            }
            catch (InvalidDataException)
            {
                await Assert.That(buffer.AsSpan().IndexOfAnyExcept((byte)0xA5)).IsEqualTo(-1);
            }
        }
    }

    [Test]
    public async Task Numeric_frames_preserve_the_full_utf8_comment_and_multibyte_values()
    {
        var compressor = new OpenZlCompressor();
        string comment = new string('\u20ac', 3333) + "!";
        var options = new OpenZlOptions { Comment = comment, Mode = OpenZlCompressionMode.Numeric, NumericWidth = 8 };
        var source = new byte[8192];
        for (int i = 0; i < source.Length; i += 8)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(source.AsSpan(i), ulong.MaxValue - (ulong)(i % 136));

        byte[] frame = compressor.Compress(source, options);
        await Assert.That(compressor.GetFrameInfo(frame).Comment).IsEqualTo(comment);
        await Assert.That(compressor.Decompress(frame).AsSpan().SequenceEqual(source)).IsTrue();

        var output = new byte[frame.Length];
        await Assert.That(compressor.TryCompress(source, output, out int written, options)).IsTrue();
        await Assert.That(written).IsEqualTo(frame.Length);
        await Assert.That(output.AsSpan().SequenceEqual(frame)).IsTrue();
    }

    [Test]
    public async Task Decode_reuses_graph_storage_across_small_and_large_blocks()
    {
        // Three chains of 2, 18 and 4 alternating serial-to-numeric and numeric-to-serial nodes.
        byte[] frame = Convert.FromHexString(
            "DBA5B1D70001070301008A0401000000000200020013010000008A8422A14828128A8422A14828128A045555010000000000" +
            "000000000000000000000000000000000000000000000200000000000000000012000501008A84220105000000000000020000040000");

        byte[] decoded = new OpenZlCompressor().Decompress(frame);
        await Assert.That(Convert.ToHexString(decoded)).IsEqualTo("020012000400");
    }

    [Test]
    public async Task Lz4_round_trips_across_match_table_boundaries()
    {
        var compressor = new OpenZlCompressor();
        var options = new OpenZlOptions { Mode = OpenZlCompressionMode.Lz4 };
        var random = new Random(741);
        foreach (int length in new[] { 127, 128, 129, 255, 256, 257, 511, 512, 513 })
        {
            var input = new byte[length];
            random.NextBytes(input);
            input.AsSpan(0, 24).CopyTo(input.AsSpan(length - 32));
            byte[] encoded = compressor.Compress(input, options);
            await Assert.That(compressor.Decompress(encoded).AsSpan().SequenceEqual(input)).IsTrue();
        }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(4)]
    [Arguments(8)]
    public async Task Numeric_round_trip_handles_wrapping_deltas(int width)
    {
        var compressor = new OpenZlCompressor();
        var options = new OpenZlOptions { Mode = OpenZlCompressionMode.Numeric, NumericWidth = width };
        var random = new Random(817);
        foreach (int count in new[] { 1, 2, 31, 1024 })
        {
            var input = new byte[count * width];
            random.NextBytes(input);
            byte[] encoded = compressor.Compress(input, options);
            await Assert.That(compressor.Decompress(encoded).AsSpan().SequenceEqual(input)).IsTrue();
        }
    }

    [Test]
    [Arguments(OpenZlCompressionMode.Auto, "91E5EE82565AD3A33080CA6A3C3BF5D586EF58C63C81599CBC08514040447293")]
    [Arguments(OpenZlCompressionMode.Lz4, "25C111373C11CAAA80810F6A8F885D644A38E8A16C4F8C3373BD87B62B2A25E2")]
    [Arguments(OpenZlCompressionMode.Numeric, "F7A1ACC39D9749AB4A1D2E751430E66FAB229C149C41BFD3CF1CD090BE0D5369")]
    [Arguments(OpenZlCompressionMode.Store, "83DB9CA927270295C5F3D0D4876A111B71FE09C9F4C78DCEA98CA9F87035E640")]
    public async Task Encoded_frames_remain_byte_compatible(OpenZlCompressionMode mode, string expectedHash)
    {
        var input = new byte[512];
        for (int i = 0; i < input.Length; i++)
            input[i] = (byte)(i / 8);

        var compressor = new OpenZlCompressor();
        byte[] encoded = compressor.Compress(input, new OpenZlOptions { Mode = mode });
        await Assert.That(Convert.ToHexString(SHA256.HashData(encoded))).IsEqualTo(expectedHash);
        await Assert.That(compressor.Decompress(encoded).AsSpan().SequenceEqual(input)).IsTrue();
    }
}
