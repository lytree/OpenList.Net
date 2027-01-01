using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;

namespace OpenList.Media.Providers;

/// <summary>Read-only bridge back to the primary metadata service from a fresh, host-guarded SDK binding.
/// Provider URLs, transient artwork tickets and settings never enter the persisted candidate.</summary>
public sealed class OfficialPrimaryMetadataProvider(string source, IScraperPlugin plugin, PluginInvocationContext context,
    Func<CancellationToken, Task<bool>> validate) : IMetadataProvider
{
    private const int MaxArtworkBytes = 16 * 1024 * 1024;
    private const string ArtworkPrefix = "official-artwork:v1:";
    private readonly SemaphoreSlim _operations = new(1);
    private readonly Dictionary<string, (string SourceId, string Ticket)> _artwork = new(StringComparer.Ordinal);

    public string Name => source;
    public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => validate(ct);

    private string Type(MediaLibraryType type) => type switch
    {
        MediaLibraryType.Movie => "movie",
        MediaLibraryType.Code when source == "code" => "movie",
        MediaLibraryType.TvShow when source != "code" => "tv",
        _ => throw PluginErrors.NotSupported("Source does not support this work type.")
    };

    public async Task<List<MetadataSearchResult>> SearchAsync(string title, int? year, MediaLibraryType type,
        string language, CancellationToken ct = default)
    {
        var result = await plugin.SearchAsync(new ScraperSearchRequest
        {
            Context = context, Title = title, Year = year, MediaType = Type(type), Language = language
        }, ct);
        return result.Candidates.Select(candidate =>
        {
            EnsureIdentity(candidate.Source, candidate.SourceId);
            return new MetadataSearchResult { Id = candidate.SourceId, Title = candidate.Title,
                OriginalTitle = candidate.OriginalTitle, Year = candidate.Year, Overview = candidate.Overview };
        }).ToList();
    }

    public async Task<MediaMetadata?> GetAsync(string providerId, MediaLibraryType type, string language,
        CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            // A failed or subsequent detail request also invalidates any prior tickets in this instance.
            _artwork.Clear();
            var details = await plugin.GetDetailsAsync(new ScraperDetailsRequest
            {
                Context = context, Source = source, SourceId = providerId, MediaType = Type(type), Language = language
            }, ct);
            EnsureIdentity(details.Source, details.SourceId);
            if (details.SourceId != providerId) throw PluginErrors.Conflict("Source identity changed.");
            var byTicket = new Dictionary<string, ScraperArtworkDescriptor>(StringComparer.Ordinal);
            var grants = new Dictionary<string, (string SourceId, string Ticket)>(StringComparer.Ordinal);
            foreach (var art in details.Artworks ?? [])
            {
                var description = art.Description;
                if (string.IsNullOrEmpty(art.Id) || art.Kind is not ("poster" or "backdrop" or "person") ||
                    description is null || !description.StartsWith(ArtworkPrefix, StringComparison.Ordinal) ||
                    description.Length != ArtworkPrefix.Length + 64 ||
                    description.AsSpan(ArtworkPrefix.Length).ContainsAnyExcept("0123456789ABCDEF") ||
                    !byTicket.TryAdd(art.Id, art))
                    throw PluginErrors.Conflict("Artwork descriptor is not a trusted stable identity.");
                // Repeated persons can legitimately share the same provider artwork.
                grants.TryAdd(description, (details.SourceId, art.Id));
            }
            string? OneArtwork(string kind)
            {
                var choices = byTicket.Values.Where(a => a.Kind == kind).Select(a => a.Description!).Distinct().Take(2).ToArray();
                if (choices.Length > 1) throw PluginErrors.Conflict("Source returned conflicting work artwork.");
                return choices.SingleOrDefault();
            }
            string? PersonArtwork(string? ticket)
            {
                if (ticket is null) return null;
                if (!byTicket.TryGetValue(ticket, out var art) || art.Kind != "person")
                    throw PluginErrors.Conflict("Person artwork identity is invalid.");
                return art.Description;
            }
            string? Text(string key) => details.Fields.TryGetValue(key, out var field) ? field.Text : null;
            int? Integer(string key) => details.Fields.TryGetValue(key, out var field) ? field.Integer : null;
            double? Number(string key) => details.Fields.TryGetValue(key, out var field) ? field.Number : null;
            var metadata = new MediaMetadata
            {
                Id = details.SourceId, Title = Text("title") ?? "", OriginalTitle = Text("originalTitle"),
                Year = Integer("year"), Overview = Text("overview"), Rating = Number("rating"),
                Confidence = Number("confidence"), Studio = Text("studio"), Series = Text("series"),
                Genres = details.Genres?.ToList() ?? [], PosterPath = OneArtwork("poster"), BackdropPath = OneArtwork("backdrop"),
                Persons = (details.People ?? []).Select(person => new MetadataPerson
                {
                    Name = person.Name, ProviderId = person.SourceId, Role = person.Role, Character = person.Character,
                    Order = person.Order, ProfilePath = PersonArtwork(person.ArtworkId)
                }).ToList()
            };
            foreach (var (description, grant) in grants) _artwork.Add(description, grant);
            return metadata;
        }
        finally { _operations.Release(); }
    }

    public async Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            if (!_artwork.TryGetValue(imagePath, out var grant))
                throw PluginErrors.InvalidRequest("Artwork was not granted in this detail request.");
            await using var content = await plugin.OpenArtworkAsync(new ScraperArtworkRequest
            {
                Context = context, Source = source, SourceId = grant.SourceId, ArtworkId = grant.Ticket
            }, ct);
            using var result = new MemoryStream();
            var buffer = new byte[32768];
            int count;
            while ((count = await content.Content.ReadAsync(buffer, ct)) != 0)
            {
                if (result.Length + count > MaxArtworkBytes)
                    throw PluginErrors.Unavailable("Artwork exceeds the permitted size.");
                await result.WriteAsync(buffer.AsMemory(0, count), ct);
            }
            var data = result.ToArray();
            if (DetectImage(data) != content.ContentType)
                throw PluginErrors.Unavailable("Artwork content type is not verified.");
            return data;
        }
        finally { _operations.Release(); }
    }

    private void EnsureIdentity(string returnedSource, string id)
    {
        if (returnedSource != source || string.IsNullOrWhiteSpace(id))
            throw PluginErrors.Conflict("Source identity is not from this binding.");
    }

    private static string? DetectImage(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })) return "image/png";
        if (data.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }
}