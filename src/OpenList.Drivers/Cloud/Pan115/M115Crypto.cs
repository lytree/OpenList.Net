using System.Numerics;
using System.Security.Cryptography;

namespace OpenList.Drivers.Cloud.Pan115;

/// <summary>
/// 115 私有接口的 m115 报文加解密（移植自 <c>SheltonZhu/115driver/pkg/crypto/m115</c>）。
/// <para>
/// 只服务离线下载的「添加任务」接口：请求参数先做 XOR/反转混淆，再用固定公钥
/// 做分块 RSA（仅模幂，无真实密钥交换），最后 base64；响应按同一算法反向还原。
/// </para>
/// </summary>
internal static class M115Crypto
{
    private static readonly byte[] XorKeySeed =
    [
        0xf0, 0xe5, 0x69, 0xae, 0xbf, 0xdc, 0xbf, 0x8a,
        0x1a, 0x45, 0xe8, 0xbe, 0x7d, 0xa6, 0x73, 0xb8,
        0xde, 0x8f, 0xe7, 0xc4, 0x45, 0xda, 0x86, 0xc4,
        0x9b, 0x64, 0x8b, 0x14, 0x6a, 0xb4, 0xf1, 0xaa,
        0x38, 0x01, 0x35, 0x9e, 0x26, 0x69, 0x2c, 0x86,
        0x00, 0x6b, 0x4f, 0xa5, 0x36, 0x34, 0x62, 0xa6,
        0x2a, 0x96, 0x68, 0x18, 0xf2, 0x4a, 0xfd, 0xbd,
        0x6b, 0x97, 0x8f, 0x4d, 0x8f, 0x89, 0x13, 0xb7,
        0x6c, 0x8e, 0x93, 0xed, 0x0e, 0x0d, 0x48, 0x3e,
        0xd7, 0x2f, 0x88, 0xd8, 0xfe, 0xfe, 0x7e, 0x86,
        0x50, 0x95, 0x4f, 0xd1, 0xeb, 0x83, 0x26, 0x34,
        0xdb, 0x66, 0x7b, 0x9c, 0x7e, 0x9d, 0x7a, 0x81,
        0x32, 0xea, 0xb6, 0x33, 0xde, 0x3a, 0xa9, 0x59,
        0x34, 0x66, 0x3b, 0xaa, 0xba, 0x81, 0x60, 0x48,
        0xb9, 0xd5, 0x81, 0x9c, 0xf8, 0x6c, 0x84, 0x77,
        0xff, 0x54, 0x78, 0x26, 0x5f, 0xbe, 0xe8, 0x1e,
        0x36, 0x9f, 0x34, 0x80, 0x5c, 0x45, 0x2c, 0x9b,
        0x76, 0xd5, 0x1b, 0x8f, 0xcc, 0xc3, 0xb8, 0xf5,
    ];

    private static readonly byte[] XorClientKey =
    [
        0x78, 0x06, 0xad, 0x4c, 0x33, 0x86, 0x5d, 0x18,
        0x4c, 0x01, 0x3f, 0x46,
    ];

    private const string ModulusHex =
        "8686980c0f5a24c4b9d43020cd2c22703ff3f450756529058b1cf88f09b86021" +
        "36477198a6e2683149659bd122c33592fdb5ad47944ad1ea4d36c6b172aad633" +
        "8c3bb6ac6227502d010993ac967d1aef00f0c8e038de2e4d3bc2ec368af2e9f1" +
        "0a6f1eda4f7262f136420c07c331b871bf139f74f3010e3c4fe57df3afb71683";

    private static readonly BigInteger Modulus =
        BigInteger.Parse("0" + ModulusHex, System.Globalization.NumberStyles.HexNumber);

    private static readonly BigInteger Exponent = 0x10001;

    /// <summary>RSA 分块长度（模长 1024 位）。</summary>
    private const int BlockSize = 128;

    /// <summary>单块 RSA 明文上限（PKCS#1 v1.5 填充开销 11 字节）。</summary>
    private const int MaxPlainBlock = BlockSize - 11;

    /// <summary>生成 16 字节随机密钥（随报文一起加密传输）。</summary>
    internal static byte[] GenerateKey()
    {
        var key = new byte[16];
        RandomNumberGenerator.Fill(key);
        return key;
    }

