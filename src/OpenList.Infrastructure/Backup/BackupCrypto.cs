using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// 新完整备份使用的认证加密。每个 64 KiB 数据块有独立 nonce 与 tag，
/// 末块带 End 标记，因此截断、重排和任意密文篡改都能在解密时发现。
/// </summary>
internal static class BackupCrypto
{
    private const byte FinalChunkFlag = 1;
    private const byte IntermediateChunkFlag = 0;

    public static (string Salt, string Nonce, string Verifier) CreateParameters(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(FullBackupFormat.SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, FullBackupFormat.Pbkdf2Iterations, HashAlgorithmName.SHA256, FullBackupFormat.KeySize);
        var nonce = RandomNumberGenerator.GetBytes(FullBackupFormat.NonceSize);
        var verifier = Convert.ToBase64String(EncryptVerifier(key, nonce));
        return (Convert.ToBase64String(salt), Convert.ToBase64String(nonce), verifier);
    }

    public static byte[] DeriveKey(string password, string saltBase64, int iterations)
    {
        if (iterations < 100_000 || iterations > 2_000_000)
            throw new BackupException("Unsupported backup KDF iteration count.");
        var salt = Decode(saltBase64, FullBackupFormat.SaltSize, "salt");
        return Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, FullBackupFormat.KeySize);
    }

    public static void VerifyPassword(byte[] key, string nonceBase64, string verifierBase64)
    {
        try
        {
            var nonce = Decode(nonceBase64, FullBackupFormat.NonceSize, "nonce");
            var expected = Decode(verifierBase64, FullBackupFormat.TagSize + 1, "password verifier");
            var plain = new byte[1];
            var cipher = expected.AsSpan(0, 1);
            var tag = expected.AsSpan(1);
            using var aes = new AesGcm(key, FullBackupFormat.TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, "OpenList backup password verifier"u8);
            if (plain[0] != 1) throw new CryptographicException();
        }
        catch (CryptographicException)
        {
            throw new BackupException("Backup password is wrong or the encryption metadata is corrupted.");
        }
    }

    public static async Task EncryptAsync(Stream source, Stream destination, byte[] key, string nonceBase64, string associatedData, CancellationToken ct)
    {
        var baseNonce = Decode(nonceBase64, FullBackupFormat.NonceSize, "nonce");
        var context = Encoding.UTF8.GetBytes(associatedData);
        var buffer = new byte[FullBackupFormat.ChunkSize];
        var index = 0L;
        while (true)
        {
            var read = await ReadAtLeastAsync(source, buffer, buffer.Length, ct);
            var finalChunk = read < buffer.Length;
            var plain = buffer.AsMemory(0, read);
            var cipher = new byte[read];
            var tag = new byte[FullBackupFormat.TagSize];
            var nonce = ChunkNonce(baseNonce, index);
            using var aes = new AesGcm(key, FullBackupFormat.TagSize);
            aes.Encrypt(nonce, plain.Span, cipher, tag, ChunkAssociatedData(context, index, finalChunk));
            await WriteFrameAsync(destination, index, finalChunk, cipher, tag, ct);
            index++;
            if (finalChunk) break;
        }
    }

    public static async Task<long> DecryptAsync(Stream source, Stream destination, byte[] key, string nonceBase64, string associatedData, long maxBytes, CancellationToken ct)
    {
        var baseNonce = Decode(nonceBase64, FullBackupFormat.NonceSize, "nonce");
        var context = Encoding.UTF8.GetBytes(associatedData);
        var total = 0L;
        var expectedIndex = 0L;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var header = new byte[16];
            await ReadExactlyAsync(source, header, ct, "chunk header");
            var index = BitConverter.ToInt64(header.AsSpan(0, 8));
            var flags = header[8];
            var length = BitConverter.ToInt32(header.AsSpan(12, 4));
            if (index != expectedIndex || length < 0 || length > FullBackupFormat.ChunkSize ||
                (flags != IntermediateChunkFlag && flags != FinalChunkFlag) ||
                (expectedIndex == 0 && index != 0))
                throw new BackupException("Encrypted backup payload is corrupted or has an invalid chunk sequence.");

            var cipher = new byte[length];
            var tag = new byte[FullBackupFormat.TagSize];
            await ReadExactlyAsync(source, cipher, ct, "chunk body");
            await ReadExactlyAsync(source, tag, ct, "chunk tag");
            var plain = new byte[length];
            var finalChunk = flags == FinalChunkFlag;
            try
            {
                using var aes = new AesGcm(key, FullBackupFormat.TagSize);
                aes.Decrypt(ChunkNonce(baseNonce, index), cipher, tag, plain, ChunkAssociatedData(context, index, finalChunk));
            }
            catch (CryptographicException)
            {
                throw new BackupException("Backup payload authentication failed: wrong password, corruption or tampering.");
            }

            total += length;
            if (total > maxBytes) throw new BackupException("Backup payload exceeds the configured safety limit.");
            await destination.WriteAsync(plain, ct);
            expectedIndex++;
            if (finalChunk) break;
        }

        if (source.CanSeek && source.Position < source.Length)
            throw new BackupException("Encrypted backup payload contains trailing data after its final chunk.");
        return total;
    }

    public static byte[] ComputeManifestMac(byte[] key, string manifestJson)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes("OpenList backup manifest v1\u0000" + manifestJson));
    }

    private static byte[] EncryptVerifier(byte[] key, byte[] nonce)
    {
        var cipher = new byte[1];
        var tag = new byte[FullBackupFormat.TagSize];
        using var aes = new AesGcm(key, FullBackupFormat.TagSize);
        aes.Encrypt(nonce, [1], cipher, tag, "OpenList backup password verifier"u8);
        return [.. cipher, .. tag];
    }

    private static byte[] ChunkAssociatedData(byte[] context, long index, bool final)
    {
        var data = new byte[context.Length + 9];
        context.CopyTo(data, 0);
        BitConverter.TryWriteBytes(data.AsSpan(context.Length, 8), index);
        data[^1] = final ? FinalChunkFlag : IntermediateChunkFlag;
        return data;
    }

    private static byte[] ChunkNonce(byte[] baseNonce, long index)
    {
        var nonce = (byte[])baseNonce.Clone();
        var counter = BitConverter.GetBytes(index);
        for (var i = 0; i < 8; i++) nonce[4 + i] ^= counter[i];
        return nonce;
    }

    private static async Task WriteFrameAsync(Stream output, long index, bool final, byte[] cipher, byte[] tag, CancellationToken ct)
    {
        var header = new byte[16];
        BitConverter.TryWriteBytes(header.AsSpan(0, 8), index);
        header[8] = final ? FinalChunkFlag : IntermediateChunkFlag;
        BitConverter.TryWriteBytes(header.AsSpan(12, 4), cipher.Length);
        await output.WriteAsync(header, ct);
        await output.WriteAsync(cipher, ct);
        await output.WriteAsync(tag, ct);
    }

    private static async Task<int> ReadAtLeastAsync(Stream source, byte[] buffer, int requested, CancellationToken ct)
    {
        var total = 0;
        while (total < requested)
        {
            var read = await source.ReadAsync(buffer.AsMemory(total, requested - total), ct);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static async Task ReadExactlyAsync(Stream source, byte[] buffer, CancellationToken ct, string part)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await source.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) throw new BackupException($"Encrypted backup is truncated while reading {part}.");
            read += n;
        }
    }

    private static byte[] Decode(string value, int expectedLength, string name)
    {
        try
        {
            var bytes = Convert.FromBase64String(value);
            return bytes.Length != expectedLength
                ? throw new BackupException($"Invalid backup {name} length.")
                : bytes;
        }
        catch (FormatException)
        {
            throw new BackupException($"Invalid backup {name}.");
        }
    }
}
