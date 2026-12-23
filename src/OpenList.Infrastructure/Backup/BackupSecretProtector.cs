using System.Security.Cryptography;
using System.Text;
using OpenList.Core.Configuration;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// 定时备份加密密码的本机封装（AES-GCM，密钥保存在数据库目录旁的
/// <c>backup-plan.key</c>，不进入数据库备份包）。
/// <para>
/// 这样把数据库备份包拷到另一台机器或换掉密钥文件后，计划无法解出密码：
/// 执行器会停止并提示重新输入密码，而不是悄悄用明文导出。
/// </para>
/// </summary>
public sealed class BackupSecretProtector
{
    private const string Prefix = "v1:";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly string _keyFile;

    /// <summary>使用指定密钥文件路径创建封装器。</summary>
    public BackupSecretProtector(string keyFile)
    {
        if (string.IsNullOrWhiteSpace(keyFile)) throw new ArgumentException("Key file path is required.", nameof(keyFile));
        _keyFile = Path.GetFullPath(keyFile);
    }

    /// <summary>数据库配置对应的默认密钥文件路径（与数据库文件同目录）。</summary>
    public static string DefaultKeyFile(DatabaseConfig config)
    {
        var dbFile = string.IsNullOrWhiteSpace(config.DBFile) ? "data/data.db" : config.DBFile;
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbFile)) ?? AppContext.BaseDirectory;
        return Path.Combine(dir, "backup-plan.key");
    }

    /// <summary>密钥文件是否可用（存在且长度正确；不会创建新密钥）。</summary>
    public bool KeyAvailable
    {
        get
        {
            try
            {
                var info = new FileInfo(_keyFile);
                return info.Exists && info.Length == KeySize;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>封装明文密码；密钥文件缺失时首次生成。</summary>
    public string Seal(string plaintext)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintext);
        var key = LoadOrCreateKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plain, cipher, tag);
        var blob = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, blob, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, blob, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, blob, NonceSize + TagSize, cipher.Length);
        return Prefix + Convert.ToBase64String(blob);
    }

    /// <summary>
    /// 尝试解出密码。密钥文件缺失 / 损坏、密文格式错误或认证失败时返回 false，
    /// 不会创建密钥也不会回退为明文。
    /// </summary>
    public bool TryUnseal(string? sealedText, out string plaintext)
    {
        plaintext = string.Empty;
        if (string.IsNullOrWhiteSpace(sealedText) || !sealedText.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        byte[] key;
        try
        {
            if (!File.Exists(_keyFile)) return false;
            key = File.ReadAllBytes(_keyFile);
            if (key.Length != KeySize) return false;
        }
        catch
        {
            return false;
        }

        try
        {
            var blob = Convert.FromBase64String(sealedText[Prefix.Length..]);
            if (blob.Length <= NonceSize + TagSize) return false;
            var nonce = blob.AsSpan(0, NonceSize);
            var tag = blob.AsSpan(NonceSize, TagSize);
            var cipher = blob.AsSpan(NonceSize + TagSize);
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, cipher, tag, plain);
            plaintext = Encoding.UTF8.GetString(plain);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private byte[] LoadOrCreateKey()
    {
        try
        {
            if (File.Exists(_keyFile))
            {
                var existing = File.ReadAllBytes(_keyFile);
                if (existing.Length != KeySize)
                    throw new BackupException("Backup credential key file is corrupt; remove it or restore the original key before saving a new password.", 500);
                return existing;
            }

            var dir = Path.GetDirectoryName(_keyFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var key = RandomNumberGenerator.GetBytes(KeySize);
            try
            {
                using var fs = new FileStream(_keyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.Write(key);
                fs.Flush(true);
                return key;
            }
            catch (IOException) when (File.Exists(_keyFile))
            {
                // 并发创建：读取另一方写入的密钥。
                var existing = File.ReadAllBytes(_keyFile);
                if (existing.Length != KeySize)
                    throw new BackupException("Backup credential key file is corrupt.", 500);
                return existing;
            }
        }
        catch (BackupException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new BackupException("Could not read or create the backup credential key file: " + ex.Message, 500, ex);
        }
    }
}
