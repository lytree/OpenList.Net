namespace OpenList.Infrastructure.Transcode;

/// <summary>把修正的 moov 映射到原文件上；Range 跨越替换区时按虚拟坐标读取。</summary>
internal sealed class Mp4PlaybackStream(Stream source, Mp4Timing patch) : Stream
{
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;
    public override long Length => source.Length - patch.OriginalSize + patch.Header.Length;
    public override long Position { get; set; }

    private int Map(int requested, out int headerOffset)
    {
        long relative = Position - patch.Start;
        headerOffset = -1;
        if (relative < 0)
        {
            source.Position = Position;
            return (int)Math.Min(requested, -relative);
        }
        if (relative < patch.Header.Length)
        {
            headerOffset = (int)relative;
            return Math.Min(requested, patch.Header.Length - headerOffset);
        }
        source.Position = Position - patch.Header.Length + patch.OriginalSize;
        return requested;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int length = Map(buffer.Length, out int offset);
        if (offset < 0) length = source.Read(buffer[..length]);
        else patch.Header.AsSpan(offset, length).CopyTo(buffer);
        Position += length;
        return length;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int length = Map(buffer.Length, out int offset);
        if (offset < 0) length = await source.ReadAsync(buffer[..length], ct);
        else patch.Header.AsMemory(offset, length).CopyTo(buffer);
        Position += length;
        return length;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (next < 0) throw new IOException("Negative stream position");
        return Position = next;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
