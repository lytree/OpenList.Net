using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

internal static class OnlineSuggestions
{
    internal record Request(string? Query, long? ItemId, bool IncludeOverview = false);
    internal record Filter(int? YearFrom, double? RatingMin, string? State, string? Genre);
    internal record Labels(string[] Tags);
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, NumberHandling = JsonNumberHandling.Strict
    };
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 65536 };

    private static bool Safe(string? text) => text is {Length: > 0 and <= 2048}
        && !text.Any(char.IsControl) && !text.Contains('/') && !text.Contains('\\');
    private static bool Label(string? text) => Safe(text) && text!.Length <= 128 &&
        !string.IsNullOrWhiteSpace(text) && text.All(c => char.IsLetterOrDigit(c) || " -·_".Contains(c));

    internal static async Task<object> Ask(HttpClient client, Uri endpoint, string key, string model,
        object data, bool tags, CancellationToken ct)
    {
        var schema = tags ? "Return JSON only: {tags:string[]}, up to 50 short labels." :
            "Return JSON only: {yearFrom:int|null,ratingMin:number|null,state:fresh|played|null,genre:string|null}. Year is inclusive.";
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new { model, messages = new[] {
                new { role = "system", content = schema },
                new { role = "user", content = JsonSerializer.Serialize(data) }
            } })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await client.SendAsync(req, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var content = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;
        if (tags)
        {
            var list = JsonSerializer.Deserialize<Labels>(content, Strict)?.Tags;
            if (list is not {Length: > 0 and <= 50} || !list.All(Label)) throw new JsonException();
            return new Labels(list.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        var f = JsonSerializer.Deserialize<Filter>(content, Strict);
        if (f is null || f == new Filter(null,null,null,null) || f.YearFrom is < 1800 or > 2200 ||
            f.RatingMin is < 0 or > 10 || f.State is not (null or "fresh" or "played") ||
            (f.Genre != null && !Label(f.Genre))) throw new JsonException();
        return f;
    }

    internal static void MapSuggestions(this RouteGroupBuilder g)
    {
        var enabled = Environment.GetEnvironmentVariable("OPENLIST_AI_ENABLED") == "1";
        var key = Environment.GetEnvironmentVariable("OPENLIST_AI_KEY");
        var model = Environment.GetEnvironmentVariable("OPENLIST_AI_MODEL");
        var url = Environment.GetEnvironmentVariable("OPENLIST_AI_URL");
        if (!enabled || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "https" ||
            endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "") return;
        g.MapGet("/ai/status", (ClaimsPrincipal principal) => Results.Ok(Resp<bool>.Ok(principal.ToUser().IsAdmin())));
        g.MapPost("/ai/suggest", async (Request input, ClaimsPrincipal principal, IMediaLibraryService libs,
            OpenListDbContext db, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if (!user.IsAdmin()) return Results.StatusCode(403);
            object data;
            if (input.ItemId is long id)
            {
                var item = (await libs.GetItemAsync(id, user, ct)).Data;
                if (item == null || await db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == item.LibraryId && p.Offline, ct))
                    return Results.NotFound();
                var overview = input.IncludeOverview ? item.Overview : null;
                if (!Safe(item.Title) || !item.Genres.All(Safe) || (overview != null && !Safe(overview)))
                    return Results.BadRequest();
                data = overview == null ? new { item.Title, item.Genres } : new { item.Title, item.Genres, overview };
            }
            else if (Safe(input.Query)) data = new { input.Query };
            else return Results.BadRequest();
            try
            {
                var result = await Ask(Client, endpoint, key, model, data, input.ItemId != null, ct);
                return Results.Ok(Resp<object>.Ok(result));
            }
            catch (Exception) { return Results.Ok(Resp.Fail("Suggestions unavailable", 503)); }
        });
    }
}
