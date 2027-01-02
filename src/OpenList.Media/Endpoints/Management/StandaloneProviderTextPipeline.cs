using System.Globalization;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// A1.0: a server-only, unregistered text-planning boundary. No concrete
// production authority source, SDK host adapter, route, or DI binding exists.
// Synthetic tests supply the independent capture and text transport; a
// captured stamp is comparison evidence, never a portable authorization.
internal sealed record StandaloneProviderTextRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderTextRequest(long LibraryId, long ItemId, long ItemRevision, long PolicyRevision, string Source);
internal sealed record StandaloneProviderPolicySnapshot(long LibraryId, string Mode, string SourcesJson, string Language, long Revision)
{
    internal PrimaryMetadataPolicy ToPolicy() => new()
    {
        LibraryId = LibraryId, Mode = Mode, SourcesJson = SourcesJson, Language = Language, Revision = Revision
    };
}

internal sealed record StandaloneProviderHostStamp(string Source, string PluginId, string InstanceId, string Version,
    long ConfigurationRevision, string ConfigurationDigest);
internal sealed record StandaloneProviderCurrentEvidence(bool StandaloneGate, bool PrimaryGate, bool LocalAuthenticatedAdmin,
    bool PrivateUnprotectedOwner, bool ExactRootCurrent, bool CreationAndFullHistoryVerified, bool NoFileUnitSourceAsset,
    bool ConfiguredTrustedOfficialHost);
internal sealed record StandaloneProviderAuthorityStamp(long ActorId, ContentPlaybackAuthProof Auth, StandaloneManualStamp Current,
    StandaloneProviderPolicySnapshot Policy, string RootConfigurationDigest, string RootRuntimeDigest, string ProfileDigest, string HistoryDigest,
    StandaloneProviderHostStamp Host, StandaloneProviderCurrentEvidence Evidence, Guid RestoreGeneration);

/// <summary>Future implementations must independently recapture actual current
/// HTTP/DB/root/history and selected host/config under the existing short read
/// leases. They must not deserialize this contract from a client or obtain
/// authority from the candidate/preview or any media/file grant. A1.0 only
/// supplies fake captures and leaves the real source unimplemented.</summary>
internal interface IStandaloneProviderAuthorityCapture
{
    Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct);
}

// There is no artwork, path, external URL, file, stream or settings member in
// this transport contract, and no reference to IMetadataProvider or PluginHost.
internal sealed record StandaloneProviderTextQuery(string Source, string Title, int? Year, MediaLibraryType Type, string Language);
internal sealed record StandaloneProviderTextRow(string Id, string Title, string? OriginalTitle, int? Year, string? Overview);
internal interface IStandaloneProviderTextTransport
{
    Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
        StandaloneProviderTextQuery query, CancellationToken ct);
    Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host, string selectedId, MediaLibraryType type,
        string language, CancellationToken ct);
}

internal sealed class StandaloneProviderTextSearchPlan(object owner, StandaloneProviderTextRequest request,
    StandaloneProviderAuthorityStamp authority, StandaloneProviderFieldSearch fields, DateTimeOffset expiresAt, long startStamp)
{
    private int invalid;
    internal StandaloneProviderTextRequest Request { get; } = request;
    internal StandaloneProviderAuthorityStamp Authority { get; } = authority;
    internal StandaloneProviderFieldSearch Fields { get; } = fields;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
    internal long StartStamp { get; } = startStamp;
    internal bool BelongsTo(object marker) => ReferenceEquals(owner, marker);
    internal bool Active => Volatile.Read(ref invalid) == 0;
    internal void Invalidate() => Interlocked.Exchange(ref invalid, 1);
}
internal sealed class StandaloneProviderTextPreviewPlan(object owner, StandaloneProviderTextSearchPlan search,
    StandaloneProviderFieldPreview fields)
{
    private int consumed;
    internal StandaloneProviderTextSearchPlan Search { get; } = search;
    internal Guid OperationId { get; } = Guid.NewGuid();
    internal StandaloneProviderFieldPreview Fields { get; } = fields;
    internal bool BelongsTo(object marker) => ReferenceEquals(owner, marker);
    internal bool TryConsume() => Interlocked.Exchange(ref consumed, 1) == 0;
}

