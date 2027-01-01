using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Core.Models;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed class StandaloneProviderCandidateFieldsTests
{
    private sealed class OfflineProvider : IMetadataProvider
    {
        public string Name => "tmdb";
        internal int Searches, Details, Images;
        internal string Overview = "Synthetic overview";
        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<List<MetadataSearchResult>> SearchAsync(string title, int? year, MediaLibraryType type, string language,
            CancellationToken ct = default)
        {
            Searches++;
            return Task.FromResult(new List<MetadataSearchResult> {
                new() { Id = "42", Title = "Catalogue candidate", PosterPath = "https://fixture.invalid/secret-poster" },
                new() { Id = "43", Title = "Other candidate" }
            });
        }
        public Task<MediaMetadata?> GetAsync(string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
        {
            Details++;
            return Task.FromResult<MediaMetadata?>(new() { Id = providerId, Title = "Catalogue candidate", Year = 2026,
                OriginalTitle = "Catalogue original", Overview = Overview, PosterPath = "https://fixture.invalid/secret-poster",
                BackdropPath = "artwork-token-never-returned" });
        }
        public Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
        {
            Images++;
            throw new InvalidOperationException("Image access is prohibited in the offline field planner test.");
        }
    }

    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static (StandaloneManualStamp Stamp, PrimaryMetadataPolicy Policy) Setup(bool explicitCleared = false)
    {
        var policy = new PrimaryMetadataPolicy { LibraryId = 7, Revision = 3, SourcesJson = "[\"tmdb\"]",
            Language = "zh-CN", Mode = "automatic" };
        var owners = new Dictionary<string, string> { ["title"] = "manual", ["year"] = "manual" };
        if (explicitCleared) owners["original_title"] = "manual";
        var time = DateTimeOffset.UnixEpoch.AddDays(100);
        return (new(new(7, "Synthetic", MediaLibraryType.Movie, 1, "fixture-root", 2, time, 1),
            new(9, 7, 4, "Manual title", MediaLibraryType.Movie, null, 2024, null, time),
            MediaFieldOwners.Serialize(owners), 2, 5, 3, Digest(policy), 1), policy);
    }

    [Test]
    public async Task Explicit_search_select_recheck_and_field_confirm_preserve_manual_and_ignore_artwork()
    {
        var (stamp, policy) = Setup();
        var provider = new OfflineProvider();
        await Assert.That(provider.Searches + provider.Details + provider.Images).IsEqualTo(0);
        var search = StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, provider.Name,
            await provider.SearchAsync(stamp.Work.Title, stamp.Work.Year, stamp.Work.Type, policy.Language));
        await Assert.That(search).IsNotNull();
        await Assert.That(provider.Searches).IsEqualTo(1);
        await Assert.That(provider.Details).IsEqualTo(0);
        await Assert.That(search!.Candidates.Count).IsEqualTo(2);
        await Assert.That(JsonSerializer.Serialize(search.Candidates).Contains("secret-poster")).IsFalse();
        var detail = (await provider.GetAsync("42", stamp.Work.Type, policy.Language))!;
        var preview = StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search, stamp, policy, "42", detail);
        await Assert.That(preview).IsNotNull();
        await Assert.That(string.Join(",", preview!.ProtectedFields)).IsEqualTo("title,year");
        await Assert.That(string.Join(",", preview.AvailableFields)).IsEqualTo("original_title,overview");
        await Assert.That(JsonSerializer.Serialize(preview.Candidate).Contains("artwork-token")).IsFalse();
        var fresh = (await provider.GetAsync("42", stamp.Work.Type, policy.Language))!;
        var proposal = StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, fresh, ["overview"]);
        await Assert.That(proposal).IsNotNull();
        await Assert.That(proposal!.Fields.Title).IsEqualTo("Manual title");
        await Assert.That(proposal.Fields.Year).IsEqualTo(2024);
        await Assert.That(proposal.Fields.OriginalTitle).IsNull();
        await Assert.That(proposal.Fields.Overview).IsEqualTo("Synthetic overview");
        await Assert.That(string.Join(",", proposal.ChangedFields)).IsEqualTo("overview");
        await Assert.That(provider.Details).IsEqualTo(2);
        await Assert.That(provider.Images).IsEqualTo(0);
        await Assert.That(proposal.CandidateDigest.Length).IsEqualTo(64);
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, fresh, ["year"])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, fresh, [])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, fresh, ["overview","overview"])).IsNull();
    }

    [Test]
    public async Task Stale_identity_policy_and_candidate_are_rejected_and_manual_clear_is_protected()
    {
        var (stamp, policy) = Setup(true);
        var provider = new OfflineProvider();
        var rows = await provider.SearchAsync(stamp.Work.Title, stamp.Work.Year, stamp.Work.Type, policy.Language);
        var search = StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, provider.Name, rows)!;
        var detail = (await provider.GetAsync("42", stamp.Work.Type, policy.Language))!;
        var preview = StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search, stamp, policy, "42", detail)!;
        await Assert.That(string.Join(",", preview.AvailableFields)).IsEqualTo("overview");
        await Assert.That(StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search, stamp, policy, "99", detail)).IsNull();
        await Assert.That(StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search, stamp, policy, "43", detail)).IsNull();
        var stale = new[] { stamp with { Work = stamp.Work with { Revision = 5 } }, stamp with { OwnerRevision = 3 },
            stamp with { MembershipRevision = 6 }, stamp with { HistoryRevision = 2 },
            stamp with { Library = stamp.Library with { RootVersion = 3 } },
            stamp with { Library = stamp.Library with { ProfileRevision = 2 } } };
        foreach (var changed in stale)
        {
            await Assert.That(StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search, changed, policy, "42", detail)).IsNull();
            await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, changed, policy, detail, ["overview"])).IsNull();
        }
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, detail, ["original_title"])).IsNull();
        policy.Language = "en-US"; // same revision with a changed policy fingerprint is also unsafe
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, detail, ["overview"])).IsNull();
        policy.Language = "zh-CN";
        provider.Overview = "Changed after preview";
        var changedDetail = (await provider.GetAsync("42", stamp.Work.Type, policy.Language))!;
        await Assert.That(StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview, stamp, policy, changedDetail, ["overview"])).IsNull();
        await Assert.That(provider.Images).IsEqualTo(0);
    }

    [Test]
    public async Task Reject_malformed_search_source_policy_and_untrusted_ownership()
    {
        var (stamp, policy) = Setup();
        var row = new MetadataSearchResult { Id = "42", Title = "Candidate" };
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "code", [row])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "tmdb", [row, row])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "tmdb",
            [new() { Id = "https://fixture.invalid/x", Title = "Candidate" }])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "tmdb",
            [new() { Id = "42", Title = "Candidate", Year = 9999 }])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp with { FieldOwnersJson = "{\"title\":\"tmdb\"}" },
            policy, "tmdb", [row])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp with { PolicyRevision = 0 },
            policy, "tmdb", [row])).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "tmdb",
            Enumerable.Range(1, 51).Select(i => new MetadataSearchResult { Id = i.ToString(), Title = "Candidate" }).ToArray())).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp, policy, "tmdb", [])!.Candidates.Count).IsEqualTo(0);
    }
}
