using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenList.Media.Providers;

/// <summary>
/// Migration boundary for already registered first-party metadata providers. Uses the same
/// instance and configuration store; neither credentials nor arbitrary artwork URLs enter the SDK.
/// No provider registration or business writes are performed by this adapter.
/// </summary>
public sealed class OfficialScraperSdkAdapter : IScraperPlugin
{
    private const int MaximumArtworkBytes = 16 * 1024 * 1024;
    private readonly IMetadataProvider _provider;
    private readonly string _instanceId;
    private readonly long _revision;
    private readonly Func<CancellationToken, Task<bool>> _validate;
    private readonly IReadOnlyList<string>? _trustedHints;
    private readonly Func<string, CancellationToken, Task<byte[]?>>? _trustedCodeArtwork;
    private readonly Dictionary<string, ArtworkGrant> _grants = new(StringComparer.Ordinal);
    private sealed record ArtworkGrant(string SourceId, string Path, DateTimeOffset Expiry);
    public static IReadOnlyList<string> SupportedSources { get; } = Array.AsReadOnly(new[] { "tmdb", "code" });

    public OfficialScraperSdkAdapter(IMetadataProvider provider, string instanceId, long revision,
        Func<CancellationToken, Task<bool>> validate, IReadOnlyList<string>? trustedHints = null,
        Func<string, CancellationToken, Task<byte[]?>>? trustedCodeArtwork = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(validate);
        if (!SupportedSources.Contains(provider.Name, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(instanceId) || revision <= 0)
            throw PluginErrors.InvalidRequest("Invalid official scraper binding.");
        _provider = provider;
        _instanceId = instanceId;
        _revision = revision;
        _validate = validate;
        _trustedHints = trustedHints?.ToArray();
        _trustedCodeArtwork = trustedCodeArtwork;
    }

    private async Task CheckAsync(PluginInvocationContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.InstanceId != _instanceId || context.ConfigurationRevision != _revision || context.Settings.Count != 0)
            throw PluginErrors.Conflict("Scraper binding changed.");
        if (!await _validate(ct)) throw PluginErrors.Conflict("Scraper binding no longer authorized.");
        if (!await _provider.IsConfiguredAsync(ct)) throw PluginErrors.NotConfigured("Official scraper is not configured.");
    }

    private void CheckSource(string source, string id)
    {
        if (source != _provider.Name || string.IsNullOrWhiteSpace(id) || id.Length > 160 ||
            id.Any(char.IsControl) || id.Contains('/') || id.Contains('\\') || id.Contains('?') || id.Contains('#') || id.Contains(':'))
            throw PluginErrors.InvalidRequest("Invalid or foreign scraper identity.");
        if (source == "tmdb" && (!long.TryParse(id, out var number) || number <= 0))
            throw PluginErrors.InvalidRequest("Invalid TMDB identity.");
    }

    private MediaLibraryType Type(string type)
    {
        if (type != "movie" && type != "tv") throw PluginErrors.InvalidRequest("Unsupported media type.");
        if (_provider.Name == "code")
        {
            if (type != "movie") throw PluginErrors.NotSupported("Code source supports movie-level queries only.");
            return MediaLibraryType.Code;
        }
        return type == "movie" ? MediaLibraryType.Movie : MediaLibraryType.TvShow;
    }

