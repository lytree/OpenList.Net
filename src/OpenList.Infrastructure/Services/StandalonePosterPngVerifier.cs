using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace OpenList.Infrastructure.Services;

// B1.0 only: a bounded, deliberately narrow synthetic PNG subset. This pure
// verifier has no DB, provider, file path, authority, route or registration.
internal sealed record StandalonePosterPngResult(int Width, int Height, int Channels, byte[] CanonicalBytes,
    string SourceSha256, string CanonicalSha256);

internal static class StandalonePosterPngVerifier
{
    internal const int MaxInput = 2 * 1024 * 1024;
    internal const int MaxDecoded = 4 * 1024 * 1024;
    private const int MaxEdge = 1024;
    private const int MaxPixels = 1024 * 1024;
    private const int MaxChunks = 256;
    private const int PngOverhead = 57;
    private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(5);
    private static readonly uint[] CrcTable = BuildCrcTable();

    private sealed class Budget(TimeProvider clock, CancellationToken cancellationToken)
    {
        private readonly long start = clock.GetTimestamp();
        internal void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = clock.GetTimestamp();
            if (now < start || clock.GetElapsedTime(start, now) >= MaxDuration)
                throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("PNG rejected by the bounded standalone poster subset.");

    internal static StandalonePosterPngResult? Verify(ReadOnlySpan<byte> png, string? contentType, TimeProvider clock,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (contentType != "image/png" || png.Length is < 57 or > MaxInput || !png.StartsWith(Signature)) return null;
        try
        {
            var budget = new Budget(clock, cancellationToken);
            budget.Check();
            using var compressed = new MemoryStream();
            int width = 0, height = 0, channels = 0, chunks = 0, offset = Signature.Length;
            bool header = false, ended = false, data = false;
            while (offset < png.Length)
            {
                budget.Check();
                if (++chunks > MaxChunks || png.Length - offset < 12) throw Invalid();
                uint length = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(offset, 4));
                if (length > (uint)(png.Length - offset - 12)) throw Invalid();
                int size = checked((int)length);
                var type = png.Slice(offset + 4, 4);
                var payload = png.Slice(offset + 8, size);
                uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.Slice(offset + 8 + size, 4));
                if (crc != Crc(type, payload, budget)) throw Invalid();
                offset = checked(offset + size + 12);
                if (type.SequenceEqual("IHDR"u8))
                {
                    if (header || chunks != 1 || size != 13) throw Invalid();
                    uint w = BinaryPrimitives.ReadUInt32BigEndian(payload);
                    uint h = BinaryPrimitives.ReadUInt32BigEndian(payload[4..]);
                    if (w is < 1 or > MaxEdge || h is < 1 or > MaxEdge || (long)w * h > MaxPixels ||
                        payload[8] != 8 || payload[9] is not (2 or 6) || payload[10] != 0 || payload[11] != 0 || payload[12] != 0)
                        throw Invalid();
                    width = (int)w; height = (int)h; channels = payload[9] == 2 ? 3 : 4;
                    if (checked((width * channels + 1) * height) > MaxDecoded) throw Invalid();
                    header = true;
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    if (!header || ended || size == 0 || compressed.Length + size > MaxInput) throw Invalid();
                    compressed.Write(payload);
                    data = true;
                }
                else if (type.SequenceEqual("IEND"u8))
                {
                    if (!header || !data || size != 0 || offset != png.Length) throw Invalid();
                    ended = true;
                    break;
                }
                else throw Invalid(); // No auxiliary metadata, color profile, animation or unknown chunk.
            }
            if (!ended || compressed.Length < 6) throw Invalid();
            var zlib = compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length));
            int stride = checked(width * channels);
            var filtered = new byte[checked((stride + 1) * height)];
            DecodeZlib(zlib, filtered, budget);
            Unfilter(filtered, stride, height, channels, budget);

            // Re-encode the actual decoded pixels, never return caller bytes.
            // A canonical structure is IHDR + one IDAT + IEND, filter 0, no
            // ancillary chunks. The saved hash binds the actual emitted bytes.
            byte[] clean = Canonical(width, height, channels, filtered, budget);
            budget.Check();
            var sourceHash = Convert.ToHexString(SHA256.HashData(png));
            var cleanHash = Convert.ToHexString(SHA256.HashData(clean));
            budget.Check();
            return new(width, height, channels, clean, sourceHash, cleanHash);
        }
        catch (InvalidDataException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xedb88320U ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, Budget budget)
    {
        uint crc = 0xffffffffU;
        foreach (var b in first) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
        for (int i = 0; i < second.Length; i++)
        {
            if ((i & 4095) == 0) budget.Check();
            crc = CrcTable[(crc ^ second[i]) & 255] ^ (crc >> 8);
        }
        return crc ^ 0xffffffffU;
    }

    private static uint Adler(ReadOnlySpan<byte> bytes, Budget budget)
    {
        uint a = 1, b = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 4095) == 0) budget.Check();
            a = (a + bytes[i]) % 65521;
            b = (b + a) % 65521;
        }
        return (b << 16) | a;
    }

    // A small managed RFC1951 reader proves the actual final-block boundary
    // and exact inflated output; a buffering inflater alone could silently
    // consume trailing junk or a second stream. No unbounded decompression.
    private ref struct Bits
    {
        private readonly ReadOnlySpan<byte> bytes;
        private readonly Budget budget;
        private int position;
        private int reads;

        internal Bits(ReadOnlySpan<byte> bytes, Budget budget)
        {
            this.bytes = bytes;
            this.budget = budget;
        }
        internal int Read(int count)
        {
            if (count is < 0 or > 16 || count > bytes.Length * 8 - position) throw Invalid();
            if ((reads++ & 2047) == 0) budget.Check();
            int value = 0;
            for (int i = 0; i < count; i++, position++)
                value |= ((bytes[position >> 3] >> (position & 7)) & 1) << i;
            return value;
        }
        internal void Align()
        {
            // The first strict subset additionally requires zero pad bits.
            int padding = (8 - (position & 7)) & 7;
            if (Read(padding) != 0) throw Invalid();
        }
        internal bool AtEnd => position == bytes.Length * 8;
    }

    private sealed class Huffman
    {
        private readonly int[] counts = new int[16];
        private readonly int[] first = new int[16];
        private readonly int[] start = new int[16];
        private readonly int[] symbols;
        private readonly bool empty;

        internal Huffman(ReadOnlySpan<int> lengths, bool allowSingle, bool allowEmpty = false)
        {
            foreach (int length in lengths)
            {
                if (length is < 0 or > 15) throw Invalid();
                if (length != 0) counts[length]++;
            }
            int total = counts.Sum();
            symbols = new int[total];
            if (total == 0)
            {
                if (!allowEmpty) throw Invalid();
                empty = true;
                return;
            }
            int left = 1, code = 0, offset = 0;
            for (int length = 1; length <= 15; length++)
            {
                left = (left << 1) - counts[length];
                if (left < 0) throw Invalid();
                code = (code + counts[length - 1]) << 1;
                first[length] = code;
                start[length] = offset;
                offset += counts[length];
            }
            if (left != 0 && !(allowSingle && total == 1 && counts[1] == 1)) throw Invalid();
            var next = (int[])start.Clone();
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] > 0) symbols[next[lengths[i]]++] = i;
        }

        internal int Decode(ref Bits bits)
        {
            if (empty) throw Invalid();
            int code = 0;
            for (int length = 1; length <= 15; length++)
            {
                // DEFLATE Huffman codes are transmitted most-significant bit first.
                code = (code << 1) | bits.Read(1);
                int index = code - first[length];
                if (index >= 0 && index < counts[length]) return symbols[start[length] + index];
            }
            throw Invalid();
        }
    }

    private static readonly int[] CodeOrder = [16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15];
    private static readonly int[] LengthBase = [3,4,5,6,7,8,9,10,11,13,15,17,19,23,27,31,35,43,51,59,67,83,99,115,131,163,195,227,258];
    private static readonly int[] LengthExtra = [0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0];
    private static readonly int[] DistanceBase = [1,2,3,4,5,7,9,13,17,25,33,49,65,97,129,193,257,385,513,769,1025,1537,2049,3073,4097,6145,8193,12289,16385,24577];
    private static readonly int[] DistanceExtra = [0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13];

    private static readonly (Huffman Lit, Huffman Dist) FixedTrees = Fixed();

    private static (Huffman Lit, Huffman Dist) Fixed()
    {
        var literals = new int[288];
        Array.Fill(literals, 8, 0, 144); Array.Fill(literals, 9, 144, 112);
        Array.Fill(literals, 7, 256, 24); Array.Fill(literals, 8, 280, 8);
        var distances = Enumerable.Repeat(5, 32).ToArray();
        return (new(literals, false), new(distances, false));
    }

    private static (Huffman Lit, Huffman Dist) Dynamic(ref Bits bits)
    {
        int litCount = bits.Read(5) + 257, distCount = bits.Read(5) + 1, codeCount = bits.Read(4) + 4;
        if (litCount > 286 || distCount > 32) throw Invalid();
        var codeLengths = new int[19];
        for (int i = 0; i < codeCount; i++) codeLengths[CodeOrder[i]] = bits.Read(3);
        var codes = new Huffman(codeLengths, false);
        var lengths = new int[litCount + distCount];
        int offset = 0;
        while (offset < lengths.Length)
        {
            int s = codes.Decode(ref bits);
            if (s < 16) { lengths[offset++] = s; continue; }
            int value = 0;
            int repeat;
            switch (s)
            {
                case 16:
                    if (offset == 0) throw Invalid();
                    value = lengths[offset - 1];
                    repeat = bits.Read(2) + 3;
                    break;
                case 17: repeat = bits.Read(3) + 3; break;
                case 18: repeat = bits.Read(7) + 11; break;
                default: throw Invalid();
            }
            if (repeat > lengths.Length - offset) throw Invalid();
            Array.Fill(lengths, value, offset, repeat);
            offset += repeat;
        }
        if (lengths[256] == 0) throw Invalid();
        for (int i = 30; i < distCount; i++) if (lengths[litCount + i] != 0) throw Invalid();
        return (new(lengths.AsSpan(0, litCount), true), new(lengths.AsSpan(litCount, distCount), true, true));
    }

    private static void DecodeZlib(ReadOnlySpan<byte> zlib, Span<byte> output, Budget budget)
    {
        if (zlib.Length < 7 || (zlib[0] & 15) != 8 || (zlib[0] >> 4) > 7 ||
            ((zlib[0] << 8) | zlib[1]) % 31 != 0 || (zlib[1] & 32) != 0) throw Invalid();
        int window = 1 << ((zlib[0] >> 4) + 8);
        uint adler = BinaryPrimitives.ReadUInt32BigEndian(zlib[^4..]);
        var bits = new Bits(zlib[2..^4], budget);
        int written = 0;
        int blocks = 0;
        bool final;
        do
        {
            budget.Check();
            if (++blocks > 1024) throw Invalid();
            final = bits.Read(1) != 0;
            int kind = bits.Read(2);
            if (kind == 0)
            {
                bits.Align();
                int len = bits.Read(16);
                if ((len ^ bits.Read(16)) != 65535 || len > output.Length - written) throw Invalid();
                for (int i = 0; i < len; i++) output[written++] = (byte)bits.Read(8);
                continue;
            }
            if (kind is not (1 or 2)) throw Invalid();
            var (lit, dist) = kind == 1 ? FixedTrees : Dynamic(ref bits);
            while (true)
            {
                int symbol = lit.Decode(ref bits);
                if (symbol == 256) break;
                if (symbol < 256)
                {
                    if (written >= output.Length) throw Invalid();
                    output[written++] = (byte)symbol;
                    continue;
                }
                if (symbol > 285) throw Invalid();
                int lengthIndex = symbol - 257;
                int extra = bits.Read(LengthExtra[lengthIndex]);
                if (symbol == 284 && extra == 31) throw Invalid();
                int length = LengthBase[lengthIndex] + extra;
                int ds = dist.Decode(ref bits);
                if (ds >= DistanceBase.Length) throw Invalid();
                int distance = DistanceBase[ds] + bits.Read(DistanceExtra[ds]);
                if (distance > written || distance > window || length > output.Length - written) throw Invalid();
                for (int i = 0; i < length; i++) { output[written] = output[written - distance]; written++; }
            }
        } while (!final);
        bits.Align();
        // No second stream or trailing bytes, no truncated final block, no
        // extra inflated rows, and a complete zlib checksum.
        if (!bits.AtEnd || written != output.Length || Adler(output, budget) != adler) throw Invalid();
    }

    private static int Paeth(int left, int up, int upperLeft)
    {
        int p = left + up - upperLeft;
        int a = Math.Abs(p - left), b = Math.Abs(p - up), c = Math.Abs(p - upperLeft);
        return a <= b && a <= c ? left : b <= c ? up : upperLeft;
    }

    private static void Unfilter(Span<byte> rows, int stride, int height, int channels, Budget budget)
    {
        for (int y = 0; y < height; y++)
        {
            budget.Check();
            int offset = y * (stride + 1);
            byte filter = rows[offset];
            if (filter > 4) throw Invalid();
            rows[offset] = 0;
            for (int i = 0; i < stride; i++)
            {
                int index = offset + 1 + i;
                int left = i >= channels ? rows[index - channels] : 0;
                int up = y > 0 ? rows[index - stride - 1] : 0;
                int upperLeft = y > 0 && i >= channels ? rows[index - stride - 1 - channels] : 0;
                int predictor = filter switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, _ => Paeth(left, up, upperLeft) };
                rows[index] = unchecked((byte)(rows[index] + predictor));
            }
        }
    }

    private sealed class LimitedMemoryStream(int limit) : MemoryStream
    {
        private void Check(int count)
        {
            if (count < 0 || count > limit - Length) throw Invalid();
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }

    private static byte[] Canonical(int width, int height, int channels, ReadOnlySpan<byte> rows, Budget budget)
    {
        using var compressed = new LimitedMemoryStream(MaxInput - PngOverhead);
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * channels + 1;
            for (int y = 0; y < height; y++) { budget.Check(); zlib.Write(rows.Slice(y * stride, stride)); }
        }
        budget.Check();
        using var png = new LimitedMemoryStream(MaxInput);
        png.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = 8; header[9] = channels == 3 ? (byte)2 : (byte)6;
        WriteChunk(png, "IHDR"u8, header, budget);
        WriteChunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)), budget);
        WriteChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty, budget);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload, Budget budget)
    {
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(value, (uint)payload.Length);
        stream.Write(value); stream.Write(type); stream.Write(payload);
        BinaryPrimitives.WriteUInt32BigEndian(value, Crc(type, payload, budget));
        stream.Write(value);
    }
}
