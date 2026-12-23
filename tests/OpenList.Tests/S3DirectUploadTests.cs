using System.Text.Json;
using OpenList.Core.Drivers;
using OpenList.Drivers.S3;

namespace OpenList.Tests;

public class S3DirectUploadTests
{
    private static async Task<S3Driver> Create(bool enabled = false, bool ssl = true, bool temporary = false, HttpClient? client = null)
    {
        var driver = new S3Driver { Transport = client };
        await driver.InitAsync(new DriverConfig
        {
            Addition = JsonSerializer.Serialize(new
            {
                endpoint = "https://storage.example.org", bucket = "media-test", root_folder_path = "/photos",
                access_key_id = Guid.NewGuid().ToString("N"), secret_access_key = Guid.NewGuid().ToString("N"),
                session_token = temporary ? Guid.NewGuid().ToString("N") : null,
                direct_upload = enabled, use_ssl = ssl,
            }),
        });
        return driver;
    }

    private sealed class ObjectHandler(string id) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Minio 在尚无区域缓存时先执行 HeadBucket。
            if (request.Method == HttpMethod.Head && request.RequestUri!.AbsolutePath == "/media-test/")
            {
                var bucket = new HttpResponseMessage(global::System.Net.HttpStatusCode.OK) { RequestMessage = request };
                bucket.Headers.TryAddWithoutValidation("x-amz-bucket-region", "us-east-1");
                return Task.FromResult(bucket);
            }
            if (request.Method != HttpMethod.Head || request.RequestUri!.AbsolutePath != "/media-test/photos/test.txt")
                throw new InvalidOperationException("unexpected S3 request");
            var response = new HttpResponseMessage(global::System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([]),
                RequestMessage = request,
            };
            response.Content.Headers.ContentLength = 42;
            response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
            response.Headers.TryAddWithoutValidation(S3Driver.UploadHeader, id);
            return Task.FromResult(response);
        }
    }

    [Test]
    public async Task VerifyUsesHeadSizeAndUploadIdentity()
    {
        var id = Guid.NewGuid().ToString("N");
        using var client = new HttpClient(new ObjectHandler(id));
        using var driver = await Create(true, client: client);
        await Assert.That(await driver.VerifyAsync("/test.txt", 42, id, default)).IsTrue();
        await Assert.That(await driver.VerifyAsync("/test.txt", 41, id, default)).IsFalse();
        await Assert.That(await driver.VerifyAsync("/test.txt", 42, Guid.NewGuid().ToString("N"), default)).IsFalse();
    }

    [Test]
    public async Task OnlyExplicitHttpsMount()
    {
        using var off = await Create();
        using var insecure = await Create(true, false);
        using var temporary = await Create(true, true, true);
        await Assert.That(off.DirectUploadEnabled).IsFalse();
        await Assert.That(insecure.DirectUploadEnabled).IsFalse();
        await Assert.That(temporary.DirectUploadEnabled).IsFalse();
    }

    [Test]
    public async Task SignsSingleKeyAndRequiredHeaders()
    {
        using var driver = await Create(true);
        var info = await driver.SignAsync("/一 a+#%.txt", 42, new string('a', 64), default);
        var uri = new Uri(info.Url);
        var query = global::System.Web.HttpUtility.ParseQueryString(uri.Query);
        await Assert.That(uri.AbsolutePath).IsEqualTo("/media-test/photos/%E4%B8%80%20a%2B%23%25.txt");
        await Assert.That(query["X-Amz-SignedHeaders"]).IsEqualTo("content-length;host;if-none-match;x-amz-checksum-sha256;x-amz-meta-openlist-id");
        await Assert.That(query["X-Amz-Expires"]).IsEqualTo("300");
        await Assert.That(info.Headers["If-None-Match"]).IsEqualTo("*");
        await Assert.That(info.Headers.ContainsKey("content-length")).IsFalse();
        await Assert.That(info.Url.Contains(driver.Addition.SecretAccessKey)).IsFalse();
        var id = info.Headers[S3Driver.UploadHeader];
        await Assert.That(S3Driver.Matches(new() { ["X-Amz-Meta-Openlist-Id"] = id }, id)).IsTrue();
        await Assert.That(S3Driver.Matches(new() { ["openlist-id"] = "other" }, id)).IsFalse();
        await Assert.ThrowsAsync<ArgumentException>(() => driver.SignAsync("/a", 1, "", default));
        await Assert.ThrowsAsync<ArgumentException>(() => driver.SignAsync("/a", S3Driver.MaxDirectBytes + 1, new string('b', 64), default));
    }
}
