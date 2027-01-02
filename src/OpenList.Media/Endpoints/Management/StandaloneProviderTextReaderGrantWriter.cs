using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// P4d1c, isolated and unregistered. No user-facing grant route or restore
// rotation. A writer review is not a reader's JWT or an authorization proof.
internal sealed record StandaloneProviderTextReaderWriterRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderTextReaderTarget(long ReaderId, long LibraryId, long ItemId);
internal sealed record StandaloneProviderTextReaderGrantReview(Guid Nonce, StandaloneProviderTextReaderTarget Target,
    string Action, long ExpectedSequence, string ScopeDigest, DateTimeOffset ExpiresAt);
internal sealed record StandaloneProviderTextReaderGrantCommand(Guid Nonce, Guid RequestId, StandaloneProviderTextReaderTarget Target,
    string Action, long ExpectedSequence);
internal sealed record StandaloneProviderTextReaderGrantResult(StandaloneProviderTextReaderTarget Target,
    string Action, long Sequence, Guid RequestId, string EventDigest);

internal sealed partial class StandaloneProviderTextReaderCapture
{
    // Nested solely to share the private neutral data verifier. Reader
    // entry points still demand actual target JWT and exact request DI.
    // There is no public constructor or seam accepting a caller's proof.
    internal sealed class GrantWriter(StandaloneProviderTextReaderWriterRuntime writerRuntime,
        HttpContext request, OpenListDbContext origin, MountService mounts,
        IOperationMaintenanceGate maintenance, TimeProvider clock) : IDisposable
    {
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
        private readonly MemoryCache plans = new(new MemoryCacheOptions { SizeLimit = 64 });
        private readonly StandaloneProviderTextReaderCapture source =
            new(new(writerRuntime.IsolatedEnabled, writerRuntime.AdminUserId), request, origin, mounts, maintenance);
        private sealed record EpochStamp(Guid Id, long Revision, DateTimeOffset UpdatedAt);
        private sealed record ChainStamp(EpochStamp? Epoch, long Sequence, string Digest, string? LastDigest,
            string? LastAction, Guid? LastEpoch, long? LastEpochRevision, DateTimeOffset? LastRecordedAt);
        private sealed record ChainState(ChainStamp Stamp, List<StandaloneProviderTextReaderGrantEvent> Rows);
        // Only identity/revision fields; revoke never reads title, overview,
        // provider history, asset, root content or target account data.
        private sealed record IdentityStamp(DateTimeOffset LibraryCreatedAt, DateTimeOffset LibraryUpdatedAt, long RootVersion,
            DateTimeOffset ItemCreatedAt, long CurrentItemRevision, long OwnerRevision, bool OwnerArchived);
        private sealed record DataStamp(IdentityStamp Identity, StandaloneProviderTextReaderScope Scope,
            DateTimeOffset? TargetAccountUpdatedAt, string? NamespaceDigest);
        private sealed record Snapshot(ContentPlaybackAuthProof AdminAuth, DateTimeOffset AdminUpdatedAt, Guid LiveEpoch,
            ChainStamp Chain, DataStamp Data);
        private sealed class Plan(OpenListDbContext issuedBy, StandaloneProviderTextReaderGrantReview review,
            Snapshot before, long start)
        {
            private int consumed;
            internal OpenListDbContext IssuedBy { get; } = issuedBy;
            internal StandaloneProviderTextReaderGrantReview Review { get; } = review;
            internal Snapshot Before { get; } = before;
            internal long Start { get; } = start;
            internal bool Consume() => Interlocked.Exchange(ref consumed, 1) == 0;
        }
        private sealed record Committed(Snapshot Before, ChainStamp After, StandaloneProviderTextReaderGrantEvent Event);

        private bool Enabled() => writerRuntime.IsolatedEnabled && writerRuntime.AdminUserId > 0 && source.Enabled();
        private static bool Key(StandaloneProviderTextReaderTarget target) =>
            target.ReaderId > 0 && target.LibraryId > 0 && target.ItemId > 0;
        private static bool Action(string value) => value is "allow" or "revoke";
        private bool Alive(Plan plan) => clock.GetUtcNow() < plan.Review.ExpiresAt &&
            clock.GetTimestamp() >= plan.Start && clock.GetElapsedTime(plan.Start) < Lifetime &&
            plan.Before.AdminAuth.ValidFromUtc <= clock.GetUtcNow().UtcDateTime &&
            plan.Before.AdminAuth.ValidToUtc > clock.GetUtcNow().UtcDateTime;

        private async Task<(User Actor, ContentPlaybackAuthProof Proof)?> Admin(OpenListDbContext candidate)
        {
            if (!Enabled() || (!ReferenceEquals(candidate, origin) &&
                !StandaloneProviderContinuationIntentJournal.SameStore(candidate, origin))) return null;
            var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(request, candidate);
            return auth is { } actual && actual.Actor.Id == writerRuntime.AdminUserId &&
                actual.Actor.Id > 0 && !actual.Actor.Disabled && actual.Actor.IsAdmin() ? actual : null;
        }

        private static IQueryable<StandaloneProviderTextReaderGrantEvent> Rows(OpenListDbContext db,
            StandaloneProviderTextReaderTarget target) => db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking()
                .Where(r => r.ReaderId == target.ReaderId && r.LibraryId == target.LibraryId && r.ItemId == target.ItemId);

        private static ChainStamp Stamp(EpochStamp? epoch, IReadOnlyList<StandaloneProviderTextReaderGrantEvent> rows) =>
            new(epoch, rows.Count == 0 ? 0 : rows[^1].Sequence, Hash(rows),
                rows.LastOrDefault()?.EventDigest, rows.LastOrDefault()?.Action, rows.LastOrDefault()?.Epoch,
                rows.LastOrDefault()?.EpochRevision, rows.LastOrDefault()?.RecordedAt);

        private async Task<ChainState?> Chain(OpenListDbContext db, StandaloneProviderTextReaderCapture capture,
            StandaloneProviderTextReaderTarget target, CancellationToken ct)
        {
            var epochs = await db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().Take(2).ToListAsync(ct);
            if (epochs.Count > 1 || epochs.Count == 1 && !StandaloneProviderTextReaderEvidenceRules.ValidEpoch(epochs[0])) return null;
            EpochStamp? epoch = epochs.Count == 0 ? null : new(epochs[0].Epoch, epochs[0].Revision, epochs[0].UpdatedAt);
            var rows = await Rows(db, target).OrderBy(r => r.Sequence)
                .Take(StandaloneProviderTextReaderEvidenceRules.MaximumChain + 1).ToListAsync(ct);
            if (epoch == null && (rows.Count != 0 || await db.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(ct))) return null;
            if (epoch != null && !await PosterReaderOwnIdsAvailable(db, [epoch.Id], ct)) return null;
            if (rows.Count != 0)
            {
                if (epoch == null || !StandaloneProviderTextReaderEvidenceRules.ValidChain(rows) ||
                    rows.Any(r => r.EpochRevision > epoch.Revision || r.EpochRevision == epoch.Revision && r.Epoch != epoch.Id ||
                        r.Action != "restore_revoke" && r.ActorId != writerRuntime.AdminUserId)) return null;
                if (!await PosterReaderOwnIdsAvailable(db, rows.Select(r => r.Epoch).Distinct().ToArray(), ct) ||
                    !await IdsAvailable(db, capture, rows.Select(r => r.RequestId).ToArray(), checkNewLedger: false, ct)) return null;
            }
            return new(Stamp(epoch, rows), rows);
        }

        private static async Task<bool> IdsAvailable(OpenListDbContext db, StandaloneProviderTextReaderCapture capture,
            Guid[] ids, bool checkNewLedger, CancellationToken ct)
        {
            if (ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Length ||
                !await PosterReaderOwnIdsAvailable(db, ids, ct) ||
                await db.Set<ResourceGraphReceipt>().AnyAsync(r => ids.Contains(r.RequestId), ct) ||
                await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => ids.Contains(e.OperationId) || ids.Contains(e.RequestId), ct) ||
                await db.Set<StandalonePosterEvent>().AnyAsync(e => ids.Contains(e.OperationId) || ids.Contains(e.RequestId), ct) ||
                checkNewLedger && await db.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(r => ids.Contains(r.RequestId), ct) ||
                await capture.AnyForeignPreview(ids, [], ct)) return false;
            return true;
        }

