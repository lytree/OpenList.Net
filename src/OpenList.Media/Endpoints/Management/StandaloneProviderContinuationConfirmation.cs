using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

// P4c2a: separate default-off confirmation issuer. An ordinary C1 display
// preview/digest is never a durable approval and cannot be submitted here.
internal sealed record StandaloneContinuationConfirmationRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneContinuationConfirmationReview(Guid ConfirmationNonce,
    StandaloneContinuationPreview Review, DateTimeOffset ExpiresAt);
internal sealed record StandaloneContinuationPendingStamp(Guid OperationId, Guid RequestId, DateTimeOffset RecordedAt, string RowDigest);
internal sealed record StandaloneContinuationIntentBinding(Guid OperationId, Guid RequestId,
    StandaloneProviderTextRequest Request, StandaloneContinuationAuthority Authority, Guid ReviewNonce,
    StandaloneProviderFieldCandidate Candidate, StandaloneContinuationSelection Selection, string CandidateDigest,
    string ScopeDigest, string SelectionDigest);

// No real provider adapter, search, network, URL, image or credentials are
// part of this seam. Only isolated test callers may supply synthetic detail.
internal interface IStandaloneContinuationSyntheticDetail
{
    Task<StandaloneProviderTextRow?> FreshAsync(StandaloneProviderHostStamp host, string externalId,
        OpenList.Media.Domain.MediaLibraryType type, string language, CancellationToken ct);
}

