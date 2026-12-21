using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Infrastructure.Transcode;

namespace OpenList.Tests;

public class Mp4RepairTests
{
    private static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Box(string type, params byte[][] parts)
        => [.. Int(8 + parts.Sum(p => p.Length)), .. Encoding.ASCII.GetBytes(type), .. parts.SelectMany(p => p)];

    // 三帧解码顺序 I P B，POC 依次为 0、4、2，媒体块位于 moov 之前。
    private static byte[] Sample(byte last = 0x40)
    {
        var mdat = Box("mdat", Int(3), [0x65, 0xe1, 0], Int(3), [0x41, 0xe0, 0x80], Int(3), [1, 0xe0, last]);
        var config = Box("avcC", [1, 77, 0, 40, 255, 225, 0, 6, 0x67, 77, 0, 40, 0xfb, 0x80, 1, 0, 2, 0x68, 0xc0]);
        var table = Box("stbl",
            Box("stsd", Int(0), Int(1), Box("avc1", new byte[78], config)),
            Box("stts", Int(0), Int(1), Int(3), Int(1001)),
            Box("stsz", Int(0), Int(7), Int(3)),
            Box("stsc", Int(0), Int(1), Int(1), Int(3), Int(1)),
            Box("stco", Int(0), Int(1), Int(8)));
        var edits = Box("edts", Box("elst", Int(0), Int(1), Int(100), Int(1001), Int(65536)));
        var media = Box("mdia", Box("hdlr", Int(0), Int(0), "vide"u8.ToArray()), Box("minf", table));
        return [.. mdat, .. Box("moov", Box("trak", edits, media))];
    }

    [Test]
    public async Task RepairPreservesPayloadAndInvalidatesWhenSourceChanges()
    {
        using var service = new Mp4RepairService(NullLogger<Mp4RepairService>.Instance);
        string path = Path.GetTempFileName();
        try
        {
            var input = Sample();
            await File.WriteAllBytesAsync(path, input);
            using var copy = new MemoryStream();
            using (var repaired = await service.OpenLocalAsync(path, default))
            {
                await Assert.That(repaired).IsNotNull();
                await repaired!.CopyToAsync(copy);
                var bytes = copy.ToArray();
                await Assert.That(bytes.Take(29).SequenceEqual(input.Take(29))).IsTrue();
                var expected = Mp4Timing.EncodeOffsets([1001, 2002, 0]);
                await Assert.That(bytes.AsSpan().IndexOf(expected) > 0).IsTrue();
                repaired.Seek(-8, SeekOrigin.End);
                var tail = new byte[8];
                repaired.ReadExactly(tail);
                await Assert.That(tail.SequenceEqual(bytes.TakeLast(8))).IsTrue();
            }
            await Assert.That(File.ReadAllBytes(path).SequenceEqual(input)).IsTrue();
            await File.WriteAllBytesAsync(path, copy.ToArray());
            await Assert.That(await service.OpenLocalAsync(path, default)).IsNull();
            await File.WriteAllBytesAsync(path, Sample(0x80));
            await Assert.That(await service.OpenLocalAsync(path, default)).IsNull();
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task FastStartMovesChunkOffsetsAndReusesIndex()
    {
        var sample = Sample();
        byte[] input = [.. sample.AsSpan(29), .. sample.AsSpan(0, 29)];
        int chunk = input.AsSpan().IndexOf("stco"u8) + 12;
        BinaryPrimitives.WriteInt32BigEndian(input.AsSpan(chunk), input.Length - 21);
        using var service = new Mp4RepairService(NullLogger<Mp4RepairService>.Instance);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, input);
            using var first = await service.OpenLocalAsync(path, default);
            using var second = await service.OpenLocalAsync(path, default);
            await Assert.That(first).IsNotNull();
            await Assert.That(second).IsNotNull();
            var bytes = new byte[first!.Length];
            await first.ReadExactlyAsync(bytes);
            int moved = bytes.AsSpan().IndexOf("stco"u8) + 12;
            await Assert.That(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(moved))).IsEqualTo(bytes.Length - 21);
            await Assert.That(bytes.TakeLast(29).SequenceEqual(sample.Take(29))).IsTrue();
            await Assert.That(second!.Position).IsEqualTo(0L);
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task InvalidInputFallsBackAndSameSizeReplacementIsRechecked()
    {
        using var service = new Mp4RepairService(NullLogger<Mp4RepairService>.Instance);
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [0, 0, 0]);
            await Assert.That(await service.OpenLocalAsync(path, default)).IsNull();
            await File.WriteAllBytesAsync(path, Sample(0x80));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-2));
            await Assert.That(await service.OpenLocalAsync(path, default)).IsNull();
            await File.WriteAllBytesAsync(path, Sample());
            using var repaired = await service.OpenLocalAsync(path, default);
            await Assert.That(repaired).IsNotNull();
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task RangeCrossesBothEdgesOfReplacement()
    {
        using var stream = new Mp4PlaybackStream(new MemoryStream([1, 2, 3, 4, 5]), new Mp4Timing(1, 2, [6, 7, 8]));
        var bytes = new byte[6];
        await stream.ReadExactlyAsync(bytes);
        await Assert.That(bytes.SequenceEqual(new byte[] { 1, 6, 7, 8, 4, 5 })).IsTrue();
        stream.Seek(3, SeekOrigin.Begin);
        stream.ReadExactly(bytes.AsSpan(0, 2));
        await Assert.That(bytes[0]).IsEqualTo((byte)8);
        await Assert.That(bytes[1]).IsEqualTo((byte)4);
    }
}