        private async Task<IdentityStamp?> Identity(OpenListDbContext db, StandaloneProviderTextReaderTarget target, CancellationToken ct)
        {
            // Project no work text; archived or offline work can still have
            // grants revoked by actual current rightful administrator.
            var lib = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == target.LibraryId &&
                l.CreatedBy == writerRuntime.AdminUserId).Select(l => new { l.CreatedAt, l.UpdatedAt, l.RootVersion }).SingleOrDefaultAsync(ct);
            var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i => i.Id == target.ItemId &&
                i.LibraryId == target.LibraryId && i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null)
                .Select(i => new { i.CreatedAt, i.Revision }).SingleOrDefaultAsync(ct);
            var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == target.ItemId &&
                o.PrimaryLibraryId == target.LibraryId, ct);
            return lib == null || item == null || owner == null || owner.Revision <= 0 || item.Revision <= 0 ? null :
                new(lib.CreatedAt.ToUniversalTime(), lib.UpdatedAt.ToUniversalTime(), lib.RootVersion,
                    item.CreatedAt.ToUniversalTime(), item.Revision, owner.Revision, owner.Archived);
        }

        private async Task<(Snapshot State, ChainState Chain)?> Capture(OpenListDbContext db,
            StandaloneProviderTextReaderTarget target, string action, CancellationToken ct)
        {
            var capture = ReferenceEquals(db, origin) ? source :
                new StandaloneProviderTextReaderCapture(new(writerRuntime.IsolatedEnabled, writerRuntime.AdminUserId),
                    request, db, mounts, maintenance);
            var admin = await Admin(db);
            if (admin == null || !capture.Epoch(out var live)) return null;
            var chain = await Chain(db, capture, target, ct);
            var identity = await Identity(db, target, ct);
            if (chain == null || identity == null) return null;
            DataStamp data;
            if (action == "allow")
            {
                // Actual admin is separate from exact target account. No
                // target JWT is forged/required and no admin text is returned.
                var targetAccount = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == target.ReaderId && !u.Disabled, ct);
                if (targetAccount == null) return null;
                var verified = await capture.CaptureTargetDataHeld(target.LibraryId, target.ItemId, targetAccount, ct);
                if (verified == null || verified.HistoricalActorId != writerRuntime.AdminUserId ||
                    !verified.Scope.ItemCreatedAt.EqualsExact(identity.ItemCreatedAt) ||
                    !verified.Scope.LibraryCreatedAt.EqualsExact(identity.LibraryCreatedAt) ||
                    !verified.Scope.LibraryUpdatedAt.EqualsExact(identity.LibraryUpdatedAt) ||
                    verified.Scope.ItemRevision != identity.CurrentItemRevision || verified.Scope.OwnershipRevision != identity.OwnerRevision ||
                    verified.Scope.RootVersion != identity.RootVersion || identity.OwnerArchived) return null;
                var freshTarget = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == target.ReaderId && !u.Disabled, ct);
                if (freshTarget == null || ContentPlaybackGrantEndpoints.ActorDigest(freshTarget) != verified.Scope.ReaderAccountDigest) return null;
                data = new(identity, verified.Scope, targetAccount.UpdatedAt, verified.NamespaceDigest);
            }
            else if (action == "revoke")
            {
                var prior = chain.Rows.LastOrDefault();
                var old = prior == null ? null : StandaloneProviderTextReaderEvidenceRules.ReadScope(prior);
                if (old == null || chain.Stamp.Epoch == null || prior!.Epoch != chain.Stamp.Epoch.Id ||
                    prior.EpochRevision != chain.Stamp.Epoch.Revision ||
                    !old.ItemCreatedAt.EqualsExact(identity.ItemCreatedAt) ||
                    !old.LibraryCreatedAt.EqualsExact(identity.LibraryCreatedAt)) return null;
                // Historical scope is copied, never rebuilt. No target JWT,
                // ACL or content lookup is required for narrowing authority.
                data = new(identity, old, null, null);
            }
            else return null;
            var freshAdmin = await Admin(db);
            if (freshAdmin?.Proof != admin.Value.Proof || !capture.Epoch(out var end) || end != live) return null;
            return (new(admin.Value.Proof, admin.Value.Actor.UpdatedAt, live, chain.Stamp, data), chain);
        }

        private static bool Eligible(Snapshot state, string action, long expected)
        {
            var chain = state.Chain;
            if (expected < 0 || chain.Sequence != expected || chain.Sequence >= StandaloneProviderTextReaderEvidenceRules.MaximumChain) return false;
            if (action == "allow") return chain.Sequence == 0 || chain.LastAction is "revoke" or "restore_revoke";
            return action == "revoke" && chain.Sequence > 0 && chain.LastAction == "allow" && chain.Epoch != null &&
                chain.LastEpoch == chain.Epoch.Id && chain.LastEpochRevision == chain.Epoch.Revision;
        }

        internal async Task<StandaloneProviderTextReaderGrantReview?> PreviewAsync(StandaloneProviderTextReaderTarget target,
            string action, long expectedSequence, CancellationToken ct = default)
        {
            if (!Enabled() || !Key(target) || !Action(action) || expectedSequence < 0) return null;
            var start = clock.GetTimestamp(); var expiry = clock.GetUtcNow().Add(Lifetime);
            using var permit = maintenance.TryEnterBackgroundOperation();
            using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(origin);
            using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(origin, target.LibraryId);
            if (lease == null) return null;
            try
            {
                var first = await Capture(origin, target, action, ct);
                if (first == null || !Eligible(first.Value.State, action, expectedSequence)) return null;
                var second = await Capture(origin, target, action, ct);
                if (second?.State != first.Value.State) return null;
                var id = Guid.NewGuid();
                if (plans.Get<Plan>(id) != null || !await IdsAvailable(origin, source, [id], true, ct)) return null;
                var review = new StandaloneProviderTextReaderGrantReview(id, target, action, expectedSequence,
                    StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(first.Value.State.Data.Scope), expiry);
                var plan = new Plan(origin, review, first.Value.State, start);
                if (!Alive(plan)) return null;
                plans.Set(id, plan, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
                return review;
            }
            catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException or OperationCanceledException)
            { return null; }
        }

        private async Task<bool> Fence(Snapshot before, StandaloneProviderTextReaderTarget target, string action, CancellationToken ct)
        {
            var identity = before.Data.Identity; var scope = before.Data.Scope;
            if (await origin.Users.Where(u => u.Id == writerRuntime.AdminUserId && !u.Disabled && u.UpdatedAt == before.AdminUpdatedAt)
                    .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt), ct) != 1 ||
                await origin.MediaLibraries.Where(l => l.Id == target.LibraryId && l.CreatedBy == writerRuntime.AdminUserId &&
                    l.CreatedAt == identity.LibraryCreatedAt && l.UpdatedAt == identity.LibraryUpdatedAt && l.RootVersion == identity.RootVersion)
                    .ExecuteUpdateAsync(set => set.SetProperty(l => l.RootVersion, l => l.RootVersion), ct) != 1 ||
                await origin.MediaItems.IgnoreQueryFilters().Where(i => i.Id == target.ItemId && i.LibraryId == target.LibraryId &&
                    i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null && i.CreatedAt == identity.ItemCreatedAt &&
                    i.Revision == identity.CurrentItemRevision).ExecuteUpdateAsync(set => set.SetProperty(i => i.Revision, i => i.Revision), ct) != 1 ||
                await origin.Set<MediaWorkOwnership>().Where(o => o.ItemId == target.ItemId && o.PrimaryLibraryId == target.LibraryId &&
                    o.Archived == identity.OwnerArchived && o.Revision == identity.OwnerRevision)
                    .ExecuteUpdateAsync(set => set.SetProperty(o => o.Revision, o => o.Revision), ct) != 1) return false;
            var epoch = before.Chain.Epoch;
            if (epoch != null && await origin.Set<StandaloneProviderTextReaderEpoch>().Where(e =>
                    e.Id == 1 && e.Epoch == epoch.Id && e.Revision == epoch.Revision && e.UpdatedAt == epoch.UpdatedAt)
                    .ExecuteUpdateAsync(set => set.SetProperty(e => e.Revision, e => e.Revision), ct) != 1) return false;
            if (action == "revoke") return true;
            // Granting, unlike revoking, requires current complete reader scope.
            return before.Data.TargetAccountUpdatedAt.HasValue &&
                await origin.Users.Where(u => u.Id == target.ReaderId && !u.Disabled && u.UpdatedAt == before.Data.TargetAccountUpdatedAt.Value)
                    .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, u => u.UpdatedAt), ct) == 1 &&
                await origin.Set<MediaGraphConsumerGrant>().Where(g => g.UserId == target.ReaderId && g.LibraryId == target.LibraryId &&
                    g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0 && g.Allowed && g.Revision == scope.LibraryGrantRevision &&
                    g.ChangedBy == scope.LibraryGrantActorId && g.ChangedAt == scope.LibraryGrantChangedAt)
                    .ExecuteUpdateAsync(set => set.SetProperty(g => g.Revision, g => g.Revision), ct) == 1 &&
                await origin.Set<MediaLibraryItemLink>().Where(m => m.ItemId == target.ItemId && m.LibraryId == target.LibraryId &&
                    m.Status == "included" && m.Revision == scope.MembershipRevision)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.Revision, m => m.Revision), ct) == 1 &&
                await origin.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == target.LibraryId && p.Revision == scope.PolicyRevision)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, p => p.Revision), ct) == 1 &&
                await origin.Set<LibraryProfile>().Where(p => p.LibraryId == target.LibraryId && p.Revision == scope.ProfileRevision && !p.Offline)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, p => p.Revision), ct) == 1;
        }

        private static bool AfterMatches(Snapshot expected, ChainStamp chain, Snapshot? actual) =>
            actual != null && actual == (expected with { Chain = chain });

        private async Task<Committed?> CommitKnown(Plan plan, StandaloneProviderTextReaderGrantCommand command, CancellationToken ct)
        {
            if (origin.ChangeTracker.HasChanges() || origin.Database.CurrentTransaction != null) return null;
            var target = command.Target;
            using var permit = maintenance.TryEnterBackgroundOperation();
            using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(origin);
            using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(origin, target.LibraryId);
            if (lease == null) return null;
            try
            {
                await using var tx = await origin.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var first = await Capture(origin, target, command.Action, ct);
                if (first?.State != plan.Before || !Eligible(plan.Before, command.Action, command.ExpectedSequence) ||
                    !await Fence(plan.Before, target, command.Action, ct)) return null;
                var second = await Capture(origin, target, command.Action, ct);
                if (second?.State != plan.Before || !await IdsAvailable(origin, source, [plan.Review.Nonce, command.RequestId], true, ct) ||
                    !Alive(plan)) return null;
                var chain = second.Value.Chain;
                var epoch = chain.Stamp.Epoch;
                var now = clock.GetUtcNow().ToUniversalTime();
                now = now.AddTicks(-(now.UtcTicks % 10));
                if (epoch == null)
                {
                    // No automatic seed: first explicit grant only, in this
                    // same transaction as the new event. Unique singleton
                    // prevents simultaneous first issuance.
                    if (command.Action != "allow" || chain.Rows.Count != 0 ||
                        await origin.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(ct)) return null;
                    var row = new StandaloneProviderTextReaderEpoch { Epoch = Guid.NewGuid(), UpdatedAt = now };
                    if (!StandaloneProviderTextReaderEvidenceRules.ValidEpoch(row) ||
                        !await IdsAvailable(origin, source, [row.Epoch], true, ct)) return null;
                    origin.Add(row);
                    epoch = new(row.Epoch, row.Revision, row.UpdatedAt);
                }
                if (epoch.Id == command.RequestId || epoch.Id == plan.Review.Nonce ||
                    now < epoch.UpdatedAt || chain.Stamp.LastRecordedAt is { } priorTime && now < priorTime) return null;
                var scope = plan.Before.Data.Scope;
                var previous = chain.Rows.LastOrDefault();
                var value = new StandaloneProviderTextReaderGrantEvent { ReaderId = target.ReaderId, LibraryId = target.LibraryId,
                    ItemId = target.ItemId, Sequence = (previous?.Sequence ?? 0) + 1, PriorSequence = previous?.Sequence,
                    PreviousDigest = previous?.EventDigest, RequestId = command.RequestId, Action = command.Action,
                    ActorId = writerRuntime.AdminUserId, Epoch = epoch.Id, EpochRevision = epoch.Revision,
                    ScopeJson = command.Action == "revoke" ? previous!.ScopeJson : JsonSerializer.Serialize(scope),
                    ScopeDigest = command.Action == "revoke" ? previous!.ScopeDigest : StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(scope),
                    RecordedAt = now };
                value.EventDigest = StandaloneProviderTextReaderEvidenceRules.EventFingerprint(value);
                var expectedRows = chain.Rows.Append(value).ToArray();
                if (!StandaloneProviderTextReaderEvidenceRules.ValidChain(expectedRows)) return null;
                var expected = Stamp(epoch, expectedRows);
                origin.Add(value);
                await origin.SaveChangesAsync(ct);
                // Verify actual event and entire chain/authority twice inside
                // the same transaction before a known commit.
                var after = await Capture(origin, target, command.Action, ct);
                var again = await Capture(origin, target, command.Action, ct);
                if (!AfterMatches(plan.Before, expected, after?.State) || !AfterMatches(plan.Before, expected, again?.State) ||
                    !Alive(plan)) return null;
                await tx.CommitAsync(ct);
                return new(plan.Before, expected, value);
            }
            catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException or OperationCanceledException)
            {
                // Unknown/cancelled commit may be durable. No success or
                // automatic application, recovery, retry or replay.
                return null;
            }
            finally { origin.ChangeTracker.Clear(); }
        }

        private async Task<bool> Readback(Plan plan, StandaloneProviderTextReaderGrantCommand command, Committed committed, CancellationToken ct)
        {
            if (!Enabled() || !ReferenceEquals(plan.IssuedBy, origin) || !Alive(plan) || origin.Database.CurrentTransaction != null) return false;
            await using var scope = request.RequestServices.CreateAsyncScope();
            var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            if (!StandaloneProviderContinuationIntentJournal.SameStore(sibling, origin) || sibling.Database.CurrentTransaction != null) return false;
            using var permit = maintenance.TryEnterBackgroundOperation();
            using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(sibling);
            using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(sibling, command.Target.LibraryId);
            if (lease == null) return false;
            var target = command.Target;
            var first = await Capture(sibling, target, command.Action, ct);
            var again = await Capture(sibling, target, command.Action, ct);
            var actualEvent = await Rows(sibling, target).SingleOrDefaultAsync(r => r.RequestId == command.RequestId, ct);
            return AfterMatches(committed.Before, committed.After, first?.State) &&
                AfterMatches(committed.Before, committed.After, again?.State) &&
                actualEvent != null && JsonSerializer.Serialize(actualEvent) == JsonSerializer.Serialize(committed.Event) &&
                Alive(plan);
        }

        internal async Task<StandaloneProviderTextReaderGrantResult?> ConfirmAsync(StandaloneProviderTextReaderGrantCommand command,
            CancellationToken ct = default)
        {
            if (command.Nonce == Guid.Empty || plans.Get<Plan>(command.Nonce) is not { } plan || !plan.Consume()) return null;
            plans.Remove(command.Nonce); // even cancellation/invalid attempts consume a private nonce
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!Enabled() || !ReferenceEquals(plan.IssuedBy, origin) || !Alive(plan) ||
                    plan.Review.Target != command.Target || plan.Review.Action != command.Action ||
                    plan.Review.ExpectedSequence != command.ExpectedSequence || command.RequestId == Guid.Empty ||
                    command.RequestId == command.Nonce) return null;
                var committed = await CommitKnown(plan, command, ct);
                if (committed == null || !await Readback(plan, command, committed, ct)) return null;
                ct.ThrowIfCancellationRequested();
                return Alive(plan) ? new(command.Target, command.Action, committed.Event.Sequence,
                    committed.Event.RequestId, committed.Event.EventDigest) : null;
            }
            catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException or OperationCanceledException)
            { return null; }
        }

        public void Dispose() => plans.Dispose();
    }
}
