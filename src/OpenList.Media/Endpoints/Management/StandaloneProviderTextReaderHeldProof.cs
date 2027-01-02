using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Independent C text grant evidence, without a target JWT or any text DTO.
// An admin review of this binding is never an actual reader authorization.
internal sealed record StandaloneProviderTextReaderTargetGrantBinding(StandaloneProviderTextReaderScope CurrentScope,
    StandaloneProviderReaderHistoryProof History, long HistoricalActorId, long GrantSequence, Guid GrantRequestId,
    string GrantEventDigest, string RecordedScopeDigest, Guid DurableEpoch, long DurableEpochRevision,
    Guid LiveRestoreGeneration, string NamespaceDigest);
internal sealed record StandaloneProviderTextReaderAdminTargetReview(StandaloneProviderTextReaderTargetGrantBinding Binding,
    ContentPlaybackAuthProof AdminAuth, DateTimeOffset AdminUpdatedAt, DateTimeOffset TargetAccountUpdatedAt);

internal sealed partial class StandaloneProviderTextReaderCapture
{
    private sealed record ReaderProofSnapshot(StandaloneProviderTextReaderProof Proof, string NamespaceDigest);

    private async Task<ReaderProofSnapshot?> ActualReaderProofHeldAsync(long libraryId, long itemId, CancellationToken ct)
    {
        var current = await ReadCurrentHeldAsync(libraryId, itemId, ct);
        return current == null ? null : new(current.Read.Proof, current.NamespaceDigest);
    }