internal sealed class StandaloneProviderTextPipeline(StandaloneProviderTextRuntime runtime,
    IStandaloneProviderAuthorityCapture capture, IStandaloneProviderTextTransport transport, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object planOwner = new();
    private static bool Digest(string? value) => MediaRootCoverageProof.ValidDigest(value);

    private static bool ValidRequest(StandaloneProviderTextRequest? request) =>
        request != null && request.LibraryId > 0 && request.ItemId > 0 && request.ItemRevision > 0 &&
        request.PolicyRevision > 0 && OfficialScraperSdkAdapter.SupportedSources.Contains(request.Source, StringComparer.Ordinal);

    private bool ValidAuthority(StandaloneProviderTextRequest request, StandaloneProviderAuthorityStamp stamp)
    {
        var work = stamp.Current.Work;
        var library = stamp.Current.Library;
        var host = stamp.Host;
        var proof = stamp.Auth;
        var now = clock.GetUtcNow().UtcDateTime;
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || stamp.ActorId != runtime.AdminUserId ||
            stamp.RestoreGeneration == Guid.Empty || library.CreatedBy != stamp.ActorId || library.Id != request.LibraryId || work.LibraryId != request.LibraryId ||
            work.ItemId != request.ItemId || work.Revision != request.ItemRevision ||
            stamp.Current.HistoryRevision != work.Revision-1 ||
            stamp.Policy.Revision != request.PolicyRevision || stamp.Current.PolicyRevision != request.PolicyRevision ||
            work.CreatedAt == default || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion) ||
            library.ProfileRevision is <= 0 || !Digest(stamp.RootConfigurationDigest) || !Digest(stamp.RootRuntimeDigest) ||
            !Digest(stamp.ProfileDigest) || !Digest(stamp.HistoryDigest) || !Digest(proof.TokenDigest) || !Digest(proof.ActorDigest) ||
            proof.ValidFromUtc.Kind != DateTimeKind.Utc || proof.ValidToUtc.Kind != DateTimeKind.Utc ||
            proof.ValidFromUtc > now || proof.ValidToUtc <= now ||
            stamp.Evidence is not { StandaloneGate: true, PrimaryGate: true, LocalAuthenticatedAdmin: true,
                PrivateUnprotectedOwner: true, ExactRootCurrent: true, CreationAndFullHistoryVerified: true,
                NoFileUnitSourceAsset: true, ConfiguredTrustedOfficialHost: true })
            return false;

        if (!HostMatches(request.Source, work.Type, host)) return false;

        // Reuse the existing field-planner's exact policy, source, language,
        // manual ownership and revision checks; a blank result is just a check,
        // not an actual provider search.
        return StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(stamp.Current, stamp.Policy.ToPolicy(), request.Source, []) != null;
    }

    internal static bool HostMatches(string source, MediaLibraryType type, StandaloneProviderHostStamp? host) =>
        host != null && OfficialScraperSdkAdapter.SupportedSources.Contains(source, StringComparer.Ordinal) &&
        host.Source == source && host.PluginId == "official." + OfficialScraperSdkCatalog.ProviderIdFor(source) &&
        host.Version == "1.0.0" && host.ConfigurationRevision > 0 && Digest(host.ConfigurationDigest) &&
        host.InstanceId.StartsWith("standalone:", StringComparison.Ordinal) &&
        Guid.TryParseExact(host.InstanceId["standalone:".Length..], "N", out var instance) && instance != Guid.Empty &&
        (source == "tmdb" && type is (MediaLibraryType.Movie or MediaLibraryType.TvShow) ||
         source == "code" && type == MediaLibraryType.Code);

    private async Task<StandaloneProviderAuthorityStamp?> CurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || !ValidRequest(request)) return null;
        var current = await capture.CaptureCurrentAsync(request, ct);
        return current != null && ValidAuthority(request, current) ? current : null;
    }

    private bool Alive(StandaloneProviderTextSearchPlan search) =>
        search.BelongsTo(planOwner) && search.Active && clock.GetUtcNow() < search.ExpiresAt &&
        clock.GetTimestamp() >= search.StartStamp && clock.GetElapsedTime(search.StartStamp) < Lifetime;

    private async Task<bool> ValidPlanAsync(StandaloneProviderTextSearchPlan search, CancellationToken ct)
    {
        if (!search.BelongsTo(planOwner)) return false;
        if (Alive(search) && await StillCurrent(search.Request, search.Authority, ct) && Alive(search)) return true;
        // Even if the fake authority later becomes identical, a stale plan
        // that has failed validation cannot be revived or used for dispatch.
        search.Invalidate();
        return false;
    }

    private static bool AllowedId(string source, string? id) =>
        id is { Length: > 0 and <= 128 } &&
        (source == "tmdb"
            ? id.All(char.IsAsciiDigit) && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            : id.Any(char.IsAsciiLetterOrDigit) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    private async Task<bool> StillCurrent(StandaloneProviderTextRequest request, StandaloneProviderAuthorityStamp expected, CancellationToken ct) =>
        await CurrentAsync(request, ct) == expected;

    private static MetadataSearchResult SearchRow(StandaloneProviderTextRow row) => new()
    {
        Id = row.Id, Title = row.Title, OriginalTitle = row.OriginalTitle, Year = row.Year, Overview = row.Overview
    };
    private static MediaMetadata DetailRow(StandaloneProviderTextRow row) => new()
    {
        Id = row.Id, Title = row.Title, OriginalTitle = row.OriginalTitle, Year = row.Year, Overview = row.Overview
    };

    internal async Task<StandaloneProviderTextSearchPlan?> SearchAsync(StandaloneProviderTextRequest request, CancellationToken ct = default)
    {
        try
        {
            var current = await CurrentAsync(request, ct);
            if (current == null) return null;
            var started = clock.GetTimestamp();
            var expires = clock.GetUtcNow().Add(Lifetime);
            var work = current.Current.Work;
            // Transport never receives the current bearer digest, internal
            // identity, root configuration or client-provided external ID.
            var rows = await transport.SearchAsync(current.Host,
                new(request.Source, work.Title, work.Year, work.Type, current.Policy.Language), ct);
            if (!await StillCurrent(request, current, ct) || rows == null || rows.Count > 50 ||
                rows.Any(row => row == null || !AllowedId(request.Source, row.Id)) || clock.GetUtcNow() >= expires ||
                clock.GetTimestamp() < started || clock.GetElapsedTime(started) >= Lifetime) return null;
            var fields = StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(current.Current, current.Policy.ToPolicy(),
                request.Source, rows.Select(SearchRow).ToArray());
            return fields == null ? null : new(planOwner, request, current, fields, expires, started);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return null; }
    }

    internal async Task<StandaloneProviderTextPreviewPlan?> PreviewAsync(StandaloneProviderTextSearchPlan search,
        string selectedId, CancellationToken ct = default)
    {
        try
        {
            if (!search.BelongsTo(planOwner) || !AllowedId(search.Request.Source, selectedId) ||
                search.Fields.Candidates.Count(x => x.Id == selectedId) != 1 ||
                !await ValidPlanAsync(search, ct)) return null;
            var scope = search.Authority;
            var row = await transport.DetailAsync(scope.Host, selectedId, scope.Current.Work.Type, scope.Policy.Language, ct);
            if (!await ValidPlanAsync(search, ct) || row == null) { search.Invalidate(); return null; }
            var fields = StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(search.Fields, scope.Current,
                scope.Policy.ToPolicy(), selectedId, DetailRow(row));
            if (fields == null) { search.Invalidate(); return null; }
            return new(planOwner, search, fields);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            if (search.BelongsTo(planOwner)) search.Invalidate();
            return null;
        }
    }

    // A1.0 only computes a proposal. No MediaItem, receipt, operation,
    // provider result, grant or ledger is created or changed by this method.
    internal async Task<StandaloneProviderFieldProposal?> ConfirmFieldsAsync(StandaloneProviderTextPreviewPlan preview,
        IReadOnlyList<string> selectedFields, CancellationToken ct = default)
    {
        try
        {
            var search = preview.Search;
            if (!preview.BelongsTo(planOwner) || selectedFields.Count is < 1 or > 3 ||
                selectedFields.Distinct(StringComparer.Ordinal).Count() != selectedFields.Count ||
                !selectedFields.All(f => preview.Fields.AvailableFields.Contains(f, StringComparer.Ordinal)) ||
                !await ValidPlanAsync(search, ct) || !preview.TryConsume()) return null;
            var scope = search.Authority;
            var row = await transport.DetailAsync(scope.Host, preview.Fields.Candidate.Id, scope.Current.Work.Type, scope.Policy.Language, ct);
            if (!await ValidPlanAsync(search, ct) || row == null) { search.Invalidate(); return null; }
            var proposal = StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview.Fields, scope.Current,
                scope.Policy.ToPolicy(), DetailRow(row), selectedFields);
            if (proposal == null) search.Invalidate();
            return proposal;
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            if (preview.BelongsTo(planOwner)) preview.Search.Invalidate();
            return null;
        }
    }

    // A2.1a is separately invoked only in an isolated fixture; existing A1.0
    // pure comparison continues unchanged. Intent is durable before the
    // fresh confirm detail, but neither the intent nor proposal applies fields.
    private static readonly object ApplyProofMarker = new();

    // Private issuance marker cannot be supplied by a route, client or fake
    // transport. An internal caller can construct an object but cannot issue it.
    internal sealed class PreparedDurableConfirmation(object marker, StandaloneProviderIntentBinding binding,
        StandaloneProviderFieldPreview preview, StandaloneProviderTextRow fresh, StandaloneProviderFieldProposal proposal,
        TimeProvider issuedClock, DateTimeOffset expiresAt, long startStamp)
    {
        private int consumed;
        internal StandaloneProviderIntentBinding Binding { get; } = binding;
        internal StandaloneProviderFieldPreview Preview { get; } = preview;
        internal StandaloneProviderTextRow Fresh { get; } = fresh;
        internal StandaloneProviderFieldProposal Proposal { get; } = proposal;
        internal bool IsAlive(TimeProvider clock) => ReferenceEquals(marker, ApplyProofMarker) && ReferenceEquals(issuedClock, clock) &&
            clock.GetUtcNow() < expiresAt && clock.GetTimestamp() >= startStamp && clock.GetElapsedTime(startStamp) < Lifetime;
        internal bool TryConsumeForApply(TimeProvider clock) => IsAlive(clock) && Interlocked.Exchange(ref consumed, 1) == 0;
    }

    internal async Task<StandaloneProviderDurableProposal?> ConfirmWithDurableIntentAsync(
        StandaloneProviderTextPreviewPlan preview, Guid requestId, IReadOnlyList<string> selectedFields,
        StandaloneProviderIntentJournal journal, CancellationToken ct = default)
    {
        var proof = await ConfirmDurableCoreAsync(preview, requestId, selectedFields, journal, ct);
        return proof == null ? null : new(proof.Binding.OperationId, proof.Binding.RequestId, proof.Proposal);
    }

    internal async Task<StandaloneProviderAppliedResult?> ConfirmAndApplyIsolatedAsync(
        StandaloneProviderTextPreviewPlan preview, Guid requestId, IReadOnlyList<string> selectedFields,
        StandaloneProviderIntentJournal journal, StandaloneProviderAtomicApply writer, CancellationToken ct = default)
    {
        if (!writer.IsEnabledFor(runtime)) return null;
        var proof = await ConfirmDurableCoreAsync(preview, requestId, selectedFields, journal, ct);
        return proof == null ? null : await writer.ApplyAsync(proof, ct);
    }

    private async Task<PreparedDurableConfirmation?> ConfirmDurableCoreAsync(
        StandaloneProviderTextPreviewPlan preview, Guid requestId, IReadOnlyList<string> selectedFields,
        StandaloneProviderIntentJournal journal, CancellationToken ct = default)
    {
        try
        {
            var search = preview.Search;
            var selected = selectedFields.ToArray();
            if (requestId == Guid.Empty || !preview.BelongsTo(planOwner) || selected.Length is < 1 or > 3 ||
                selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
                !selected.All(f => preview.Fields.AvailableFields.Contains(f, StringComparer.Ordinal)) ||
                !await ValidPlanAsync(search, ct) || !preview.TryConsume()) return null;
            var scope = search.Authority;
            var candidate = preview.Fields.Candidate;
            // Derive the exact expected candidate/selection digest from the
            // server's explicitly selected preview before any fresh transport.
            var expected = StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview.Fields, scope.Current,
                scope.Policy.ToPolicy(), new MediaMetadata { Id = candidate.Id, Title = candidate.Fields.Title!,
                    OriginalTitle = candidate.Fields.OriginalTitle, Year = candidate.Fields.Year, Overview = candidate.Fields.Overview },
                selected);
            if (expected == null) { search.Invalidate(); return null; }
            var binding = new StandaloneProviderIntentBinding(preview.OperationId, requestId, search.Request, scope,
                expected.CandidateDigest, expected.ChangedFields);
            if (!await journal.BeginAsync(binding, ct) || !await ValidPlanAsync(search, ct))
            {
                search.Invalidate();
                return null;
            }
            var row = await transport.DetailAsync(scope.Host, candidate.Id, scope.Current.Work.Type, scope.Policy.Language, ct);
            if (!await ValidPlanAsync(search, ct) || row == null) { search.Invalidate(); return null; }
            var proposal = StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(preview.Fields, scope.Current,
                scope.Policy.ToPolicy(), DetailRow(row), selected);
            if (proposal == null || proposal.CandidateDigest != expected.CandidateDigest ||
                !proposal.ChangedFields.SequenceEqual(expected.ChangedFields, StringComparer.Ordinal))
            {
                search.Invalidate();
                return null;
            }
            return new(ApplyProofMarker, binding, preview.Fields, row, proposal, clock, search.ExpiresAt, search.StartStamp);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            if (preview.BelongsTo(planOwner)) preview.Search.Invalidate();
            return null;
        }
    }
}
