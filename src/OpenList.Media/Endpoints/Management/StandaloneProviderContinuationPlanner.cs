using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Providers;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// P4c1: an independent, unregistered, offline continuation planning
// boundary. Neither the synthetic candidate input nor a plan/preview is
// provider-dispatch, database-write, restore, or reader-grant authority.
internal sealed record StandaloneContinuationRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneContinuationAuthority(StandaloneMixedManualStamp Current,
    StandaloneProviderPolicySnapshot Policy, StandaloneProviderHostStamp Host, Guid LastManualRequestId,
    string LastManualReceiptDigest, string LastManualRowDigest, Guid FirstProviderOperationId, Guid FirstProviderRequestId);
internal sealed record StandaloneContinuationPlanResult(Guid Nonce, StandaloneProviderTextRequest Request, string Language,
    IReadOnlyList<StandaloneProviderFieldCandidate> Candidates, DateTimeOffset ExpiresAt);
internal sealed record StandaloneContinuationSelection(StandaloneWorkInput Proposed, IReadOnlyList<string> ChangedFields,
    IReadOnlyList<string> AvailableFields, IReadOnlyList<string> ProtectedFields);
internal sealed record StandaloneContinuationPreview(Guid Nonce, string Source, string ExternalId,
    StandaloneContinuationSelection Selection, string PreviewDigest, DateTimeOffset ExpiresAt);

internal sealed class StandaloneProviderContinuationPlanner(StandaloneContinuationRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly MemoryCache plans = new(new MemoryCacheOptions { SizeLimit = 64 });
    private sealed class Plan(StandaloneContinuationAuthority authority, StandaloneContinuationPlanResult result, long startStamp)
    {
        private int consumed;
        internal StandaloneContinuationAuthority Authority { get; } = authority;
        internal StandaloneContinuationPlanResult Result { get; } = result;
        internal long StartStamp { get; } = startStamp;
        internal bool Consume() => Interlocked.Exchange(ref consumed, 1) == 0;
    }

    private bool Alive(DateTimeOffset expiry, long startStamp) => clock.GetUtcNow() < expiry &&
        clock.GetTimestamp() >= startStamp && clock.GetElapsedTime(startStamp) < Lifetime;

    private async Task<StandaloneContinuationAuthority?> CurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
    {
        var current = await StandaloneWorkEndpoints.CaptureContinuationIsolatedAsync(runtime, http, db, mount, gate,
            isolatedHost, request, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return current != null && current.Current.Auth.ValidFromUtc <= now && current.Current.Auth.ValidToUtc > now
            ? current : null;
    }

    // This accepts only already-supplied synthetic text rows; there is no
    // transport, search call, SDK resolver, or remote detail lookup here.
    internal async Task<StandaloneContinuationPlanResult?> PlanFromSyntheticRowsAsync(StandaloneProviderTextRequest request,
        IReadOnlyList<StandaloneProviderTextRow>? rows, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || rows is not { Count: > 0 and <= 50 }) return null;
        var start = clock.GetTimestamp(); var expiry = clock.GetUtcNow().Add(Lifetime);
        var authority = await CurrentAsync(request, ct);
        if (authority == null) return null;
        var candidates = new List<StandaloneProviderFieldCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasEligibleField = false;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var projected = StandaloneWorkEndpoints.ProjectContinuationCandidate(authority.Current.Work.Type, request.Source, row);
            if (projected == null || !seen.Add(projected.Id)) return null;
            var available = StandaloneWorkEndpoints.ContinuationAvailableFields(authority.Current.Work,
                authority.Current.OwnersJson, projected);
            if (available == null) return null;
            hasEligibleField |= available.Count > 0;
            candidates.Add(projected);
        }
        if (!hasEligibleField || !Alive(expiry, start) || await CurrentAsync(request, ct) != authority || !Alive(expiry, start)) return null;
        var id = Guid.NewGuid();
        if (plans.Get<Plan>(id) != null) return null;
        var result = new StandaloneContinuationPlanResult(id, request, authority.Policy.Language,
            candidates.AsReadOnly(), expiry);
        plans.Set(id, new Plan(authority, result, start), new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return result;
    }

    // A plan nonce belongs to the private planner instance and is consumed by
    // its first preview attempt, successful or not. A stale/bad/expired plan
    // can never become valid again by later changing configuration back.
    internal async Task<StandaloneContinuationPreview?> PreviewFromSyntheticDetailAsync(Guid nonce,
        StandaloneProviderTextRequest request, string selectedId, StandaloneProviderTextRow? detail,
        IReadOnlyList<string>? selectedFields, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (nonce == Guid.Empty || !(plans.Get<Plan>(nonce) is { } plan) || !plan.Consume()) return null;
        plans.Remove(nonce);
        if (!runtime.IsolatedEnabled || request != plan.Result.Request || !Alive(plan.Result.ExpiresAt, plan.StartStamp) ||
            await CurrentAsync(request, ct) != plan.Authority) return null;
        var current = plan.Authority.Current;
        var candidate = StandaloneWorkEndpoints.ProjectContinuationCandidate(current.Work.Type, request.Source, detail);
        // Synthetic detail must equal the candidate actually shown in this
        // private plan; no newly introduced IDs or silent field changes.
        if (candidate == null || selectedId != candidate.Id ||
            plan.Result.Candidates.Count(c => c.Id == selectedId && c == candidate) != 1) return null;
        var selection = StandaloneWorkEndpoints.SelectContinuationFields(current.Work, current.OwnersJson, candidate, selectedFields);
        if (selection == null || !Alive(plan.Result.ExpiresAt, plan.StartStamp) ||
            await CurrentAsync(request, ct) != plan.Authority || !Alive(plan.Result.ExpiresAt, plan.StartStamp)) return null;
        // It is a review digest, not a durable approval or a receipt.
        var digest = StandaloneWorkEndpoints.ContinuationPreviewDigest(plan.Authority, request, nonce, candidate, selection);
        return new(nonce, request.Source, selectedId, selection, digest, plan.Result.ExpiresAt);
    }

    public void Dispose() => plans.Dispose();
}

