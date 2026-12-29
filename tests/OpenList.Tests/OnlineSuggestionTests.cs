using System.Net;
using System.Net.Http.Json;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public class OnlineSuggestionTests
{
    private sealed class Mock(string reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = reply } } } })
            });
    }

    private static async Task<object> Call(string reply, bool tags = false)
    {
        using var client = new HttpClient(new Mock(reply));
        return await OnlineSuggestions.Ask(client, new Uri("https://example.invalid"), "dummy", "test",
            new { Query = "2020年以后评分至少8分还没看的科幻片" }, tags, default);
    }

    [Test]
    public async Task Filter_And_Deduplicated_Tags()
    {
        var result = await Call("""{"yearFrom":2021,"state":"fresh","ratingMin":8,"genre":"科幻"}""");
        await Assert.That((OnlineSuggestions.Filter)result).IsEqualTo(new OnlineSuggestions.Filter(2021,8,"fresh","科幻"));
        var tags = (OnlineSuggestions.Labels)await Call("""{"tags":["深海","深海"]}""", true);
        await Assert.That(tags.Tags.Single()).IsEqualTo("深海");
    }

    [Test]
    public async Task Extra_Commands_And_Invalid_Ranges_Are_Rejected()
    {
        foreach (var reply in new[] { """{"sql":"select","yearFrom":2021}""", """{"ratingMin":12}""", "bad" })
        {
            var rejected = false;
            try { await Call(reply); } catch (System.Text.Json.JsonException) { rejected = true; }
            await Assert.That(rejected).IsTrue();
        }
    }
}
