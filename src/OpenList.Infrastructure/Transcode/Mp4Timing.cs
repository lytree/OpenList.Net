using static System.Buffers.Binary.BinaryPrimitives;

namespace OpenList.Infrastructure.Transcode;

internal sealed record Mp4Timing(long Start, int OriginalSize, byte[] Header)
{
    private const int MaxHeader = 32 * 1024 * 1024;
    private const int MaxFrames = 1_000_000;

    public static Mp4Timing? Inspect(FileStream file, CancellationToken ct)
    {
        Span<byte> box = stackalloc byte[16];
        long start = -1, data = -1, end = -1;
        byte[]? header = null;
        file.Position = 0;
        for (int boxes = 0; file.Position < file.Length; boxes++)
        {
            if (boxes > 256) return null;
            long at = file.Position;
            file.ReadExactly(box[..8]);
            long size = ReadUInt32BigEndian(box);
            int prefix = 8;
            if (size == 1)
            {
                file.ReadExactly(box[8..]);
                size = ReadInt64BigEndian(box[8..]);
                prefix = 16;
            }
            if (size == 0) size = file.Length - at;
            if (size < prefix || size > file.Length - at) return null;
            var type = box[4..8];
            if (type.SequenceEqual("moov"u8))
            {
                if (header != null || size > MaxHeader || prefix != 8) return null;
                start = at;
                header = new byte[size];
                file.Position = at;
                file.ReadExactly(header);
            }
            else if (type.SequenceEqual("mdat"u8))
            {
                if (data >= 0) return null;
                data = at + prefix;
                end = at + size;
            }
            else if (type.SequenceEqual("moof"u8) || type.SequenceEqual("sidx"u8)) return null;
            file.Position = at + size;
        }
        if (header == null || data < 0) return null;
        var movie = new Box(header, 0, header.Length);
        if (movie.Find("mvex") != null) return null;
        var tracks = movie.Children().Where(b => b.Type == "trak").ToArray();
        var videos = tracks.Where(t => t.Child("mdia").Child("hdlr").Int(16) == 0x76696465).ToArray();
        if (videos.Length != 1) return null;
        var video = videos[0];
        var media = video.Child("mdia");
        var info = media.Child("minf");
        var table = info.Child("stbl");
        if (table.Find("ctts") != null || table.Find("cslg") != null) return null;
        var description = table.Child("stsd");
        if (description.Int(12) != 1) return null;
        var codec = description.Children(16).Single();
        if (codec.Type != "avc1") return null;
        var timing = table.Child("stts");
        if (timing.Int(12) != 1) return null;
        int count = timing.Int(16), step = timing.Int(20);
        if (count is < 2 or > MaxFrames || step <= 0) return null;

        // 已有编辑表记录了编码器延迟。没有可靠的起点时不猜测音画偏移。
        var edits = video.Find("edts")?.Find("elst");
        if (edits == null || edits.Int(12) != 1 || edits.Int(8) != 0 || edits.Int(24) != 65536) return null;
        int delay = edits.Int(20);
        if (delay <= 0 || delay % step != 0 || delay / step > 16) return null;
        var config = codec.Children(86).Single(b => b.Type == "avcC");
        var order = new AvcPictureOrder(header.AsSpan(config.At + 8, config.Size - 8));
        var offsets = new int[count];
        var seen = new bool[count];
        var reordered = false;
        var sizes = table.Child("stsz");
        if (sizes.Int(16) != count) return null;
        var mapping = table.Child("stsc");
        var chunks = ChunkTable(table);
        int run = 0, frame = 0;
        if (mapping.Int(12) < 1 || mapping.Int(16) != 1) return null;
        for (int chunk = 0; chunk < chunks.Int(12); chunk++)
        {
            if (run + 1 < mapping.Int(12) && mapping.Int(28 + run * 12) == chunk + 1) run++;
            int samples = mapping.Int(20 + run * 12);
            if (samples < 1 || samples > count - frame || mapping.Int(24 + run * 12) != 1) return null;
            long position = chunks.Offset(chunk);
            for (int n = 0; n < samples; n++, frame++)
            {
                ct.ThrowIfCancellationRequested();
                int length = sizes.Int(12) == 0 ? sizes.Int(20 + frame * 4) : sizes.Int(12);
                if (length <= 0 || position < data || position > end - length) return null;
                int display = order.DisplayIndex(file, position, length, frame);
                if ((uint)display >= count || seen[display] || Math.Abs(display - frame) > 16) return null;
                seen[display] = true;
                reordered |= display != frame;
                offsets[frame] = checked(delay + (display - frame) * step);
                if (offsets[frame] < 0) return null;
                position += length;
            }
        }
        if (frame != count || !reordered) return null;

        byte[] ctts = EncodeOffsets(offsets);
        // moov 在 mdat 前时，所有轨道（包括音轨）的绝对块地址都要平移。
        if (start < data)
        {
            foreach (var track in tracks)
            {
                var chunksToMove = ChunkTable(track.Child("mdia").Child("minf").Child("stbl"));
                for (int i = 0; i < chunksToMove.Int(12); i++)
                {
                    long old = chunksToMove.Offset(i);
                    if (old < data || old >= end) return null;
                    chunksToMove.SetOffset(i, checked(old + ctts.Length));
                }
            }
        }
        // 完成原始索引遍历后才能更新长度，否则子盒会越过尚未扩容的父盒边界。
        foreach (var boxToGrow in new[] { movie, video, media, info, table })
            WriteInt32BigEndian(header.AsSpan(boxToGrow.At), boxToGrow.Size + ctts.Length);
        int insert = timing.At + timing.Size;
        byte[] result = new byte[header.Length + ctts.Length];
        header.AsSpan(0, insert).CopyTo(result);
        ctts.CopyTo(result, insert);
        header.AsSpan(insert).CopyTo(result.AsSpan(insert + ctts.Length));
        return new(start, header.Length, result);
    }