internal sealed class StandaloneProviderContinuationConfirmation(StandaloneContinuationConfirmationRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly object JournalMarker = new();
    private static readonly object PreparedMarker = new();
    private readonly StandaloneContinuationRuntime continuationRuntime = new(runtime.IsolatedEnabled, runtime.AdminUserId);
    private readonly StandaloneProviderContinuationPlanner planner = new(new(runtime.IsolatedEnabled, runtime.AdminUserId),
        http, db, mount, gate, isolatedHost, clock);
    private readonly MemoryCache reviews = new(new MemoryCacheOptions { SizeLimit = 64 });

    private sealed class ReviewPlan(StandaloneContinuationAuthority authority, StandaloneProviderTextRequest request,
        StandaloneProviderFieldCandidate candidate, StandaloneContinuationConfirmationReview result, long startStamp)
    {
        private int consumed;
        internal StandaloneContinuationAuthority Authority { get; } = authority;
        internal StandaloneProviderTextRequest Request { get; } = request;
        internal StandaloneProviderFieldCandidate Candidate { get; } = candidate;
        internal StandaloneContinuationConfirmationReview Result { get; } = result;
        internal long StartStamp { get; } = startStamp;
        internal bool Consume() => Interlocked.Exchange(ref consumed, 1) == 0;
    }

    internal sealed class IssuedIntent(object marker, StandaloneContinuationIntentBinding binding,
        TimeProvider issuedClock, DateTimeOffset expiry, long startStamp)
    {
        private int consumed;
        internal StandaloneContinuationIntentBinding Binding { get; } = binding;
        internal bool IsAlive(TimeProvider clock) => ReferenceEquals(marker, JournalMarker) &&
            ReferenceEquals(clock, issuedClock) && clock.GetUtcNow() < expiry && clock.GetTimestamp() >= startStamp &&
            clock.GetElapsedTime(startStamp) < Lifetime;
        internal bool ConsumeForJournal(TimeProvider clock) => IsAlive(clock) && Interlocked.Exchange(ref consumed, 1) == 0;
    }

    // Private issuance, clock and actual originating store identity. The
    // separately gated C2b writer must still re-capture current storage.
    internal sealed class PreparedContinuation(object marker, StandaloneContinuationIntentBinding binding,
        StandaloneContinuationPendingStamp pending, StandaloneProviderTextRow fresh, OpenListDbContext issuedStore,
        TimeProvider issuedClock, DateTimeOffset expiry, long startStamp)
    {
        private int consumed;
        internal StandaloneContinuationIntentBinding Binding { get; } = binding;
        internal StandaloneContinuationPendingStamp Pending { get; } = pending;
        internal StandaloneProviderTextRow Fresh { get; } = fresh;
        internal bool IsAlive(TimeProvider clock) => ReferenceEquals(marker, PreparedMarker) &&
            ReferenceEquals(clock, issuedClock) && clock.GetUtcNow() < expiry && clock.GetTimestamp() >= startStamp &&
            clock.GetElapsedTime(startStamp) < Lifetime;
        internal bool BelongsToStore(OpenListDbContext candidate)
        {
            try
            {
                // Reading the actual configured connection also refuses an
                // already disposed origin even when it is the same object.
                var origin = issuedStore.Database.GetDbConnection();
                if (string.IsNullOrWhiteSpace(origin.DataSource) || issuedStore.Database.ProviderName == null) return false;
                return ReferenceEquals(issuedStore, candidate) || StandaloneProviderContinuationIntentJournal.SameStore(issuedStore, candidate);
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or System.Data.Common.DbException)
            {
                return false;
            }
        }
        internal bool TryConsumeForApply(TimeProvider clock) => IsAlive(clock) && Interlocked.Exchange(ref consumed, 1) == 0;
    }

    private bool Alive(DateTimeOffset expiry, long startStamp) => clock.GetUtcNow() < expiry &&
        clock.GetTimestamp() >= startStamp && clock.GetElapsedTime(startStamp) < Lifetime;

    private async Task<StandaloneContinuationAuthority?> CurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
    {
        var current = await StandaloneWorkEndpoints.CaptureContinuationIsolatedAsync(continuationRuntime,
            http, db, mount, gate, isolatedHost, request, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        return current != null && current.Current.Auth.ValidFromUtc <= now && current.Current.Auth.ValidToUtc > now
            ? current : null;
    }

    internal async Task<StandaloneContinuationConfirmationReview?> PrepareSyntheticReviewAsync(StandaloneProviderTextRequest request,
        IReadOnlyList<StandaloneProviderTextRow>? candidates, string selectedId, StandaloneProviderTextRow? detail,
        IReadOnlyList<string>? selected, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0) return null;
        var start = clock.GetTimestamp(); var expires = clock.GetUtcNow().Add(Lifetime);
        var current = await CurrentAsync(request, ct);
        if (current == null) return null;
        var plan = await planner.PlanFromSyntheticRowsAsync(request, candidates, ct);
        if (plan == null) return null;
        var preview = await planner.PreviewFromSyntheticDetailAsync(plan.Nonce, request, selectedId, detail, selected, ct);
        if (preview == null) return null;
        if (preview.ExpiresAt < expires) expires = preview.ExpiresAt;
        var candidate = StandaloneWorkEndpoints.ProjectContinuationCandidate(current.Current.Work.Type, request.Source, detail);
        if (candidate == null || candidate.Id != selectedId ||
            preview.PreviewDigest != StandaloneWorkEndpoints.ContinuationPreviewDigest(current, request, plan.Nonce, candidate, preview.Selection) ||
            !Alive(expires, start) || await CurrentAsync(request, ct) != current || !Alive(expires, start)) return null;
        var nonce = Guid.NewGuid();
        if (nonce == plan.Nonce || reviews.Get<ReviewPlan>(nonce) != null) return null;
        var result = new StandaloneContinuationConfirmationReview(nonce, preview, expires);
        reviews.Set(nonce, new ReviewPlan(current, request, candidate, result, start),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return result;
    }

    internal async Task<PreparedContinuation?> ConfirmSyntheticIntentAsync(Guid nonce, StandaloneProviderTextRequest request,
        Guid requestId, IReadOnlyList<string>? selected, IStandaloneContinuationSyntheticDetail syntheticDetail,
        CancellationToken ct = default)
    {
        if (nonce == Guid.Empty || reviews.Get<ReviewPlan>(nonce) is not { } plan || !plan.Consume()) return null;
        reviews.Remove(nonce);
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || requestId == Guid.Empty || requestId == nonce || requestId == plan.Result.Review.Nonce ||
            request != plan.Request || selected == null ||
            !selected.SequenceEqual(plan.Result.Review.Selection.ChangedFields, StringComparer.Ordinal) ||
            !Alive(plan.Result.ExpiresAt, plan.StartStamp) || await CurrentAsync(request, ct) != plan.Authority) return null;
        var selection = StandaloneWorkEndpoints.SelectContinuationFields(plan.Authority.Current.Work, plan.Authority.Current.OwnersJson,
            plan.Candidate, selected);
        if (selection == null || selection.Proposed != plan.Result.Review.Selection.Proposed ||
            !selection.ChangedFields.SequenceEqual(plan.Result.Review.Selection.ChangedFields, StringComparer.Ordinal)) return null;
        var binding = StandaloneWorkEndpoints.NewContinuationIntentBinding(nonce, requestId, request, plan.Authority,
            plan.Result.Review.Nonce, plan.Candidate, selection);
        var issued = new IssuedIntent(JournalMarker, binding, clock, plan.Result.ExpiresAt, plan.StartStamp);
        var journal = new StandaloneProviderContinuationIntentJournal(runtime, http, db, mount, gate, isolatedHost, clock);
        try
        {
            var pending = await journal.BeginAsync(issued, ct);
            if (pending == null || !issued.IsAlive(clock) || !await journal.IsPendingAsync(issued, pending, ct) || !issued.IsAlive(clock)) return null;
            ct.ThrowIfCancellationRequested();
            // Exactly once; known durable intent and independent readback
            // precede synthetic detail. No retry/dispatch after uncertainty.
            var fresh = await syntheticDetail.FreshAsync(binding.Authority.Host, binding.Candidate.Id,
                binding.Authority.Current.Work.Type, binding.Authority.Policy.Language, ct);
            if (fresh == null || !issued.IsAlive(clock) ||
                StandaloneWorkEndpoints.ProjectContinuationCandidate(binding.Authority.Current.Work.Type, request.Source, fresh) != binding.Candidate ||
                !await journal.IsPendingAsync(issued, pending, ct) || !issued.IsAlive(clock)) return null;
            return new(PreparedMarker, binding, StandaloneWorkEndpoints.ContinuationPendingStamp(pending), fresh, db, clock, plan.Result.ExpiresAt, plan.StartStamp);
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            // A committed pending row is intentionally left quarantined on
            // any unknown result or fresh-detail error. Never redispatch.
            return null;
        }
    }

    public void Dispose() { reviews.Dispose(); planner.Dispose(); }
}

internal static partial class StandaloneWorkEndpoints
{
    internal static StandaloneContinuationIntentBinding NewContinuationIntentBinding(Guid operationId, Guid requestId,
        StandaloneProviderTextRequest request, StandaloneContinuationAuthority authority, Guid reviewNonce,
        StandaloneProviderFieldCandidate candidate, StandaloneContinuationSelection selection)
    {
        var scopeDigest = ManualDigest(authority);
        var selectionDigest = ManualDigest(selection.ChangedFields);
        var candidateDigest = ManualDigest(new { version = 1, kind = "standalone_provider_continuation_intent", operationId,
            requestId, reviewNonce, request, scopeDigest, candidate, proposed = selection.Proposed, selectionDigest });
        return new(operationId, requestId, request, authority, reviewNonce, candidate, selection, candidateDigest, scopeDigest, selectionDigest);
    }
}
