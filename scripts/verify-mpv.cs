#:property PublishAot=false
using System.Reflection;
using System.Text.Json;
using System.Net.Http.Json;

// Only run against a fresh verify-workflow.mjs fixture, with mpv.exe on PATH.
var url = Environment.GetEnvironmentVariable("BASE")!;
if (new Uri(url).Host != "127.0.0.1") throw new ArgumentException("Expected isolated loopback server");
var ids = JsonSerializer.Deserialize<long[]>(File.ReadAllText(args[1]))!;
var assembly = Assembly.LoadFrom(args[0]);
var type = assembly.GetType("OpenList.Desktop.Services.OpenListApiClient", true)!;
using dynamic client = Activator.CreateInstance(type)!;
client.ServerUrl = url;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
await client.LoginAsync("admin", Environment.GetEnvironmentVariable("ADMIN_PASS"), null, timeout.Token);
using var http = new HttpClient();
http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", (string)client.Token);
async Task<JsonElement> State()
{
    var result = await http.GetFromJsonAsync<JsonElement>($"{url}/api/media/items/{ids[0]}/file-states", timeout.Token);
    return result.GetProperty("data").EnumerateArray().SingleOrDefault(f => f.GetProperty("file_id").GetInt64() == ids[1]);
}
using (var early = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
{
    Task play = client.PlayWithMpvAsync(ids[0], ids[1], early.Token);
    while (!play.IsCompleted)
    {
        await Task.Delay(300, timeout.Token);
        var current = await State();
        if (current.ValueKind == JsonValueKind.Object && current.GetProperty("position_seconds").GetInt64() is > 0 and < 6) break;
    }
    early.Cancel();
    try { await play; } catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
    var paused = await State();
    if (paused.GetProperty("watched").GetBoolean() || paused.GetProperty("position_seconds").GetInt64() <= 0)
        throw new Exception("Interrupted playback did not retain progress");
    Console.WriteLine("PASS mpv interrupted playback retained progress");
}
await client.PlayWithMpvAsync(ids[0], ids[1], timeout.Token);
var file = await State();
if (file.GetProperty("duration_seconds").GetInt64() < 6 || !file.GetProperty("watched").GetBoolean() ||
    file.GetProperty("position_seconds").GetInt64() != 0) throw new Exception("Missing completion");
Console.WriteLine("PASS mpv completed and cleared resume position");