    private static Box ChunkTable(Box table) => table.Children().Single(b => b.Type is "stco" or "co64");

    internal static byte[] EncodeOffsets(int[] offsets)
    {
        int runs = 1;
        for (int i = 1; i < offsets.Length; i++)
            if (offsets[i] != offsets[i - 1]) runs++;
        byte[] bytes = new byte[16 + runs * 8];
        WriteInt32BigEndian(bytes, bytes.Length);
        "ctts"u8.CopyTo(bytes.AsSpan(4));
        WriteInt32BigEndian(bytes.AsSpan(12), runs);
        for (int i = 0, at = 16; i < offsets.Length; at += 8)
        {
            int start = i++;
            while (i < offsets.Length && offsets[i] == offsets[start]) i++;
            WriteInt32BigEndian(bytes.AsSpan(at), i - start);
            WriteInt32BigEndian(bytes.AsSpan(at + 4), offsets[start]);
        }
        return bytes;
    }

    private sealed record Box(byte[] Bytes, int At, int Size)
    {
        public string Type => System.Text.Encoding.ASCII.GetString(Bytes, At + 4, 4);
        private Span<byte> Slice(int relative, int length) => Bytes.AsSpan(At, Size).Slice(relative, length);
        public int Int(int relative) => ReadInt32BigEndian(Slice(relative, 4));
        private bool Wide => Int(4) == 0x636f3634;
        public long Offset(int i) => Wide ? ReadInt64BigEndian(Slice(16 + i * 8, 8))
            : ReadUInt32BigEndian(Slice(16 + i * 4, 4));
        public void SetOffset(int i, long value)
        {
            if (Wide) WriteInt64BigEndian(Slice(16 + i * 8, 8), value);
            else WriteUInt32BigEndian(Slice(16 + i * 4, 4), checked((uint)value));
        }

        public Box? Find(string type) => Children().SingleOrDefault(b => b.Type == type);
        public Box Child(string type) => Find(type) ?? throw new InvalidDataException();
        public IEnumerable<Box> Children(int from = 8)
        {
            int count = 0;
            while (from < Size)
            {
                int length = Int(from);
                if (length < 8 || length > Size - from || ++count > 1024) throw new InvalidDataException();
                yield return new Box(Bytes, At + from, length);
                from += length;
            }
        }
    }
}
