using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Drivers;
using OpenList.Infrastructure.Transcode;

namespace OpenList.Server.Hosting;

/// <summary>Only FFmpeg receives the loopback capability. Cloud credentials never enter its arguments.</summary>
internal sealed class RemoteVideoInput : IRemoteVideoInput, IHostedService, IAsyncDisposable
{
    private sealed record Source(long Size, ProxyRangeReader Read);
    private const int Block = 1024 * 1024;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 96 * Block });
    private WebApplication? _host;
    private string? _origin;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        _host = builder.Build();
        _host.MapMethods("/{token}", ["GET", "HEAD"], Serve);
        await _host.StartAsync(cancellationToken);
        _origin = _host.Urls.Single();
    }

    public string? Register(long size, ProxyRangeReader reader)
    {
        if (_origin is null || size < 1) return null;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        _cache.Set(token, new Source(size, reader), new MemoryCacheEntryOptions().SetSize(4096).SetSlidingExpiration(TimeSpan.FromMinutes(10)));
        return _origin + "/" + token;
    }

    private async Task Serve(string token, HttpContext ctx, CancellationToken ct)
    {
        if (!_cache.TryGetValue<Source>(token, out var source) || source is null) { ctx.Response.StatusCode = 404; return; }
        var range = ctx.Request.GetTypedHeaders().Range?.Ranges.FirstOrDefault();
        var start = range?.From ?? (range?.To is long suffix ? Math.Max(0, source.Size - suffix) : 0);
        var end = range?.From is null ? source.Size - 1 : Math.Min(range.To ?? long.MaxValue, source.Size - 1);
        if (start < 0 || start > end) { ctx.Response.StatusCode = 416; return; }
        ctx.Response.Headers.AcceptRanges = "bytes";
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength = end - start + 1;
        if (range != null)
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{source.Size}";
        }
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        while (start <= end)
        {
            ct.ThrowIfCancellationRequested();
            var offset = start / Block * Block;
            var key = (token, offset);
            if (!_cache.TryGetValue<byte[]>(key, out var data) || data is null)
            {
                data = new byte[(int)Math.Min(Block, source.Size - offset)];
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        await using var stream = await source.Read(offset, data.Length, ct);
                        await stream.ReadExactlyAsync(data, ct);
                        break;
                    }
                    catch (Exception ex) when (attempt < 2 && ex is IOException or HttpRequestException)
                    {
                        await Task.Delay(250 << attempt, ct);
                    }
                }
                _cache.Set(key, data, new MemoryCacheEntryOptions().SetSize(data.Length).SetSlidingExpiration(TimeSpan.FromMinutes(2)));
            }
            var skip = (int)(start - offset);
            var count = (int)Math.Min(data.Length - skip, end - start + 1);
            await ctx.Response.Body.WriteAsync(data.AsMemory(skip, count), ct);
            start += count;
        }
    }

    public Task StopAsync(CancellationToken ct) => _host?.StopAsync(ct) ?? Task.CompletedTask;
    public async ValueTask DisposeAsync()
    {
        if (_host is not null) { await _host.DisposeAsync(); _host = null; }
        _cache.Dispose();
    }
}
