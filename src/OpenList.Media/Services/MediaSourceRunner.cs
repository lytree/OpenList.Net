using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Jint;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

public static class MediaSourceRunner
{
    private sealed record ScriptJob(string Script, MediaSourceInput Input);
    private static readonly SemaphoreSlim Workers = new(2);
    private static readonly SemaphoreSlim Network = new(1);
    private static readonly Lazy<List<IMediaSourcePlugin>> Plugins = new(LoadPlugins);

    internal static string[] PluginIds => Plugins.Value.Select(p => p.Id).ToArray();

    private static string[] Allowed(string key) => (Environment.GetEnvironmentVariable(key) ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static List<IMediaSourcePlugin> LoadPlugins()
    {
        var plugins = new List<IMediaSourcePlugin>();
        foreach (var file in Allowed("OPENLIST_MEDIA_PLUGINS"))
        {
            if (Path.GetFileName(file) != file || !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            var path = Path.Combine(AppContext.BaseDirectory, "media-plugins", file);
            if (!File.Exists(path)) continue;
            var assembly = Assembly.LoadFrom(path);
            foreach (var type in assembly.GetExportedTypes().Where(t => !t.IsAbstract && typeof(IMediaSourcePlugin).IsAssignableFrom(t)))
                if (Activator.CreateInstance(type) is IMediaSourcePlugin plugin) plugins.Add(plugin);
        }
        return plugins;
    }

    public static async Task WorkerAsync()
    {
        try
        {
            var job = JsonSerializer.Deserialize<ScriptJob>(await Console.In.ReadToEndAsync(), LibraryExtraction.Json)!;
            var engine = new Engine(o => o.Strict().DisableStringCompilation().LimitRecursion(32)
                .MaxStatements(50000).LimitMemory(8_000_000).TimeoutInterval(TimeSpan.FromMilliseconds(500)));
            engine.SetValue("payload", JsonSerializer.Serialize(job.Input, LibraryExtraction.Json));
            var result = engine.Evaluate("const input = JSON.parse(payload);\n" + job.Script +
                "\n;String(extract(input)?.[input.key] ?? '')").AsString();
            if (result.Length > 4096) throw new FormatException();
            await Console.Out.WriteAsync(JsonSerializer.Serialize(result));
        }
        catch { Environment.ExitCode = 1; }
    }

    private static async Task<string?> RunScriptAsync(ScriptJob job, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("OPENLIST_MEDIA_SCRIPTS") != "1") throw new InvalidOperationException("Scripts disabled");
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException();
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        info.ArgumentList.Add("--media-script-worker");
        foreach (var key in info.Environment.Keys.ToArray())
            if (!new[] { "SystemRoot", "PATH", "DOTNET_ROOT", "TEMP", "TMP", "HOME" }.Contains(key, StringComparer.OrdinalIgnoreCase))
                info.Environment.Remove(key);
        info.Environment["DOTNET_GCHeapHardLimit"] = "8000000";
        await Workers.WaitAsync(ct);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var process = Process.Start(info) ?? throw new InvalidOperationException();
            try
            {
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(job, LibraryExtraction.Json).AsMemory(), deadline.Token);
                process.StandardInput.Close();
                var read = process.StandardOutput.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                if (process.ExitCode != 0) throw new InvalidOperationException("Script failed");
                return JsonSerializer.Deserialize<string>(await read);
            }
            finally { if (!process.HasExited) process.Kill(true); }
        }
        finally { Workers.Release(); }
    }

    private static bool PublicIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] is > 0 and < 224 and not (10 or 127)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 169 && b[1] == 254) && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 192 && b[1] is 0 or 168) && !(b[0] == 198 && b[1] is 18 or 19);
    }

    private static readonly HttpClient Web = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            var address = addresses.FirstOrDefault(PublicIPv4) ?? throw new HttpRequestException("Blocked address");
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(address, 443, ct);
                return new NetworkStream(socket, true);
            }
            catch { socket.Dispose(); throw; }
        }
    }) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };

    // Access is serialized by Network. Keep only a small number of successful responses.
    private static readonly Dictionary<Uri, (DateTimeOffset Until, string Text)> Pages = new();

    private static async Task<string> PageAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme != "https" || uri.Port != 443 || uri.UserInfo.Length > 0 ||
            !Allowed("OPENLIST_MEDIA_HOSTS").Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Host not allowed");
        await Network.WaitAsync(ct);
        try
        {
            if (Pages.TryGetValue(uri, out var page) && page.Until > DateTimeOffset.UtcNow) return page.Text;
            for (var attempt = 0; ; attempt++)
            {
                await Task.Delay(attempt == 0 ? 500 : 1500, ct);
                try
                {
                    using var response = await Web.GetAsync(uri, ct);
                    response.EnsureSuccessStatusCode();
                    var html = await response.Content.ReadAsStringAsync(ct);
                    if (Pages.Count >= 16) Pages.Remove(Pages.MinBy(pair => pair.Value.Until).Key);
                    Pages[uri] = (DateTimeOffset.UtcNow.AddMinutes(5), html);
                    return html;
                }
                catch (HttpRequestException ex) when (attempt == 0 && !ct.IsCancellationRequested &&
                    (ex.StatusCode is null or HttpStatusCode.RequestTimeout || (int)ex.StatusCode.Value >= 500)) { }
            }
        }
        finally { Network.Release(); }
    }

    private static async Task<string?> HtmlAsync(LibraryField field, MediaSourceInput input, CancellationToken ct)
    {
        var url = field.Url.Replace("{title}", Uri.EscapeDataString(input.Title)).Replace("{filename}", Uri.EscapeDataString(input.FileName));
        var uri = new Uri(url, UriKind.Absolute);
        var parser = new HtmlParser();
        if (!string.IsNullOrWhiteSpace(field.SearchSelector))
        {
            using var search = parser.ParseDocument(await PageAsync(uri, ct));
            var href = search.QuerySelector(field.SearchSelector)?.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href)) return null;
            uri = new Uri(uri, href);
        }
        using var doc = parser.ParseDocument(await PageAsync(uri, ct));
        return doc.QuerySelector(field.Selector)?.TextContent.Trim();
    }

    internal static async Task<string?> RunAsync(LibraryField field, MediaSourceInput input, bool offline, CancellationToken ct)
    {
        if (field.Source == "javascript") return await RunScriptAsync(new(field.Script, input), ct);
        if (offline) throw new InvalidOperationException("Offline library");
        if (field.Source == "html") return await HtmlAsync(field, input, ct);
        var plugin = Plugins.Value.FirstOrDefault(p => p.Id == field.Selector) ?? throw new InvalidOperationException("Unknown plugin");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        return await Task.Run(() => plugin.ExtractAsync(input, deadline.Token), deadline.Token).WaitAsync(deadline.Token);
    }
}
