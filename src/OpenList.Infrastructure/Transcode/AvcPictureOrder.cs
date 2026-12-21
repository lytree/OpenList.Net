using System.Buffers.Binary;

namespace OpenList.Infrastructure.Transcode;

/// <summary>只接受单 SPS/PPS、逐行扫描、POC type 0 的 AVC。读切片头即可恢复帧序。</summary>
internal sealed class AvcPictureOrder
{
    private readonly int _frameBits;
    private readonly int _pocBits;
    private readonly int _lengthBytes;
    private readonly byte[] _sps;
    private readonly byte[] _pps;
    private int _gopStart;
    private int _previousReference;

    public AvcPictureOrder(ReadOnlySpan<byte> config)
    {
        _lengthBytes = (config[4] & 3) + 1;
        if (config[0] != 1 || (config[5] & 31) != 1) throw new InvalidDataException();
        int size = BinaryPrimitives.ReadUInt16BigEndian(config[6..]);
        _sps = config.Slice(8, size).ToArray();
        var bits = new Bits(_sps);
        if ((bits.Read(8) & 31) != 7) throw new InvalidDataException();
        var profile = bits.Read(8);
        bits.Read(16);
        if (bits.Golomb() != 0) throw new InvalidDataException();
        if (profile == 100)
        {
            if (bits.Golomb() != 1 || bits.Golomb() != 0 || bits.Golomb() != 0 || bits.Read(2) != 0)
                throw new InvalidDataException();
        }
        else if (profile is not (66 or 77)) throw new InvalidDataException();

        _frameBits = bits.Golomb() + 4;
        if (bits.Golomb() != 0) throw new InvalidDataException();
        _pocBits = bits.Golomb() + 4;
        if (_frameBits > 16 || _pocBits > 16) throw new InvalidDataException();
        bits.Golomb();
        bits.Read(1);
        bits.Golomb();
        bits.Golomb();
        if (bits.Read(1) != 1) throw new InvalidDataException();

        var pps = config[(8 + size)..];
        if (pps[0] != 1) throw new InvalidDataException();
        _pps = pps.Slice(3, BinaryPrimitives.ReadUInt16BigEndian(pps[1..])).ToArray();
        bits = new Bits(_pps);
        if ((bits.Read(8) & 31) != 8 || bits.Golomb() != 0 || bits.Golomb() != 0)
            throw new InvalidDataException();
        bits.Read(1);
        if (bits.Read(1) != 0) throw new InvalidDataException();
    }

    public int DisplayIndex(FileStream file, long position, int size, int index)
    {
        Span<byte> prefix = stackalloc byte[48];
        for (var i = 0; i < 16 && size > _lengthBytes; i++)
        {
            file.Position = position;
            var bytes = prefix[..Math.Min(size, prefix.Length)];
            file.ReadExactly(bytes);
            var length = 0;
            for (var j = 0; j < _lengthBytes; j++) length = (length << 8) | bytes[j];
            if (length <= 0 || length > size - _lengthBytes) throw new InvalidDataException();
            var header = bytes[_lengthBytes];
            int type = header & 31;
            if (type is 1 or 5)
            {
                var bits = new Bits(bytes.Slice(_lengthBytes + 1, Math.Min(length, bytes.Length - _lengthBytes) - 1));
                if (bits.Golomb() != 0 || bits.Golomb() > 9 || bits.Golomb() != 0)
                    throw new InvalidDataException();
                bits.Read(_frameBits);
                if (type == 5)
                {
                    bits.Golomb();
                    _gopStart = index;
                    _previousReference = 0;
                }
                else if (index == 0) throw new InvalidDataException();

                // H.264 §8.2.1.1：相对上一参考帧展开 POC 的低位，非参考 B 帧不推进基准。
                int modulus = 1 << _pocBits;
                int delta = bits.Read(_pocBits) - (_previousReference & (modulus - 1));
                if (delta <= -modulus / 2) delta += modulus;
                else if (delta > modulus / 2) delta -= modulus;
                int poc = _previousReference + delta;
                if (poc < 0 || (poc & 1) != 0 || (type == 5 && poc != 0)) throw new InvalidDataException();
                if ((header & 0x60) != 0) _previousReference = poc;
                return _gopStart + poc / 2;
            }
            // 部分封装在每个关键帧前重复 avcC 的参数集。中途换参数则不能沿用原位宽。
            if (type is 7 or 8)
            {
                if (length > bytes.Length - _lengthBytes ||
                    !bytes.Slice(_lengthBytes, length).SequenceEqual(type == 7 ? _sps : _pps))
                    throw new InvalidDataException();
            }
            else if (type is not (6 or 9 or 12)) throw new InvalidDataException();
            position += length + _lengthBytes;
            size -= length + _lengthBytes;
        }
        throw new InvalidDataException();
    }

    private ref struct Bits(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _next;
        private int _remaining;
        private int _current;

        public int Read(int count)
        {
            var result = 0;
            while (count-- > 0)
            {
                if (_remaining == 0)
                {
                    if (_next >= 2 && _bytes[_next] == 3 && _bytes[_next - 1] == 0 && _bytes[_next - 2] == 0)
                        _next++;
                    _current = _bytes[_next++];
                    _remaining = 8;
                }
                result = (result << 1) | ((_current >> --_remaining) & 1);
            }
            return result;
        }

        public int Golomb()
        {
            var zeros = 0;
            while (Read(1) == 0)
                if (++zeros > 23) throw new InvalidDataException();
            return (1 << zeros) - 1 + Read(zeros);
        }
    }
}
