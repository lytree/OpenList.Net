using OpenList.Media.Domain;

namespace OpenList.Tests;

/// <summary>
/// 字段所有权（<see cref="MediaFieldOwners"/>）的纯函数用例：
/// 优先级与「谁能写谁」是刮削不覆盖人工修正的唯一依据，必须锁死。
/// </summary>
public class MediaFieldOwnerTests
{
    [Test]
    public async Task Rank_Orders_Manual_Above_Nfo_Above_Provider()
    {
        await Assert.That(MediaFieldOwners.Rank(MediaFieldOwners.Manual))
            .IsGreaterThan(MediaFieldOwners.Rank(MediaFieldOwners.Nfo));
        await Assert.That(MediaFieldOwners.Rank(MediaFieldOwners.Nfo))
            .IsGreaterThan(MediaFieldOwners.Rank("tmdb"));
        await Assert.That(MediaFieldOwners.Rank(null)).IsEqualTo(0);
    }

    [Test]
    public async Task CanWrite_Blocks_Lower_Priority_Sources()
    {
        var owners = new Dictionary<string, string>
        {
            ["title"] = MediaFieldOwners.Manual,
            ["year"] = MediaFieldOwners.Nfo,
        };

        await Assert.That(MediaFieldOwners.CanWrite(owners, "title", "tmdb")).IsFalse();
        await Assert.That(MediaFieldOwners.CanWrite(owners, "title", MediaFieldOwners.Nfo)).IsFalse();
        await Assert.That(MediaFieldOwners.CanWrite(owners, "title", MediaFieldOwners.Manual)).IsTrue();

        await Assert.That(MediaFieldOwners.CanWrite(owners, "year", "tmdb")).IsFalse();
        await Assert.That(MediaFieldOwners.CanWrite(owners, "year", MediaFieldOwners.Nfo)).IsTrue();

        // 没有记录的字段任何来源都可以写。
        await Assert.That(MediaFieldOwners.CanWrite(owners, "overview", "tmdb")).IsTrue();
    }

    [Test]
    public async Task Parse_And_Serialize_RoundTrip_And_Tolerate_Garbage()
    {
        var json = MediaFieldOwners.Serialize(new Dictionary<string, string>
        {
            ["title"] = MediaFieldOwners.Manual,
        });
        await Assert.That(json).IsNotNull();
        await Assert.That(MediaFieldOwners.Parse(json!).GetValueOrDefault("title"))
            .IsEqualTo(MediaFieldOwners.Manual);

        await Assert.That(MediaFieldOwners.Parse("not json").Count).IsEqualTo(0);
        await Assert.That(MediaFieldOwners.Serialize(new Dictionary<string, string>())).IsNull();
    }
}
