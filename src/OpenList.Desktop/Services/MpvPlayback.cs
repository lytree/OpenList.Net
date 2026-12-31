using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OpenList.Desktop.Localization;

namespace OpenList.Desktop.Services;

public sealed partial class OpenListApiClient
{
    public async Task RedeemMpvAsync(Guid code, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(_token) ||
            !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var server) || !server.IsLoopback)
            throw new ApiException(Localizer.Get("set.mpvLocal"));
        using var response = await SendAuthedAsync(HttpMethod.Post,
            ServerUrl.TrimEnd('/') + "/api/media/playback/mpv/consume", new { code }, ct);
        var target = await UnwrapAsync<long[]>(response, ct);
        await PlayWithMpvAsync(target[0], target[1], ct);
    }

    private const string ProtectedPlayback = "/api/media/playback/protected";
    private sealed record ProtectedMpvGrant(long ItemId, long FileId, string Url, string Token, DateTimeOffset ExpiresAt);
    public static bool IsProtectedMpvCode(string? code) =>
        code is { Length: 64 } && code.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public async Task RedeemProtectedMpvAsync(string code, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(_token) ||
            !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var server) || !server.IsLoopback ||
            server.Scheme is not ("http" or "https") || server.AbsolutePath != "/" ||
            server.UserInfo.Length != 0 || server.Query.Length != 0 || server.Fragment.Length != 0 ||
            server.Host is not ("localhost" or "127.0.0.1" or "[::1]") || !IsProtectedMpvCode(code))
            throw new ApiException(Localizer.Get("set.mpvLocal"));
        var origin = server.GetLeftPart(UriPartial.Authority);
        var actor = _token;
        // Never follow a redirect with a handoff code or a scoped grant.
        using var isolated = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        async Task<HttpResponseMessage> Post(string suffix, object payload, CancellationToken cancel)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, origin + ProtectedPlayback + suffix);
            request.Headers.TryAddWithoutValidation("Authorization", actor);
            request.Content = System.Net.Http.Json.JsonContent.Create(payload, options: JsonOpts);
            return await isolated.SendAsync(request, cancel);
        }
        using var response = await Post("/mpv/consume", new { code }, ct);
        var grant = await UnwrapAsync<ProtectedMpvGrant>(response, ct);
        if (!IsProtectedMpvCode(grant.Token)) throw new ApiException(Localizer.Get("set.mpvFailed"));
        try
        {
            if (grant.Url != ProtectedPlayback + "/mpv-stream" || grant.ItemId <= 0 || grant.FileId <= 0 ||
                grant.ExpiresAt <= DateTimeOffset.UtcNow || grant.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(15) ||
                _token != actor || ServerUrl.TrimEnd('/') != origin)
                throw new ApiException(Localizer.Get("set.mpvFailed"));
            await PlayMpvCoreAsync(grant.ItemId, grant.FileId, grant, ct);
        }
        finally
        {
            // The server also invalidates the capability on expiry, logout or the scope changing.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { using var revoked = await Post("/revoke", new { token = grant.Token }, timeout.Token); }
            catch (Exception) { /* Expiry and current server authorization remain authoritative. */ }
        }
    }

    public Task PlayWithMpvAsync(long itemId, long fileId, CancellationToken ct) =>
        PlayMpvCoreAsync(itemId, fileId, null, ct);

    private async Task PlayMpvCoreAsync(long itemId, long fileId, ProtectedMpvGrant? grant, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(_token) ||
            !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var server) || !server.IsLoopback)
            throw new ApiException(Localizer.Get("set.mpvLocal"));
        var actor = _token;
        var originalServer = ServerUrl;
        var root = ServerUrl.TrimEnd('/') + "/api/media";
        bool SameSession() => _token == actor && ServerUrl == originalServer;
        using var itemResponse = await SendAuthedAsync(HttpMethod.Get, $"{root}/items/{itemId}", null, ct);
        var item = await UnwrapAsync<JsonElement>(itemResponse, ct);
        var protectedItem = item.TryGetProperty("content_protected", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (protectedItem != (grant is not null)) throw new ApiException(Localizer.Get("set.mpvProtected"));
        if (!SameSession()) throw new ApiException(Localizer.Get("set.mpvLocal"));
        using var response = await SendAuthedAsync(HttpMethod.Get, $"{root}/items/{itemId}/files", null, ct);
        var files = await UnwrapAsync<JsonElement[]>(response, ct);
        var file = files.Single(f => f.GetProperty("id").GetInt64() == fileId);
        if (grant is not null && (!file.TryGetProperty("published_transport_available", out var available) ||
            available.ValueKind != JsonValueKind.True)) throw new ApiException(Localizer.Get("set.mpvProtected"));
        var path = grant is null ? Uri.EscapeDataString(file.GetProperty("path").GetString()!) : "";
        using var states = await SendAuthedAsync(HttpMethod.Get, $"{root}/items/{itemId}/file-states", null, ct);
        var progress = await UnwrapAsync<JsonElement[]>(states, ct);
        var resume = progress.Where(f => f.GetProperty("file_id").GetInt64() == fileId)
            .Select(f => f.GetProperty("position_seconds").GetInt64()).FirstOrDefault();
        if (!SameSession()) throw new ApiException(Localizer.Get("set.mpvLocal"));
        var session = Guid.NewGuid().ToString("N");
        var pipe = "openlist-" + session;
        var start = new ProcessStartInfo("mpv.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--no-config");
        start.ArgumentList.Add("--idle=yes");
        start.ArgumentList.Add("--load-scripts=no");
        start.ArgumentList.Add("--no-terminal");
        if (grant is not null)
        {
            // No external sidecars, scripts, playlist expansion, ytdl or MP4 external references.
            foreach (var option in new[] { "--ytdl=no", "--autoload-files=no", "--load-unsafe-playlists=no",
                "--sub-auto=no", "--audio-file-auto=no", "--demuxer=lavf", "--demuxer-lavf-format=mov",
                "--demuxer-lavf-o=enable_drefs=0,use_absolute_path=0" })
                start.ArgumentList.Add(option);
        }
        start.ArgumentList.Add(@"--input-ipc-server=\\.\pipe\" + pipe);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var ipc = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        long last = 0, duration = 0;
        bool completed = false;
        async Task Report(bool closing)
        {
            if (!SameSession() || last <= 0 && !completed) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var result = await SendAuthedAsync(HttpMethod.Post, root + "/watch/report", new
            {
                token = session, item_id = itemId, file_id = fileId, position_seconds = last, duration_seconds = duration > 0 ? (long?)duration : null, closing, completed = closing && completed
            }, timeout.Token);
            await UnwrapAsync<JsonElement>(result, timeout.Token);
        }
        try
        {
            await ipc.ConnectAsync(5000, ct);
            using var reader = new StreamReader(ipc, Encoding.UTF8, false, 4096, true);
            await using var writer = new StreamWriter(ipc, new UTF8Encoding(false), 4096, true) { AutoFlush = true, NewLine = "\n" };
            async Task<JsonElement> Send(params object[] command)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await writer.WriteLineAsync(JsonSerializer.Serialize(new { command, request_id = 1 }));
                while (await reader.ReadLineAsync(deadline.Token) is { } line)
                {
                    var message = JsonSerializer.Deserialize<JsonElement>(line);
                    if (message.TryGetProperty("event", out var kind) && kind.GetString() == "end-file")
                    {
                        completed = message.TryGetProperty("reason", out var reason) && reason.GetString() == "eof";
                        if (completed && duration > 0) last = duration;
                        throw new EndOfStreamException();
                    }
                    if (message.TryGetProperty("request_id", out var request) && request.GetInt32() == 1)
                    {
                        if (message.TryGetProperty("error", out var error) && error.GetString() != "success" &&
                            command[0] is not "get_property") throw new ApiException(Localizer.Get("set.mpvFailed"));
                        return message.TryGetProperty("data", out var value) ? value : default;
                    }
                }
                throw new EndOfStreamException();
            }
            // Protected playback gets only a file-scoped secret over IPC, never the general login JWT.
            if (!SameSession()) throw new ApiException(Localizer.Get("set.mpvLocal"));
            var headers = grant is null ? new[] { "Authorization: " + actor } :
                new[] { "X-OpenList-Playback-Grant: " + grant.Token };
            var url = grant is null ? $"{root}/items/{itemId}/stream?file={path}" :
                server.GetLeftPart(UriPartial.Authority) + grant.Url;
            await Send("set_property", "http-header-fields", headers);
            await Send("loadfile", url, "replace", -1, new { start = resume.ToString() });
            while (!process.HasExited)
            {
                if (!SameSession() || grant is not null && grant.ExpiresAt <= DateTimeOffset.UtcNow) break;
                await Task.Delay(last == 0 ? 250 : 2000, ct);
                if (duration == 0)
                {
                    var length = await Send("get_property", "duration");
                    if (length.ValueKind == JsonValueKind.Number) duration = (long)Math.Ceiling(length.GetDouble());
                }
                var position = await Send("get_property", "time-pos");
                if (position.ValueKind != JsonValueKind.Number || position.GetDouble() < 1) continue;
                var seconds = (long)position.GetDouble();
                if (seconds == last) continue;
                last = seconds;
                await Report(false);
            }
        }
        catch (IOException) when (last > 0) { }
        finally
        {
            if (!process.HasExited) process.Kill();
            await Report(true);
        }
        if (last == 0 && !completed) throw new ApiException(Localizer.Get("set.mpvFailed"));
    }
}