    // This path is deliberately separate from actual reader authentication.
    // Target's account/ACL/grant are the exact durable evidence from DB, not
    // a synthetic JWT, impersonation, or the admin's own reader authority.
    private async Task<StandaloneProviderTextReaderAdminTargetReview?> AdminTargetOnceHeldAsync(
        StandaloneProviderTextReaderTarget target, CancellationToken ct)
    {
        if (!Enabled() || !Epoch(out var live)) return null;
        var admin = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(HeldRequest, HeldOrigin);
        if (admin is not { } actual || actual.Actor.Id != HeldHistoricalAdminId ||
            actual.Actor.Id <= 0 || actual.Actor.Disabled || !actual.Actor.IsAdmin()) return null;
        var account = await HeldOrigin.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == target.ReaderId && !u.Disabled, ct);
        if (account == null) return null;
        var data = await CaptureTargetDataHeld(target.LibraryId, target.ItemId, account, ct);
        if (data == null || data.HistoricalActorId != actual.Actor.Id) return null;
        var grant = await GrantEvidenceHeld(data.Scope, data.History, data.HistoricalActorId, live, data.NamespaceDigest, ct);
        if (grant == null) return null;
        var targetAgain = await HeldOrigin.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == target.ReaderId && !u.Disabled, ct);
        var adminAgain = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(HeldRequest, HeldOrigin);
        if (targetAgain == null || ContentPlaybackGrantEndpoints.ActorDigest(targetAgain) != grant.CurrentScope.ReaderAccountDigest ||
            targetAgain.UpdatedAt != account.UpdatedAt || adminAgain is not { } fresh ||
            fresh.Actor.Id != actual.Actor.Id || !fresh.Actor.IsAdmin() || fresh.Actor.Disabled ||
            fresh.Actor.UpdatedAt != actual.Actor.UpdatedAt || fresh.Proof != actual.Proof ||
            !Epoch(out var final) || final != live) return null;
        return new(grant, actual.Proof, actual.Actor.UpdatedAt, account.UpdatedAt);
    }

    private async Task<StandaloneProviderTextReaderAdminTargetReview?> AdminTargetReviewHeldAsync(
        StandaloneProviderTextReaderTarget target, CancellationToken ct)
    {
        var first = await AdminTargetOnceHeldAsync(target, ct);
        return first != null && await AdminTargetOnceHeldAsync(target, ct) == first ? first : null;
    }

    // A callback can only use the proof while the same actual gate, root
    // and library leases are held. No proof, text or lease is returned by
    // the factory. Recheck failure is sticky. A callback that doesn't
    // freshly recheck cannot report success.
    private sealed class HeldState<T>(T initial, Func<CancellationToken,Task<T?>> capture) where T:class
    {
        private readonly SemaphoreSlim serial = new(1,1);
        private int active = 1, checkedFresh;
        private void Invalidate() => Interlocked.Exchange(ref active, 0);
        internal bool CanComplete => Volatile.Read(ref active) == 1 &&
            Volatile.Read(ref checkedFresh) == 1 && serial.CurrentCount == 1;
        internal async Task<T?> RecheckAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref active) != 1) return null;
            bool entered;
            try { entered = await serial.WaitAsync(0, ct); }
            catch { Invalidate(); throw; }
            if (!entered)
            {
                Invalidate();
                return null;
            }
            try
            {
                if (Volatile.Read(ref active) != 1) return null;
                var actual = await capture(ct);
                ct.ThrowIfCancellationRequested();
                if (actual == null || !EqualityComparer<T>.Default.Equals(actual, initial) ||
                    Volatile.Read(ref active) != 1)
                {
                    Invalidate();
                    return null;
                }
                Interlocked.Exchange(ref checkedFresh, 1);
                return actual;
            }
            catch { Invalidate(); throw; }
            finally { serial.Release(); }
        }
        internal async Task CloseAsync()
        {
            Invalidate();
            // A callback cannot leave an outstanding recheck running
            // after the leases are released, even on cancellation.
            await serial.WaitAsync(CancellationToken.None);
            serial.Release();
        }
    }

    private async Task<bool> WithHeldAsync<T>(long libraryId, long itemId,
        Func<CancellationToken,Task<T?>> capture, Func<HeldState<T>,CancellationToken,Task<bool>> use,
        CancellationToken ct) where T:class
    {
        if (!Enabled() || libraryId <= 0 || itemId <= 0) return false;
        ct.ThrowIfCancellationRequested();
        // Same order and exact same request-scoped DB as the original reader.
        using var permit = HeldMaintenance.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(HeldOrigin);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(HeldOrigin, libraryId);
        if (lease == null) return false;
        var initial = await capture(ct);
        if (initial == null) return false;
        var state = new HeldState<T>(initial, capture);
        try
        {
            var result = await use(state, ct);
            ct.ThrowIfCancellationRequested();
            return result && state.CanComplete;
        }
        finally { await state.CloseAsync(); }
    }

    internal sealed class ActualReaderHeld
    {
        private readonly HeldState<ReaderProofSnapshot> state;
        private ActualReaderHeld(HeldState<ReaderProofSnapshot> state) => this.state=state;
        // Existing actual ReaderAuth is included only on this distinct reader
        // surface. No Work DTO is exposed, and the handle cannot change target.
        internal async Task<StandaloneProviderTextReaderProof?> RecheckAsync(CancellationToken ct=default) =>
            (await state.RecheckAsync(ct))?.Proof;
        internal static Task<bool> RunAsync(StandaloneProviderTextReaderCapture source, long libraryId, long itemId,
            Func<ActualReaderHeld,CancellationToken,Task<bool>> use, CancellationToken ct) =>
            source.WithHeldAsync(libraryId,itemId,
                token=>source.ActualReaderProofHeldAsync(libraryId,itemId,token),
                (state,token)=>use(new ActualReaderHeld(state),token),ct);
    }
    internal sealed class AdminTargetHeld
    {
        private readonly HeldState<StandaloneProviderTextReaderAdminTargetReview> state;
        private AdminTargetHeld(HeldState<StandaloneProviderTextReaderAdminTargetReview> state) => this.state=state;
        // Review proof has AdminAuth only; no target ReaderAuth exists here.
        internal Task<StandaloneProviderTextReaderAdminTargetReview?> RecheckAsync(CancellationToken ct=default) =>
            state.RecheckAsync(ct);
        internal static Task<bool> RunAsync(StandaloneProviderTextReaderCapture source,
            StandaloneProviderTextReaderTarget target, Func<AdminTargetHeld,CancellationToken,Task<bool>> use, CancellationToken ct) =>
            target == null || target.ReaderId <= 0 ? Task.FromResult(false) :
            source.WithHeldAsync(target.LibraryId,target.ItemId,
                token=>source.AdminTargetReviewHeldAsync(target,token),
                (state,token)=>use(new AdminTargetHeld(state),token),ct);
    }

    // Internal only: B2 must independently verify its own poster-specific
    // authority and object, recheck immediately before sending any bounded
    // body, and complete the flush inside the callback. No poster grant,
    // body, route or ordinary-user authorization is implemented here.
    internal Task<bool> WithActualReaderProofHeldAsync(long libraryId, long itemId,
        Func<ActualReaderHeld,CancellationToken,Task<bool>> use, CancellationToken ct=default) =>
        ActualReaderHeld.RunAsync(this,libraryId,itemId,use,ct);
    // Writer review is not a reader proof and must never authorize a body.
    internal Task<bool> WithAdminTargetGrantReviewHeldAsync(StandaloneProviderTextReaderTarget target,
        Func<AdminTargetHeld,CancellationToken,Task<bool>> use, CancellationToken ct=default) =>
        AdminTargetHeld.RunAsync(this,target,use,ct);
}