    private static async Task<T> Safe<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (PluginException) { throw; }
        catch (OperationCanceledException) { throw PluginErrors.Cancelled(); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        { throw PluginErrors.AuthExpired("Official scraper authentication failed."); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
        { throw PluginErrors.RateLimited("Official scraper rate limited."); }
        catch (Exception) { throw PluginErrors.Unavailable("Official scraper result unavailable."); }
    }

    public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request, CancellationToken cancellationToken) => Safe(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request.Context.CancellationToken);
        var ct = linked.Token;
        await CheckAsync(request.Context, ct);
        if (request.Season.HasValue || request.Episode.HasValue)
            throw PluginErrors.NotSupported("Legacy provider search is work-level, not episode-level.");
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 512)
            throw PluginErrors.InvalidRequest("Invalid title.");
        var type = Type(request.MediaType);
        string query = request.Title;
        if (request.ExternalIds?.TryGetValue(_provider.Name, out var id) == true)
        {
            CheckSource(_provider.Name, id);
            var known = await Details(id, type, request.Language ?? "zh-CN", ct);
            await CheckAsync(request.Context, ct);
            if (known is null) throw PluginErrors.Unavailable("Official source identity could not be resolved.");
            if (known.Id != id) throw PluginErrors.Conflict("Official source identity mismatch.");
            return new ScraperSearchResult { Candidates = [new() { Source = _provider.Name, SourceId = id, Title = known.Title,
                OriginalTitle = known.OriginalTitle, Year = known.Year, Overview = known.Overview, Confidence = known.Confidence }] };
        }
        var found = _provider is TmdbMetadataProvider tmdb
            ? await tmdb.SearchSdkAsync(query, request.Year, type, request.Language ?? "zh-CN", ct)
            : await _provider.SearchAsync(query, request.Year, type, request.Language ?? "zh-CN", ct);
        await CheckAsync(request.Context, ct);
        // Legacy APIs use empty search for both no hits and failed requests; do not claim authoritative absence.
        if (found.Count == 0 && _provider is not TmdbMetadataProvider) throw PluginErrors.Unavailable("Legacy source returned no verifiable candidates.");
        var candidates = new List<ScraperCandidate>();
        foreach (var row in found.Take(200))
        {
            CheckSource(_provider.Name, row.Id);
            candidates.Add(new() { Source = _provider.Name, SourceId = row.Id, Title = row.Title, OriginalTitle = row.OriginalTitle,
                Year = row.Year, Overview = row.Overview });
        }
        return new ScraperSearchResult { Candidates = candidates };
    });

    public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request, CancellationToken cancellationToken) => Safe(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request.Context.CancellationToken);
        var ct = linked.Token;
        await CheckAsync(request.Context, ct);
        CheckSource(request.Source, request.SourceId);
        var row = await Details(request.SourceId, Type(request.MediaType), request.Language ?? "zh-CN", ct);
        await CheckAsync(request.Context, ct);
        if (row is null) throw PluginErrors.Unavailable("Legacy source details unavailable.");
        if (row.Id != request.SourceId) throw PluginErrors.Conflict("Official source identity mismatch.");
        var fields = new Dictionary<string, ScraperFieldValue>(StringComparer.OrdinalIgnoreCase);
        void Text(string key, string? value) { if (!string.IsNullOrWhiteSpace(value)) fields[key] = ScraperFieldValue.FromText(value); }
        void Number(string key, double? value, double max) { if (value is >= 0 && value <= max) fields[key] = ScraperFieldValue.FromNumber(value); }
        Text("title", row.Title); Text("originalTitle", row.OriginalTitle); Text("overview", row.Overview);
        Text("studio", row.Studio); Text("series", row.Series);
        if (row.Year is > 0) fields["year"] = ScraperFieldValue.FromInteger(row.Year);
        Number("rating", row.Rating, 10); Number("confidence", row.Confidence, 1);
        var artworks = new List<ScraperArtworkDescriptor>();
        string? Art(string? path, string kind)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 4096) return null;
            if (_provider is TmdbMetadataProvider &&
                (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('?') ||
                 path.Contains('#') || path.Contains('%') || path.Contains(':') || path.Contains('\\') ||
                 path.Split('/').Skip(1).Any(x => x is "" or "." or ".."))) return null;
            lock (_grants)
            {
                if (_grants.Count >= 512) _grants.Clear();
                var key = Guid.NewGuid().ToString("N");
                _grants[key] = new(request.SourceId, path, DateTimeOffset.UtcNow.AddMinutes(10));
                // Stable opaque identity for fresh-detail comparison; never persist a raw provider URL or transient ticket.
                var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { _provider.Name, request.SourceId, kind, path })));
                artworks.Add(new() { Id = key, Kind = kind, Description = "official-artwork:v1:" + fingerprint });
                return key;
            }
        }
        Art(row.PosterPath, "poster"); Art(row.BackdropPath, "backdrop");
        var people = row.Persons.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Take(100)
            .Select(x => new ScraperPerson { Name = x.Name, SourceId = x.ProviderId, Role = x.Role, Character = x.Character, Order = x.Order, ArtworkId = Art(x.ProfilePath, "person") }).ToArray();
        return new ScraperDetails { Source = request.Source, SourceId = request.SourceId, Fields = fields,
            Genres = row.Genres.Count == 0 ? null : row.Genres.ToArray(), People = people.Length == 0 ? null : people,
            Artworks = artworks.Count == 0 ? null : artworks };
    });

    public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request, CancellationToken cancellationToken) => Safe(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request.Context.CancellationToken);
        var ct = linked.Token;
        await CheckAsync(request.Context, ct);
        CheckSource(request.Source, request.SourceId);
        ArtworkGrant? grant;
        lock (_grants) _grants.TryGetValue(request.ArtworkId, out grant);
        if (grant is null || grant.SourceId != request.SourceId || grant.Expiry < DateTimeOffset.UtcNow)
            throw PluginErrors.InvalidRequest("Artwork is not granted for this source identity.");
        byte[]? data;
        if (_provider.Name == "code")
        {
            // Code source results may point at arbitrary URL/redirect destinations. Use a host-supplied
            // egress-checked bounded reader only, not the historical unrestricted byte-array fetch.
            if (_trustedCodeArtwork is null)
                throw PluginErrors.NotSupported("Code artwork requires a host-verified egress reader.");
            data = await _trustedCodeArtwork(grant.Path, ct);
        }
        else if (_provider is TmdbMetadataProvider tmdb)
            data = await tmdb.GetImageSdkAsync(grant.Path, MaximumArtworkBytes, ct);
        else data = await _provider.GetImageAsync(grant.Path, ct);
        await CheckAsync(request.Context, ct);
        if (data is null || data.Length == 0 || data.Length > MaximumArtworkBytes)
            throw PluginErrors.Unavailable("Official artwork is unavailable or exceeds limit.");
        var contentType = DetectImage(data);
        if (contentType is null) throw PluginErrors.Unavailable("Official artwork format is unverified.");
        return new ScraperArtworkContent { ContentType = contentType, Content = new MemoryStream(data, writable: false) };
    });

    private Task<MediaMetadata?> Details(string id, MediaLibraryType type, string language, CancellationToken ct)
        => _provider is TmdbMetadataProvider tmdb
            ? tmdb.GetSdkAsync(id, type, language, ct)
            : _provider.GetAsync(id, type, language, _trustedHints, ct);

    private static string? DetectImage(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "image/png";
        if (data.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }
}
