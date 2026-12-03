using System.Text;
using OpenList.Drivers.Cloud.Pan115;

namespace OpenList.Tests;

/// <summary>
/// 115 离线下载报文加密的回归测试。
/// <para>
/// 注意：m115 的 Encode / Decode 不是互逆操作 —— Encode 用公钥指数加密「请求」，
/// Decode 用同一指数还原「服务端用私钥签出的响应」，因此这里只校验结构约束。
/// </para>
/// </summary>
public sealed class M115CryptoTests
{
    [Test]
    public async Task GenerateKey_returns_16_bytes()
    {
        var key = M115Crypto.GenerateKey();
        await Assert.That(key.Length).IsEqualTo(16);
    }

    [Test]
    public async Task Encode_produces_base64_of_fixed_rsa_blocks()
    {
        var key = M115Crypto.GenerateKey();
        var payload = Encoding.UTF8.GetBytes(new string('a', 200));

        var encoded = M115Crypto.Encode(payload, key);
        var raw = Convert.FromBase64String(encoded);

        // 16 字节密钥头 + 200 字节明文按 117 字节分块，RSA 每块输出 128 字节。
        await Assert.That(raw.Length).IsEqualTo(2 * 128);
    }

    [Test]
    public async Task Encode_is_randomized_by_key()
    {
        var payload = Encoding.UTF8.GetBytes("{\"ac\":\"add_task_urls\"}");
        var first = M115Crypto.Encode(payload, M115Crypto.GenerateKey());
        var second = M115Crypto.Encode(payload, M115Crypto.GenerateKey());

        await Assert.That(first).IsNotEqualTo(second);
    }

    [Test]
    public async Task Decode_rejects_non_base64_input()
    {
        var key = M115Crypto.GenerateKey();
        await Assert.That(() => M115Crypto.Decode("not base64", key)).Throws<FormatException>();
    }
}
