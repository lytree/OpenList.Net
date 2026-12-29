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

    public async Task PlayWithMpvAsync(long itemId, long fileId, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(_token) ||
            !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var server) || !server.IsLoopback)
            throw new ApiException(Localizer.Get("set.mpvLocal"));
        var root = ServerUrl.TrimEnd('/') + "/api/media";
        using var response = await SendAuthedAsync(HttpMethod.Get, $"{root}/items/{itemId}/files", null, ct);
        var files = await UnwrapAsync<JsonElement[]>(response, ct);
        var file = files.Single(f => f.GetProperty("id").GetInt64() == fileId);
        var path = Uri.EscapeDataString(file.GetProperty("path").GetString()!);
        using var states = await SendAuthedAsync(HttpMethod.Get, $"{root}/items/{itemId}/file-states", null, ct);
        var progress = await UnwrapAsync<JsonElement[]>(states, ct);
        var resume = progress.Where(f => f.GetProperty("file_id").GetInt64() == fileId)
            .Select(f => f.GetProperty("position_seconds").GetInt64()).FirstOrDefault();
        var session = Guid.NewGuid().ToString("N");
        var pipe = "openlist-" + session;
        var start = new ProcessStartInfo("mpv.exe") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--no-config");
        start.ArgumentList.Add("--idle=yes");
        start.ArgumentList.Add("--load-scripts=no");
        start.ArgumentList.Add("--no-terminal");
        start.ArgumentList.Add(@"--input-ipc-server=\\.\pipe\" + pipe);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        using var ipc = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        long last = 0, duration = 0;
        bool completed = false;
        async Task Report(bool closing)
        {
            if (last <= 0 && !completed) return;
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
            // 认证信息仅通过本次进程的 IPC 发送，不出现在命令行和播放地址中。
            await Send("set_property", "http-header-fields", new[] { "Authorization: " + _token });
            await Send("loadfile", $"{root}/items/{itemId}/stream?file={path}", "replace", -1, new { start = resume.ToString() });
            while (!process.HasExited)
            {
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
