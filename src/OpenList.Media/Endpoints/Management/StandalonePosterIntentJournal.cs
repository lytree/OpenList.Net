using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.2b only: isolated pending intent before synthetic dispatch. No terminal,
// asset/object writer, read route, production provider or DI registration.
internal sealed record StandalonePosterIntentRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandalonePosterIntentBinding(Guid OperationId, Guid RequestId, StandalonePosterAuthorityStamp Authority,
    StandalonePosterDescriptor Descriptor, StandalonePosterApproval Approval, Guid PreviewNonce);
internal sealed class StandalonePosterIntentJournal(StandalonePosterIntentRuntime intent, StandalonePosterRuntime poster,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    internal bool EnabledFor(StandalonePosterRuntime runtime) => intent.IsolatedEnabled && poster.IsolatedEnabled &&
        intent.AdminUserId > 0 && intent.AdminUserId == poster.AdminUserId && poster == runtime;

    internal Task<StandalonePosterEvent?> BeginAsync(StandalonePosterPipeline.PreparedPosterIntent proof, CancellationToken ct)
        => EnabledFor(poster)
            ? StandaloneWorkEndpoints.RecordStandalonePosterIntentAsync(intent, poster, http, db, mount, gate, isolatedHost, clock, proof, ct)
            : Task.FromResult<StandalonePosterEvent?>(null);

    internal static bool SameStore(OpenListDbContext a, OpenListDbContext b)
    {
        // Configured provider/endpoint/database and nonsecret properties must
        // match; never log the configured string. Drivers may redact passwords
        // from a connection once opened. This is only a same-store fence.
        if (a.Database.ProviderName != b.Database.ProviderName ||
            a.Database.GetDbConnection().DataSource != b.Database.GetDbConnection().DataSource ||
            a.Database.GetDbConnection().Database != b.Database.GetDbConnection().Database) return false;
        var first = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = a.Database.GetConnectionString() ?? "" };
        var second = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = b.Database.GetConnectionString() ?? "" };
        foreach (var key in new[] { "Password", "Pwd" }) { first.Remove(key); second.Remove(key); }
        return first.Count > 0 && first.EquivalentTo(second);
    }

    internal async Task<bool> IsPendingAsync(StandalonePosterIntentBinding binding, StandalonePosterEvent committed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!EnabledFor(poster) || db.Database.CurrentTransaction != null) return false;
        // Independently scoped, untracked read after commit. Refuse a different
        // database rather than connecting to a target supplied by a preview.
        await using var scope = http.RequestServices.CreateAsyncScope();
        var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if (ReferenceEquals(sibling, db) || !SameStore(sibling, db)) return false;
        return await StandaloneWorkEndpoints.VerifyStandalonePosterPendingAsync(intent, poster, http, sibling, mount, gate,
            isolatedHost, binding, committed, ct);
    }
}

internal static partial class StandaloneWorkEndpoints
{
    private static StandalonePosterEvent PosterPendingRow(StandalonePosterIntentBinding b, DateTimeOffset recordedAt)
    {
        var s = b.Authority;
        var scopeDigest = ManualDigest(s);
        var descriptorDigest = ManualDigest(b.Descriptor);
        return new()
        {
            OperationId = b.OperationId, RequestId = b.RequestId, Phase = 1, ActorId = s.ActorId,
            LibraryId = s.Request.LibraryId, ItemId = s.Request.ItemId, TextRevision = s.Request.ItemRevision,
            TextHistoryRevision = s.HistoryRevision, OwnershipRevision = s.OwnerRevision, MembershipRevision = s.MembershipRevision,
            PolicyRevision = s.Request.PolicyRevision, Kind = "poster", SourceAlias = s.Request.Source, ExternalId = s.ExternalId,
            TextOperationId = s.TextOperationId, TextRequestId = s.TextRequestId, ChainDigest = s.ChainDigest, SnapshotDigest = s.SnapshotDigest,
            ScopeDigest = scopeDigest, HostDigest = ManualDigest(s.Host), DescriptorDigest = descriptorDigest,
            ApprovalDigest = ManualDigest(new { b.OperationId, b.RequestId, b.PreviewNonce, b.Approval, scopeDigest, descriptorDigest }),
            RecordedAt = recordedAt
        };
    }