    /// <summary>加密请求报文并返回 base64 文本。</summary>
    internal static string Encode(byte[] input, byte[] key)
    {
        if (key.Length != 16) throw new ArgumentException("key must be 16 bytes", nameof(key));

        var buf = new byte[16 + input.Length];
        Buffer.BlockCopy(key, 0, buf, 0, 16);
        Buffer.BlockCopy(input, 0, buf, 16, input.Length);

        var body = new byte[input.Length];
        Buffer.BlockCopy(buf, 16, body, 0, body.Length);
        XorTransform(body, XorDeriveKey(key, 4));
        Array.Reverse(body);
        XorTransform(body, XorClientKey);
        Buffer.BlockCopy(body, 0, buf, 16, body.Length);

        return Convert.ToBase64String(RsaEncrypt(buf));
    }

    /// <summary>解密响应报文。</summary>
    internal static byte[] Decode(string input, byte[] key)
    {
        if (key.Length != 16) throw new ArgumentException("key must be 16 bytes", nameof(key));

        var data = Convert.FromBase64String(input);
        data = RsaDecrypt(data);
        if (data.Length < 16) throw new InvalidDataException("m115 payload is too short");

        var output = new byte[data.Length - 16];
        Buffer.BlockCopy(data, 16, output, 0, output.Length);
        XorTransform(output, XorDeriveKey(data.AsSpan(0, 16).ToArray(), 12));
        Array.Reverse(output);
        XorTransform(output, XorDeriveKey(key, 4));
        return output;
    }

    private static byte[] XorDeriveKey(byte[] seed, int size)
    {
        var key = new byte[size];
        for (var i = 0; i < size; i++)
        {
            key[i] = (byte)((seed[i] + XorKeySeed[size * i]) & 0xff);
            key[i] ^= XorKeySeed[size * (size - i - 1)];
        }
        return key;
    }

    private static void XorTransform(byte[] data, byte[] key)
    {
        var mod = data.Length % 4;
        if (mod > 0)
        {
            for (var i = 0; i < mod; i++) data[i] ^= key[i % key.Length];
        }
        for (var i = mod; i < data.Length; i++) data[i] ^= key[(i - mod) % key.Length];
    }

    private static byte[] RsaEncrypt(byte[] input)
    {
        using var output = new MemoryStream();
        for (var offset = 0; offset < input.Length; offset += MaxPlainBlock)
        {
            var size = Math.Min(MaxPlainBlock, input.Length - offset);
            var slice = input.AsSpan(offset, size).ToArray();
            output.Write(RsaEncryptBlock(slice));
        }
        return output.ToArray();
    }

    private static byte[] RsaEncryptBlock(byte[] input)
    {
        var padSize = BlockSize - input.Length - 3;
        var buf = new byte[BlockSize];
        buf[0] = 0;
        buf[1] = 2;

        var pad = RandomNumberGenerator.GetBytes(padSize);
        for (var i = 0; i < padSize; i++) buf[2 + i] = (byte)(pad[i] % 0xff + 0x01);
        buf[padSize + 2] = 0;
        Buffer.BlockCopy(input, 0, buf, padSize + 3, input.Length);

        var msg = new BigInteger(buf, isUnsigned: true, isBigEndian: true);
        var encrypted = BigInteger.ModPow(msg, Exponent, Modulus);
        return ToFixedLength(encrypted, BlockSize);
    }

    private static byte[] RsaDecrypt(byte[] input)
    {
        using var output = new MemoryStream();
        for (var offset = 0; offset < input.Length; offset += BlockSize)
        {
            var size = Math.Min(BlockSize, input.Length - offset);
            var block = input.AsSpan(offset, size).ToArray();
            // 该方案加解密使用同一模幂（Go 参考实现如此）。
            var plain = BigInteger.ModPow(
                new BigInteger(block, isUnsigned: true, isBigEndian: true), Exponent, Modulus);
            var bytes = plain.ToByteArray(isUnsigned: true, isBigEndian: true);

            // 去掉 PKCS#1 v1.5 的 0x00 分隔符前缀。
            var start = -1;
            for (var i = 1; i < bytes.Length; i++)
            {
                if (bytes[i] != 0) continue;
                start = i + 1;
                break;
            }
            if (start >= 0 && start < bytes.Length)
                output.Write(bytes, start, bytes.Length - start);
        }
        return output.ToArray();
    }

    private static byte[] ToFixedLength(BigInteger value, int length)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length == length) return bytes;
        var result = new byte[length];
        if (bytes.Length > length)
        {
            Buffer.BlockCopy(bytes, bytes.Length - length, result, 0, length);
        }
        else
        {
            Buffer.BlockCopy(bytes, 0, result, length - bytes.Length, bytes.Length);
        }
        return result;
    }
}
