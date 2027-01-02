using System.Collections.Concurrent;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;

namespace OpenList.Server.Services;

public sealed class PluginMetadataCatalog(PluginHost host) : IMetadataProviderCatalog
{
    public IEnumerable<IMetadataProvider> Available()
    {
        foreach (var id in host.ScraperProviders.Keys)
            if (host.TryGetScraperProvider(id, out var provider))
                yield return new Adapter(host, provider);
    }

    private sealed class Adapter(PluginHost host, PluginScraperProvider provider) : IMetadataProvider
    {
        private readonly ConcurrentDictionary<string, double> _confidence = new(StringComparer.Ordinal);
        public string Name => provider.ProviderId;

        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) =>
            Task.FromResult(host.TryGetScraperProvider(Name, out _));

        private static string Kind(MediaLibraryType type) => type switch
        {
            MediaLibraryType.TvShow => "tv",
            MediaLibraryType.Code => "code",
            _ => "movie"
        };

        public async Task<List<MetadataSearchResult>> SearchAsync(string title, int? year, MediaLibraryType type,
            string language, CancellationToken ct = default)
        {
            var result = await provider.Plugin.SearchAsync(new ScraperSearchRequest
            {
                Context = provider.CreateContext(ct: ct), Title = title, Year = year,
                Language = language, MediaType = Kind(type)
            }, ct);
            var candidates = new List<MetadataSearchResult>();
            foreach (var row in result.Candidates)
            {
                if (string.IsNullOrWhiteSpace(row.SourceId) || string.IsNullOrWhiteSpace(row.Title)) continue;
                _confidence[row.SourceId] = row.Confidence is >= 0 and <= 1 ? row.Confidence.Value : 0;
                candidates.Add(new MetadataSearchResult
                {
                    Id = row.SourceId, Title = row.Title, OriginalTitle = row.OriginalTitle,
                    Year = row.Year, Overview = row.Overview
                });
            }
            return candidates;
        }

        public async Task<MediaMetadata?> GetAsync(string providerId, MediaLibraryType type, string language,
            CancellationToken ct = default)
        {
            var data = await provider.Plugin.GetDetailsAsync(new ScraperDetailsRequest
            {
                Context = provider.CreateContext(ct: ct), Source = Name, SourceId = providerId,
                Language = language, MediaType = Kind(type)
            }, ct);
            if (data.SourceId != providerId) throw new InvalidDataException("Scraper returned a different work");
            ScraperFieldValue? Field(string key) => data.Fields.GetValueOrDefault(key);
            string? Artwork(string kind) => data.Artworks?.FirstOrDefault(a => a.Kind == kind) is { } a
                ? Uri.EscapeDataString(providerId) + "/" + Uri.EscapeDataString(a.Id) : null;

            return new MediaMetadata
            {
                Id = providerId, Title = Field("title")?.Text ?? "", OriginalTitle = Field("originalTitle")?.Text,
                Overview = Field("overview")?.Text, Year = Field("year")?.Integer, Rating = Field("rating")?.Number,
                PosterPath = Artwork("poster"), BackdropPath = Artwork("backdrop"),
                Genres = data.Genres?.ToList() ?? [],
                Persons = data.People?.Select(p => new MetadataPerson
                {
                    Name = p.Name, Role = p.Role, Character = p.Character, Order = p.Order
                }).ToList() ?? [],
                Confidence = _confidence.GetValueOrDefault(providerId)
            };
        }

        public async Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
        {
            var parts = imagePath.Split('/', 2);
            if (parts.Length != 2) return null;
            await using var asset = await provider.Plugin.OpenArtworkAsync(new ScraperArtworkRequest
            {
                Context = provider.CreateContext(ct: ct), Source = Name,
                SourceId = Uri.UnescapeDataString(parts[0]), ArtworkId = Uri.UnescapeDataString(parts[1])
            }, ct);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            while (await asset.Content.ReadAsync(buffer, ct) is var count && count != 0)
            {
                if (output.Length + count > 16 * 1024 * 1024) throw new InvalidDataException("Artwork exceeds 16 MiB");
                output.Write(buffer, 0, count);
            }
            // Never serve plugin HTML or SVG in the origin of the authenticated web application.
            var bytes = output.ToArray();
            return bytes is [0xff, 0xd8, 0xff, ..] or [137, 80, 78, 71, 13, 10, 26, 10, ..] ? bytes : null;
        }
    }
}