    private static bool ValidPosterIntentBinding(StandalonePosterIntentRuntime intent, StandalonePosterRuntime poster, StandalonePosterIntentBinding b)
    {
        var s = b.Authority;
        var query = new StandalonePosterDescriptorQuery("poster", s.Request.Source, s.ExternalId, s.Host, s.ChainDigest, s.SnapshotDigest);
        return intent.IsolatedEnabled && poster.IsolatedEnabled && intent.AdminUserId > 0 && intent.AdminUserId == poster.AdminUserId &&
            s.ActorId == poster.AdminUserId && s.Request.Kind == "poster" && s.RestoreGeneration != Guid.Empty &&
            b.OperationId != Guid.Empty && b.RequestId != Guid.Empty && b.OperationId != b.RequestId && b.PreviewNonce != Guid.Empty &&
            b.Descriptor.Id != Guid.Empty && b.Descriptor.Query == query && ProviderDigest(b.Descriptor.DetailDigest) &&
            b.Approval is { Approved: true, Kind: "poster" } && b.Approval.DescriptorId == b.Descriptor.Id && b.Approval.PreviewNonce == b.PreviewNonce &&
            StandalonePosterEvidenceRules.Valid(PosterPendingRow(b, DateTimeOffset.UnixEpoch));
    }

    private static Task<bool> PosterCrossActionCollisionAsync(OpenListDbContext db, StandalonePosterIntentBinding b, CancellationToken ct)
        => PosterCrossActionCollisionCoreAsync(db, b.OperationId, b.RequestId, ct);

