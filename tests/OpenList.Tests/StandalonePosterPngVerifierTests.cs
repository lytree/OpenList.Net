using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using OpenList.Infrastructure.Services;

namespace OpenList.Tests;

public sealed class StandalonePosterPngVerifierTests
{
    private static readonly byte[] Signature = [137,80,78,71,13,10,26,10];

    // Independent fixture writer; no production parser/CRC/Adler helper calls.
    private static byte[] Chunk(string name, byte[] payload)
    {
        byte[] type = System.Text.Encoding.ASCII.GetBytes(name);
        byte[] bytes = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)payload.Length);
        type.CopyTo(bytes, 4); payload.CopyTo(bytes, 8);
        uint crc = 0xffffffff;
        foreach (byte b in type.Concat(payload))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320U : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8 + payload.Length), crc ^ 0xffffffff);
        return bytes;
    }

    private static byte[] Header(int width, int height, byte color = 2, byte depth = 8, byte interlace = 0)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)height);
        header[8] = depth; header[9] = color; header[12] = interlace;
        return header;
    }

    private static byte[] Png(int width, int height, byte[] zlib, byte color = 2, bool split = false, params byte[][] extra)
    {
        using var png = new MemoryStream();
        png.Write(Signature); png.Write(Chunk("IHDR", Header(width, height, color)));
        foreach (var chunk in extra) png.Write(chunk);
        if (split) { png.Write(Chunk("IDAT", zlib[..(zlib.Length / 2)])); png.Write(Chunk("IDAT", zlib[(zlib.Length / 2)..])); }
        else png.Write(Chunk("IDAT", zlib));
        png.Write(Chunk("IEND", []));
        return png.ToArray();
    }

    private static byte[] Zlib(byte[] bytes)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(bytes);
        return ms.ToArray();
    }

    internal static byte[] SyntheticRgbPoster() => Png(1, 1, Zlib([0, 1, 2, 3]), split: true);

    private static byte[] Wrap(byte[] deflate, byte[] uncompressed)
    {
        uint a = 1, b = 0;
        foreach (byte value in uncompressed) { a = (a + value) % 65521; b = (b + a) % 65521; }
        var result = new byte[deflate.Length + 6];
        result[0] = 0x78; result[1] = 0x01;
        deflate.CopyTo(result, 2);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(result.Length - 4), (b << 16) | a);
        return result;
    }

    private static byte[] Stored(byte[] raw)
    {
        var block = new byte[5 + raw.Length];
        block[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(1), checked((ushort)raw.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(3), unchecked((ushort)~raw.Length));
        raw.CopyTo(block, 5);
        return Wrap(block, raw);
    }

    private sealed class BitWriter
    {
        private readonly List<byte> data = [];
        private int position;
        internal void Bits(int value, int count)
        {
            for (int i = 0; i < count; i++, position++)
            {
                if ((position & 7) == 0) data.Add(0);
                if (((value >> i) & 1) != 0) data[^1] |= (byte)(1 << (position & 7));
            }
        }
        internal void Code(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--) Bits((value >> i) & 1, 1);
        }
        internal byte[] ToArray() => data.ToArray();
    }

    private static void FixedCode(BitWriter bits, int symbol)
    {
        if (symbol <= 143) bits.Code(0x30 + symbol, 8);
        else if (symbol <= 255) bits.Code(0x190 + symbol - 144, 9);
        else if (symbol <= 279) bits.Code(symbol - 256, 7);
        else bits.Code(0xc0 + symbol - 280, 8);
    }

    private static byte[] FixedOverlap()
    {
        var bits = new BitWriter();
        bits.Bits(1, 1); bits.Bits(1, 2);
        FixedCode(bits, 0);
        FixedCode(bits, 265); bits.Bits(1, 1); // length 12
        bits.Code(0, 5); // distance 1, overlapping prior output
        FixedCode(bits, 256);
        return Wrap(bits.ToArray(), new byte[13]);
    }

    private static byte[] DynamicBlack()
    {
        var bits = new BitWriter();
        bits.Bits(1, 1); bits.Bits(2, 2);
        bits.Bits(0, 5); bits.Bits(0, 5); bits.Bits(14, 4); // 257 literals, 1 distance, 18 code lengths
        int[] order = [16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1];
        foreach (int symbol in order) bits.Bits(symbol == 18 ? 1 : symbol is 0 or 1 ? 2 : 0, 3);
        // code-length alphabet: 18 -> 0, 0 -> 10, 1 -> 11.
        bits.Code(3, 2);
        bits.Code(0, 1); bits.Bits(127, 7); // 138 zero lengths
        bits.Code(0, 1); bits.Bits(106, 7); // 117 zero lengths
        bits.Code(3, 2); bits.Code(2, 2); // EOB length 1, empty distance
        // literal 0 -> 0, EOB -> 1. Four bytes black RGB row.
        bits.Bits(0, 4); bits.Code(1, 1);
        return Wrap(bits.ToArray(), new byte[4]);
    }

    private static int Predictor(int filter, int left, int up, int upper)
    {
        int p = left + up - upper;
        return filter switch
        {
            0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2,
            _ => Math.Abs(p - left) <= Math.Abs(p - up) && Math.Abs(p - left) <= Math.Abs(p - upper) ? left :
                 Math.Abs(p - up) <= Math.Abs(p - upper) ? up : upper
        };
    }

    private static byte[] Filtered(byte[] pixels, int width, int height, int channels)
    {
        int stride = width * channels;
        var rows = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int kind = y % 5, line = y * stride;
            rows[y * (stride + 1)] = (byte)kind;
            for (int x = 0; x < stride; x++)
            {
                int left = x >= channels ? pixels[line + x - channels] : 0;
                int up = y > 0 ? pixels[line + x - stride] : 0;
                int upper = y > 0 && x >= channels ? pixels[line + x - stride - channels] : 0;
                rows[y * (stride + 1) + 1 + x] = unchecked((byte)(pixels[line + x] - Predictor(kind, left, up, upper)));
            }
        }
        return rows;
    }

    // Independently decode only the clean emitted container with the BCL,
    // compare every pixel, and confirm the saved/source digest bytes exactly.
    private static byte[] CanonicalPixels(StandalonePosterPngResult result)
    {
        byte[] png = result.CanonicalBytes;
        int firstSize = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(8));
        if (firstSize != 13 || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) || !png.AsSpan(37, 4).SequenceEqual("IDAT"u8))
            throw new InvalidOperationException("Not the canonical three-chunk container.");
        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(33));
        int end = 41 + length + 4;
        if (end + 12 != png.Length || !png.AsSpan(end + 4, 4).SequenceEqual("IEND"u8)) throw new InvalidOperationException();
        using var compressed = new MemoryStream(png, 41, length, false);
        using var z = new ZLibStream(compressed, CompressionMode.Decompress);
        int stride = result.Width * result.Channels;
        var pixels = new byte[stride * result.Height];
        for (int y = 0; y < result.Height; y++)
        {
            if (z.ReadByte() != 0) throw new InvalidOperationException("Noncanonical filter.");
            z.ReadExactly(pixels.AsSpan(y * stride, stride));
        }
        if (z.ReadByte() != -1) throw new InvalidOperationException("Extra decoded data.");
        return pixels;
    }

    private static StandalonePosterPngResult? Verify(byte[] png, string mime = "image/png") =>
        StandalonePosterPngVerifier.Verify(png, mime, TimeProvider.System);

    [Test]
    public async Task Actual_pixels_filters_rgb_rgba_and_clean_hashes()
    {
        foreach (int channels in new[] { 3, 4 })
        {
            int w = 5, h = 10;
            byte[] pixels = Enumerable.Range(0, w * h * channels).Select(i => (byte)(i * 37 + i / 3)).ToArray();
            byte[] input = Png(w, h, Zlib(Filtered(pixels, w, h, channels)), channels == 3 ? (byte)2 : (byte)6, split: true);
            var result = Verify(input);
            await Assert.That(result).IsNotNull();
            await Assert.That(result!.Width == w && result.Height == h && result.Channels == channels).IsTrue();
            await Assert.That(CanonicalPixels(result).SequenceEqual(pixels)).IsTrue();
            await Assert.That(result.SourceSha256).IsEqualTo(Convert.ToHexString(SHA256.HashData(input)));
            await Assert.That(result.CanonicalSha256).IsEqualTo(Convert.ToHexString(SHA256.HashData(result.CanonicalBytes)));
            await Assert.That(result.SourceSha256).IsNotEqualTo(result.CanonicalSha256);
            var again = Verify(result.CanonicalBytes);
            await Assert.That(again).IsNotNull();
            await Assert.That(CanonicalPixels(again!).SequenceEqual(pixels)).IsTrue();
        }
    }

    [Test]
    public async Task Stored_fixed_overlap_and_dynamic_Huffman_decode_real_pixels()
    {
        foreach (var (zlib, width) in new[] { (Stored([0, 1, 2, 3]), 1), (FixedOverlap(), 4), (DynamicBlack(), 1) })
        {
            var result = Verify(Png(width, 1, zlib));
            await Assert.That(result).IsNotNull();
            byte[] expected = (zlib[2] & 6) == 0 ? [1, 2, 3] : new byte[width * 3];
            await Assert.That(CanonicalPixels(result!).SequenceEqual(expected)).IsTrue();
        }
        // A general BCL-produced compressed sample exercises dynamic/backrefs
        // independent of the tiny hand-written blocks.
        byte[] pixels = Enumerable.Range(0, 64 * 64 * 4).Select(i => (byte)(i / 17 % 97)).ToArray();
        var decoded = Verify(Png(64, 64, Zlib(Filtered(pixels, 64, 64, 4)), 6));
        await Assert.That(decoded).IsNotNull();
        await Assert.That(CanonicalPixels(decoded!).SequenceEqual(pixels)).IsTrue();
    }

    [Test]
    public async Task Reject_invalid_MIME_chunks_crc_metadata_animation_and_trailing_bytes()
    {
        byte[] raw = [0, 1, 2, 3];
        byte[] zlib = Stored(raw);
        var good = Png(1, 1, zlib);
        await Assert.That(Verify(good, "image/jpeg")).IsNull();
        await Assert.That(Verify(good, "image/png; charset=utf-8")).IsNull();
        var crcBad = (byte[])good.Clone(); crcBad[29] ^= 1;
        byte[][] bad =
        [
            good[..^1], good.Concat(new byte[] { 0 }).ToArray(), crcBad,
            Png(1, 1, zlib, 2, false, Chunk("tEXt", [65,0,66])),
            Png(1, 1, zlib, 2, false, Chunk("acTL", new byte[8])),
            Png(1, 1, zlib, 2, false, Chunk("ABCD", [])),
            Signature.Concat(Chunk("IDAT", zlib)).Concat(Chunk("IEND", [])).ToArray(),
            Signature.Concat(Chunk("IHDR", Header(1, 1))).Concat(Chunk("IHDR", Header(1, 1))).Concat(Chunk("IDAT", zlib)).Concat(Chunk("IEND", [])).ToArray(),
            Signature.Concat(Chunk("IHDR", Header(1, 1, 3))).Concat(Chunk("IDAT", zlib)).Concat(Chunk("IEND", [])).ToArray(),
            Signature.Concat(Chunk("IHDR", Header(1, 1, 2, 16))).Concat(Chunk("IDAT", zlib)).Concat(Chunk("IEND", [])).ToArray(),
            Signature.Concat(Chunk("IHDR", Header(1, 1, 2, 8, 1))).Concat(Chunk("IDAT", zlib)).Concat(Chunk("IEND", [])).ToArray()
        ];
        foreach (var value in bad) await Assert.That(Verify(value)).IsNull();
    }

    [Test]
    public async Task Reject_zlib_truncation_wrong_checksum_multistream_bomb_and_bad_filter()
    {
        byte[] raw = [0, 1, 2, 3], good = Stored(raw);
        byte[] adler = (byte[])good.Clone(); adler[^1] ^= 1;
        byte[] noFinal = (byte[])good.Clone(); noFinal[2] = 0;
        byte[] badLen = (byte[])good.Clone(); badLen[5] ^= 1;
        byte[] reserved = (byte[])good.Clone(); reserved[2] = 7;
        byte[] pad = (byte[])good.Clone(); pad[2] |= 8;
        byte[] dictionary = (byte[])good.Clone(); dictionary[1] = 0x20;
        byte[][] badZlib =
        [
            good[..^1], good[..^5].Concat(good[^4..]).ToArray(), adler, noFinal, badLen, reserved, pad, dictionary,
            good[..^4].Concat(new byte[] { 0 }).Concat(good[^4..]).ToArray(), // extra raw deflate byte, same Adler
            good[..^4].Concat(good[2..^4]).Concat(good[^4..]).ToArray(), // second deflate stream before same Adler
            good.Concat(good).ToArray(), Stored([5, 1, 2, 3]), Stored([0, 1, 2, 3, 4]), Stored([0, 1, 2]),
            Zlib(new byte[1024 * 1024]) // valid compressed oversized output relative to exact declared row
        ];
        foreach (var compressed in badZlib) await Assert.That(Verify(Png(1, 1, compressed))).IsNull();
    }

    private sealed class ExpiringClock : TimeProvider
    {
        private long stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref stamp, TimeSpan.FromSeconds(6).Ticks);
    }

    [Test]
    public async Task Reject_dimension_size_and_budget_overruns_and_honor_cancellation()
    {
        var zlib = Stored([0, 1, 2, 3]);
        await Assert.That(Verify(Png(0, 1, zlib))).IsNull();
        await Assert.That(Verify(Png(1025, 1, zlib))).IsNull();
        await Assert.That(Verify(Png(1024, 1024, zlib, 6))).IsNull(); // row/filter expansion also limited
        await Assert.That(Verify(new byte[StandalonePosterPngVerifier.MaxInput + 1])).IsNull();
        byte[] good = Png(1, 1, zlib);
        await Assert.That(StandalonePosterPngVerifier.Verify(good, "image/png", new ExpiringClock())).IsNull();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => Task.Run(() =>
            StandalonePosterPngVerifier.Verify(good, "image/png", TimeProvider.System, cancelled.Token)));
    }
}