internal static partial class StandaloneWorkEndpoints
{
    private static readonly string[] ContinuationFieldOrder = ["original_title", "year", "overview"];

    // Call only under the actual maintenance -> root -> library read leases.
    // P4b's independently verified read seam is deliberately reused, not the
    // old A2.2 first-only CaptureManualAsync / ProviderHistoryDigestAsync.
    private static async Task<StandaloneContinuationAuthority?> CaptureContinuationHeldAsync(StandaloneContinuationRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneProviderTextRequest request, CancellationToken ct)
    {
        var current = await CaptureMixedManualHeldAsync(new(runtime.IsolatedEnabled, runtime.AdminUserId),
            http, db, mount, gate, request.LibraryId, request.ItemId, ct);
        if (current == null || current.Work.Revision != request.ItemRevision || current.PolicyRevision != request.PolicyRevision ||
            current.Work.Revision >= PosterChainLimit || current.HistoryRevision != current.Work.Revision - 1 ||
            current.Auth.ValidFromUtc.Kind != DateTimeKind.Utc || current.Auth.ValidToUtc.Kind != DateTimeKind.Utc ||
            !ProviderDigest(current.Auth.TokenDigest) || !ProviderDigest(current.Auth.ActorDigest) ||
            !ProviderDigest(current.HistoryDigest) ||
            await db.Set<MediaGraphConsumerGrant>().AnyAsync(r => r.ItemId == request.ItemId, ct)) return null;

        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (policy == null || ManualDigest(policy) != current.PolicyDigest || !ContinuationPolicy(policy, request)) return null;
        var host = isolatedHost();
        if (!StandaloneProviderTextPipeline.HostMatches(request.Source, current.Work.Type, host)) return null;

        // Require at least one actually completed typed P4b manual step after
        // the sole provider application. The last entry and receipt are bound
        // by the P4a chain verifier in CaptureMixedManualHeldAsync; this
        // additionally retains their exact identities/digests for comparison.
        var last = await db.Set<WorkMetadataRevision>().AsNoTracking().SingleOrDefaultAsync(r => r.ItemId == request.ItemId &&
            r.Revision == current.HistoryRevision && r.Provider == MixedManualAction, ct);
        if (last == null || last.LibraryId != request.LibraryId || last.AuthorityRevision != current.OwnerRevision ||
            last.PolicyRevision != request.PolicyRevision || !last.CreatedAt.EqualsExact(current.LastRecordedAt)) return null;
        MixedManualSnapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<MixedManualSnapshot>(last.MetadataJson); }
        catch (JsonException) { return null; }
        if (snapshot == null || snapshot.RequestId == Guid.Empty || snapshot.Work != current.Work ||
            snapshot.ResultOwnersJson != current.OwnersJson) return null;
        var graph = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == snapshot.RequestId, ct);
        if (graph == null || graph.ActorId != current.ActorId || !ProviderDigest(graph.Fingerprint) ||
            !graph.RecordedAt.EqualsExact(last.CreatedAt)) return null;
        GraphReceiptEnvelope<MixedManualReceipt>? envelope;
        try { envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<MixedManualReceipt>>(graph.ResultJson); }
        catch (JsonException) { return null; }
        if (envelope is not { Result: not null } || envelope.Result.LibraryId != request.LibraryId ||
            envelope.Result.ItemId != request.ItemId || envelope.Result.RequestId != snapshot.RequestId ||
            envelope.Result.ResultItemRevision != request.ItemRevision || envelope.Result.HistoryRevision != current.HistoryRevision ||
            envelope.Result.OwnershipRevision != current.OwnerRevision || envelope.Result.MembershipRevision != current.MembershipRevision ||
            envelope.Result.PolicyRevision != request.PolicyRevision ||
            envelope.Result.SnapshotDigest != ManualDigest(last.MetadataJson)) return null;

        var terminal = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleOrDefaultAsync(e => e.ItemId == request.ItemId &&
            e.Phase == 2 && e.Status == "applied", ct);
        if (terminal == null || terminal.OperationId == Guid.Empty || terminal.RequestId == Guid.Empty ||
            terminal.ResultItemRevision is not > 0 || terminal.ResultHistoryRevision is not > 0 ||
            terminal.ResultItemRevision >= request.ItemRevision || terminal.ResultHistoryRevision >= current.HistoryRevision ||
            isolatedHost() != host || (await ManualAdminAsync(http, db))?.Proof != current.Auth ||
            !TryRestoreGeneration(http, gate, out var epoch) || epoch != current.RestoreGeneration) return null;

        return new(current, new(policy.LibraryId, policy.Mode, policy.SourcesJson, policy.Language, policy.Revision), host!,
            snapshot.RequestId, ManualDigest(graph), ManualDigest(last), terminal.OperationId, terminal.RequestId);
    }

    internal static async Task<StandaloneContinuationAuthority?> CaptureContinuationIsolatedAsync(StandaloneContinuationRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneProviderTextRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || request == null || request.LibraryId <= 0 || request.ItemId <= 0 ||
            request.ItemRevision <= 2 || request.PolicyRevision <= 0) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (library == null) return null;
        var first = await CaptureContinuationHeldAsync(runtime, http, db, mount, gate, isolatedHost, request, ct);
        return first != null && await CaptureContinuationHeldAsync(runtime, http, db, mount, gate, isolatedHost, request, ct) == first
            ? first : null;
    }

    private static bool ContinuationPolicy(PrimaryMetadataPolicy policy, StandaloneProviderTextRequest request)
    {
        if (policy.LibraryId != request.LibraryId || policy.Revision != request.PolicyRevision ||
            policy.Mode is not ("manual" or "confirm_first" or "automatic") ||
            string.IsNullOrWhiteSpace(policy.Language) || policy.Language.Length > 32 ||
            !policy.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || policy.SourcesJson.Length > 4096) return false;
        try
        {
            var sources = JsonSerializer.Deserialize<string[]>(policy.SourcesJson);
            return sources is { Length: > 0 and <= 16 } && sources.Distinct(StringComparer.Ordinal).Count() == sources.Length &&
                sources.All(c => OfficialScraperSdkAdapter.SupportedSources.Contains(c, StringComparer.Ordinal)) &&
                sources.Contains(request.Source, StringComparer.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    internal static StandaloneProviderFieldCandidate? ProjectContinuationCandidate(MediaLibraryType type, string source,
        StandaloneProviderTextRow? row)
    {
        if (row is null || row.Id is not { Length: > 0 and <= 128 }) return null;
        // Match the existing official text transport ID grammar and type,
        // including real positive TMDB numeric ID and opaque code ID.
        if (!(source == "tmdb" && type is (MediaLibraryType.Movie or MediaLibraryType.TvShow) &&
              row.Id.All(char.IsAsciiDigit) &&
              long.TryParse(row.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ||
              source == "code" && type == MediaLibraryType.Code && row.Id.Any(char.IsAsciiLetterOrDigit) &&
              row.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))) return null;
        return ProjectProviderFields(row.Id, row.Title, row.OriginalTitle, row.Year, row.Overview, type);
    }

    private static IReadOnlyDictionary<string, string>? ContinuationOwners(StandaloneWorkResult current, string? json)
    {
        if (json is not { Length: > 0 and <= 1024 }) return null;
        var owners = MediaFieldOwners.Parse(json);
        if (MediaFieldOwners.Serialize(owners) != json || owners.GetValueOrDefault("title") != MediaFieldOwners.Manual ||
            owners.Any(r => !ManualFields.Contains(r.Key, StringComparer.Ordinal) ||
                r.Value is not (MediaFieldOwners.Manual or "standalone-provider:tmdb" or "standalone-provider:code"))) return null;
        // Every existing value must have its exact owner; a provider-owned
        // null is not a candidate for backfill. Manual-owned null is valid
        // historical evidence of explicit clearing and stays protected.
        foreach (var field in ContinuationFieldOrder)
        {
            var hasValue = field switch { "original_title" => current.OriginalTitle != null, "year" => current.Year != null,
                _ => current.Overview != null };
            if (hasValue && !owners.ContainsKey(field) || !hasValue && owners.TryGetValue(field, out var owner) &&
                owner != MediaFieldOwners.Manual) return null;
            if (owners.TryGetValue(field, out var actual) &&
                (actual == "standalone-provider:tmdb" && current.Type is not (MediaLibraryType.Movie or MediaLibraryType.TvShow) ||
                 actual == "standalone-provider:code" && current.Type != MediaLibraryType.Code)) return null;
        }
        return owners;
    }

    internal static IReadOnlyList<string>? ContinuationAvailableFields(StandaloneWorkResult current, string? ownersJson,
        StandaloneProviderFieldCandidate candidate)
    {
        var owners = ContinuationOwners(current, ownersJson);
        if (owners == null || candidate.Fields.Type != current.Type || Normalize(candidate.Fields) != candidate.Fields) return null;
        return Array.AsReadOnly(ContinuationFieldOrder.Where(f => !owners.ContainsKey(f) && (f switch
        {
            "original_title" => current.OriginalTitle == null && candidate.Fields.OriginalTitle != null,
            "year" => current.Year == null && candidate.Fields.Year != null,
            "overview" => current.Overview == null && candidate.Fields.Overview != null,
            _ => false
        })).ToArray());
    }

    internal static StandaloneContinuationSelection? SelectContinuationFields(StandaloneWorkResult current, string? ownersJson,
        StandaloneProviderFieldCandidate candidate, IReadOnlyList<string>? selected)
    {
        if (selected is not { Count: > 0 and <= 3 } || !selected.SequenceEqual(ContinuationFieldOrder.Where(selected.Contains),
                StringComparer.Ordinal)) return null;
        var available = ContinuationAvailableFields(current, ownersJson, candidate);
        var owners = ContinuationOwners(current, ownersJson);
        if (available == null || owners == null || !selected.All(x => available.Contains(x, StringComparer.Ordinal))) return null;
        var proposed = Normalize(new(current.Title, current.Type,
            selected.Contains("original_title") ? candidate.Fields.OriginalTitle : current.OriginalTitle,
            selected.Contains("year") ? candidate.Fields.Year : current.Year,
            selected.Contains("overview") ? candidate.Fields.Overview : current.Overview));
        if (proposed == null || proposed.Title != current.Title || proposed.Type != current.Type) return null;
        var changed = ContinuationFieldOrder.Where(selected.Contains).ToArray();
        return new(proposed, Array.AsReadOnly(changed), available,
            Array.AsReadOnly(ManualFields.Where(owners.ContainsKey).ToArray()));
    }

    internal static string ContinuationPreviewDigest(StandaloneContinuationAuthority authority, StandaloneProviderTextRequest request,
        Guid nonce, StandaloneProviderFieldCandidate candidate, StandaloneContinuationSelection selection) =>
        ManualDigest(new { version = 1, kind = "standalone_provider_continuation_preview", nonce, request, authority,
            candidate, proposed = selection.Proposed, changed = selection.ChangedFields });
}