    private static async Task<bool> PosterCrossActionCollisionCoreAsync(OpenListDbContext db, Guid operation, Guid request, CancellationToken ct)
        => await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == operation || r.RequestId == request, ct) ||
           await db.Set<StandaloneProviderTextEvent>().AnyAsync(r => r.OperationId == operation || r.OperationId == request ||
               r.RequestId == operation || r.RequestId == request, ct);

    private static async Task<bool> PosterPendingMatchesAsync(OpenListDbContext db, StandalonePosterIntentBinding b, StandalonePosterEvent expected, CancellationToken ct)
    {
        var s = b.Authority;
        var rows = await db.Set<StandalonePosterEvent>().AsNoTracking().Where(e => e.OperationId == b.OperationId ||
            e.RequestId == b.RequestId || e.OperationId == b.RequestId || e.RequestId == b.OperationId ||
            e.ItemId == s.Request.ItemId && e.TextRevision == s.Request.ItemRevision && e.Kind == "poster").Take(3).ToListAsync(ct);
        return rows.Count == 1 && rows[0].Phase == 1 && rows[0].Status == "pending" &&
            StandalonePosterEvidenceRules.Valid(rows[0]) && rows[0].RecordedAt.EqualsExact(expected.RecordedAt) &&
            ManualDigest(rows[0]) == ManualDigest(expected) && ManualDigest(expected) == ManualDigest(PosterPendingRow(b, expected.RecordedAt)) &&
            !await PosterCrossActionCollisionAsync(db, b, ct) &&
            !await db.Set<StandalonePosterObject>().AnyAsync(o => o.ItemId == s.Request.ItemId || o.OperationId == b.OperationId || o.RequestId == b.RequestId, ct);
    }

    internal static async Task<StandalonePosterEvent?> RecordStandalonePosterIntentAsync(StandalonePosterIntentRuntime intent,
        StandalonePosterRuntime poster, HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock, StandalonePosterPipeline.PreparedPosterIntent proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var b = proof.Binding; var s = b.Authority; var request = s.Request;
        if (!proof.TryConsumeForIntent(clock) || !ValidPosterIntentBinding(intent, poster, b)) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (lib == null) return null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!proof.Alive(clock) || await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != s ||
                !await FenceStandalonePosterAuthorityAsync(db, s, ct) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != s ||
                await PosterCrossActionCollisionAsync(db, b, ct) ||
                await db.Set<StandalonePosterEvent>().AnyAsync(e => e.OperationId == b.OperationId || e.RequestId == b.RequestId ||
                    e.OperationId == b.RequestId || e.RequestId == b.OperationId ||
                    e.ItemId == request.ItemId && e.TextRevision == request.ItemRevision && e.Kind == "poster", ct) ||
                await db.Set<StandalonePosterObject>().AnyAsync(o => o.ItemId == request.ItemId || o.OperationId == b.OperationId || o.RequestId == b.RequestId, ct) ||
                !proof.Alive(clock)) return null;
            var row = PosterPendingRow(b, ProviderRecordedAt(clock));
            if (!StandalonePosterEvidenceRules.Valid(row)) return null;
            db.Add(row); await db.SaveChangesAsync(ct);
            if (!await PosterPendingMatchesAsync(db, b, row, ct) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != s || !proof.Alive(clock)) return null;
            var persisted = await db.Set<StandalonePosterEvent>().AsNoTracking().SingleAsync(e => e.OperationId == b.OperationId && e.Phase == 1, ct);
            await tx.CommitAsync(ct);
            // An exception from commit is an unknown outcome, never permission
            // to retry or dispatch. A durable intent, if present, stays pending.
            return persisted;
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        { return null; }
        finally { db.ChangeTracker.Clear(); }
    }

    internal static async Task<bool> VerifyStandalonePosterPendingAsync(StandalonePosterIntentRuntime intent, StandalonePosterRuntime poster,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterIntentBinding b, StandalonePosterEvent expected, CancellationToken ct)
    {
        if (!ValidPosterIntentBinding(intent, poster, b)) return false;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, b.Authority.Request.LibraryId);
        if (lib == null) return false;
        return await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, b.Authority.Request, ct) == b.Authority &&
            await PosterPendingMatchesAsync(db, b, expected, ct) &&
            await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, b.Authority.Request, ct) == b.Authority;
    }

    // The same actual row fences as text intent, without constructing a text
    // stamp or accepting a mixed chain through the old manual authority.
    private static async Task<bool> FenceStandalonePosterAuthorityAsync(OpenListDbContext db, StandalonePosterAuthorityStamp expected, CancellationToken ct)
    {
        var r = expected.Request;
        return await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == r.ItemId && o.PrimaryLibraryId == r.LibraryId &&
                o.Revision == expected.OwnerRevision && !o.Archived).ExecuteUpdateAsync(x => x.SetProperty(o => o.Revision, o => o.Revision), ct) == 1 &&
            await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == r.ItemId && m.LibraryId == r.LibraryId && m.Status == "included" &&
                m.Revision == expected.MembershipRevision).ExecuteUpdateAsync(x => x.SetProperty(m => m.Revision, m => m.Revision), ct) == 1 &&
            await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == r.LibraryId && p.Revision == r.PolicyRevision)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.Revision, p => p.Revision), ct) == 1 &&
            await db.Set<LibraryProfile>().Where(p => p.LibraryId == r.LibraryId && !p.Offline && p.Revision == expected.Library.ProfileRevision)
                .ExecuteUpdateAsync(x => x.SetProperty(p => p.Revision, p => p.Revision), ct) == 1 &&
            await db.MediaLibraries.Where(l => l.Id == r.LibraryId && l.Private && l.CreatedBy == expected.ActorId &&
                l.RootIdentity == expected.Library.RootIdentity && l.RootVersion == expected.Library.RootVersion && l.UpdatedAt == expected.Library.UpdatedAt)
                .ExecuteUpdateAsync(x => x.SetProperty(l => l.RootVersion, l => l.RootVersion), ct) == 1 &&
            await VisibleAdminWorks(db, r.LibraryId).Where(i => i.Id == r.ItemId && i.Revision == r.ItemRevision)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.Revision, i => i.Revision), ct) == 1;
    }
}
