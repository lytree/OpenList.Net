using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.2c1: isolated atomic synthetic write only. No registered route, DI,
// live provider, object read permission or grant. Full restore guard is B1.2d.
internal sealed record StandalonePosterApplyRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandalonePosterAppliedSummary(Guid OperationId, Guid RequestId, long AssetRevision, string SourceSha256,
    string CanonicalSha256, int ByteLength, int Width, int Height, int Channels);

internal sealed class StandalonePosterAtomicApply(StandalonePosterApplyRuntime apply, StandalonePosterRuntime poster,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    internal bool EnabledFor(StandalonePosterRuntime runtime) => apply.IsolatedEnabled && poster.IsolatedEnabled &&
        apply.AdminUserId > 0 && apply.AdminUserId == poster.AdminUserId && poster == runtime;

    internal Task<bool> PreflightAsync(StandalonePosterAuthorityStamp stamp, CancellationToken ct)
        => EnabledFor(poster) ? StandaloneWorkEndpoints.PreflightStandalonePosterBudgetAsync(poster, http, db, mount, gate,
            isolatedHost, stamp, ct) : Task.FromResult(false);

    internal async Task<StandalonePosterAppliedSummary?> ApplyAsync(StandalonePosterPipeline.PreparedCanonical proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!EnabledFor(poster) || !proof.Alive(clock)) return null;
        var remaining = proof.Intent.Remaining(clock);
        if (remaining <= TimeSpan.Zero) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(remaining);
        var cancel = timeout.Token;
        try
        {
            var terminal = await StandaloneWorkEndpoints.ApplyStandalonePosterAtomicAsync(apply, poster, http, db, mount, gate,
                isolatedHost, clock, proof, cancel);
            if (terminal == null || !proof.Alive(clock) || db.Database.CurrentTransaction != null) return null;
            // No in-memory summary until successful commit is independently
            // read back as the same pair/object/current authority.
            await using var scope = http.RequestServices.CreateAsyncScope();
            var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            if (ReferenceEquals(sibling, db) || !StandalonePosterIntentJournal.SameStore(sibling, db)) return null;
            if (!await StandaloneWorkEndpoints.VerifyStandalonePosterAppliedAsync(poster, http, sibling, mount, gate,
                isolatedHost, proof.Intent.Binding, proof.Pending, terminal, cancel) || !proof.Alive(clock)) return null;
            return new(terminal.OperationId, terminal.RequestId, terminal.AssetRevision!.Value, terminal.SourceSha256!,
                terminal.CanonicalSha256!, terminal.ByteLength!.Value, terminal.Width!.Value, terminal.Height!.Value, terminal.Channels!.Value);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        { return null; }
    }
}

internal static partial class StandaloneWorkEndpoints
{
    internal static bool FitsStandalonePosterBudget(long global, long library, int addition)
        => global >= 0 && library >= 0 && library <= global && addition is >= 0 and <= StandalonePosterEvidenceRules.MaxObjectBytes &&
            global <= StandalonePosterEvidenceRules.MaxGlobalBytes - addition && library <= StandalonePosterEvidenceRules.MaxLibraryBytes - addition;

    // Crucially no materialized byte arrays here: length(BLOB)/octet_length
    // and SUM are relational SQL projections. Reject malformed size metadata,
    // hard-limit actual persisted bytes, not a caller's claimed length.
    internal static async Task<bool> StandalonePosterBudgetAsync(OpenListDbContext db, long libraryId, int addition, CancellationToken ct)
    {
        if (libraryId <= 0 || addition is < 0 or > StandalonePosterEvidenceRules.MaxObjectBytes) return false;
        var rows = db.Set<StandalonePosterObject>().AsNoTracking();
        if (await rows.AnyAsync(o => o.ByteLength < 57 || o.ByteLength > StandalonePosterEvidenceRules.MaxObjectBytes || o.Bytes.Length != o.ByteLength, ct)) return false;
        var global = await rows.SumAsync(o => (long?)o.Bytes.Length, ct) ?? 0;
        var library = await rows.Where(o => o.LibraryId == libraryId).SumAsync(o => (long?)o.Bytes.Length, ct) ?? 0;
        return FitsStandalonePosterBudget(global, library, addition);
    }

    internal static async Task<bool> PreflightStandalonePosterBudgetAsync(StandalonePosterRuntime poster, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterAuthorityStamp expected, CancellationToken ct)
    {
        if (!poster.IsolatedEnabled || poster.AdminUserId != expected.ActorId || expected.Request.Kind != "poster") return false;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, expected.Request.LibraryId);
        if (lib == null) return false;
        // Conservative worst-case admission before an intent or fetch. It is
        // not a reservation; the writer must repeat exact SQL totals inside
        // its serializable transaction before allocation and mutation.
        return await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, expected.Request, ct) == expected &&
            await StandalonePosterBudgetAsync(db, expected.Request.LibraryId, StandalonePosterEvidenceRules.MaxObjectBytes, ct) &&
            await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, expected.Request, ct) == expected;
    }

    private static StandalonePosterEvent PosterAppliedTerminal(StandalonePosterIntentBinding b, StandalonePosterPipeline.Candidate candidate, DateTimeOffset at)
    {
        var row = PosterPendingRow(b, at);
        row.Phase = 2; row.Status = "applied"; row.AssetRevision = 1;
        row.SourceSha256 = candidate.SourceSha256; row.CanonicalSha256 = candidate.CanonicalSha256;
        row.Width = candidate.Width; row.Height = candidate.Height; row.Channels = candidate.Channels; row.ByteLength = candidate.ByteLength;
        return row;
    }

    private static StandalonePosterObject PosterObject(StandalonePosterEvent e, byte[] bytes) => new()
    {
        OperationId = e.OperationId, RequestId = e.RequestId, Version = e.Version, ActorId = e.ActorId, LibraryId = e.LibraryId, ItemId = e.ItemId,
        TextRevision = e.TextRevision, TextHistoryRevision = e.TextHistoryRevision, OwnershipRevision = e.OwnershipRevision,
        MembershipRevision = e.MembershipRevision, PolicyRevision = e.PolicyRevision, Kind = e.Kind, SourceAlias = e.SourceAlias,
        ExternalId = e.ExternalId, TextOperationId = e.TextOperationId, TextRequestId = e.TextRequestId, ChainDigest = e.ChainDigest,
        SnapshotDigest = e.SnapshotDigest, ScopeDigest = e.ScopeDigest, HostDigest = e.HostDigest, DescriptorDigest = e.DescriptorDigest,
        ApprovalDigest = e.ApprovalDigest, Phase = 2, AssetRevision = e.AssetRevision!.Value, SourceSha256 = e.SourceSha256!,
        CanonicalSha256 = e.CanonicalSha256!, ByteLength = e.ByteLength!.Value, Width = e.Width!.Value, Height = e.Height!.Value,
        Channels = e.Channels!.Value, Bytes = bytes, RecordedAt = e.RecordedAt
    };

    private static async Task<bool> PosterAppliedPairMatchesAsync(OpenListDbContext db, StandalonePosterIntentBinding b,
        StandalonePosterEvent pending, StandalonePosterEvent terminal, byte[]? exactBytes, CancellationToken ct)
    {
        var r = b.Authority.Request;
        if (!await StandalonePosterBudgetAsync(db, r.LibraryId, 0, ct) || await PosterCrossActionCollisionAsync(db, b, ct)) return false;
        var rows = await db.Set<StandalonePosterEvent>().AsNoTracking().Where(e => e.OperationId == b.OperationId || e.RequestId == b.RequestId ||
            e.OperationId == b.RequestId || e.RequestId == b.OperationId || e.ItemId == r.ItemId && e.TextRevision == r.ItemRevision && e.Kind == "poster")
            .OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
        if (rows.Count != 2 || !StandalonePosterEvidenceRules.MatchingTerminal(rows[0], rows[1]) ||
            ManualDigest(rows[0]) != ManualDigest(pending) || ManualDigest(rows[1]) != ManualDigest(terminal) || rows[1].Status != "applied") return false;
        var objects = db.Set<StandalonePosterObject>().AsNoTracking().Where(o => o.ItemId == r.ItemId || o.OperationId == b.OperationId || o.RequestId == b.RequestId);
        // Check count and real budget before allocating even the exact BLOB.
        if (await objects.CountAsync(ct) != 1) return false;
        var value = await objects.SingleAsync(ct);
        return StandalonePosterEvidenceRules.MatchingObject(rows[1], value) &&
            (exactBytes == null || value.Bytes.AsSpan().SequenceEqual(exactBytes));
    }

    internal static async Task<StandalonePosterEvent?> ApplyStandalonePosterAtomicAsync(StandalonePosterApplyRuntime apply,
        StandalonePosterRuntime poster, HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock, StandalonePosterPipeline.PreparedCanonical proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var b = proof.Intent.Binding; var s = b.Authority; var r = s.Request;
        if (!apply.IsolatedEnabled || !poster.IsolatedEnabled || apply.AdminUserId <= 0 || apply.AdminUserId != poster.AdminUserId ||
            poster.AdminUserId != s.ActorId || !proof.TryConsumeForWrite(clock) || proof.Candidate.ByteLength is < 57 or > StandalonePosterEvidenceRules.MaxObjectBytes) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, r.LibraryId);
        if (lib == null) return null;
        try
        {
            // SQL budget predicate + insert in the same SERIALIZABLE tx.
            // PostgreSQL serialization failures/SQLite busy are unknown or
            // rejected outcomes, not permission to retry synthetic dispatch.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (!proof.Alive(clock) || await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, r, ct) != s ||
                !await FenceStandalonePosterAuthorityAsync(db, s, ct) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, r, ct) != s ||
                !await PosterPendingMatchesAsync(db, b, proof.Pending, ct) ||
                !await StandalonePosterBudgetAsync(db, r.LibraryId, proof.Candidate.ByteLength, ct) || !proof.Alive(clock)) return null;
            // Actual relational aggregate verified before this allocation.
            var bytes = proof.Candidate.CopyCanonicalBytes();
            var clean = StandalonePosterPngValidation.Verify(bytes, "image/png", clock, ct);
            if (clean == null || clean.Width != proof.Candidate.Width || clean.Height != proof.Candidate.Height || clean.Channels != proof.Candidate.Channels ||
                clean.SourceSha256 != proof.Candidate.CanonicalSha256 || clean.CanonicalSha256 != proof.Candidate.CanonicalSha256 ||
                !bytes.AsSpan().SequenceEqual(clean.CanonicalBytes) || Convert.ToHexString(SHA256.HashData(bytes)) != proof.Candidate.CanonicalSha256 || !proof.Alive(clock)) return null;
            // Source SHA is the private previously verified transport buffer
            // digest; raw bytes are intentionally not retained or restored.
            var terminal = PosterAppliedTerminal(b, proof.Candidate, ProviderRecordedAt(clock));
            var value = PosterObject(terminal, bytes);
            if (!StandalonePosterEvidenceRules.MatchingTerminal(proof.Pending, terminal) || !StandalonePosterEvidenceRules.MatchingObject(terminal, value)) return null;
            db.Add(terminal); db.Add(value); await db.SaveChangesAsync(ct);
            if (!await PosterAppliedPairMatchesAsync(db, b, proof.Pending, terminal, bytes, ct) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, r, ct) != s || !proof.Alive(clock)) return null;
            await tx.CommitAsync(ct);
            // Only terminal and object affected; no old text/current metadata,
            // source, resource, playback or reader grants were changed.
            return terminal;
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        { return null; }
        finally { db.ChangeTracker.Clear(); }
    }

    internal static async Task<bool> VerifyStandalonePosterAppliedAsync(StandalonePosterRuntime poster, HttpContext http, OpenListDbContext db,
        MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterIntentBinding b, StandalonePosterEvent pending, StandalonePosterEvent terminal, CancellationToken ct)
    {
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, b.Authority.Request.LibraryId);
        if (lib == null) return false;
        return await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, b.Authority.Request, ct) == b.Authority &&
            await PosterAppliedPairMatchesAsync(db, b, pending, terminal, null, ct) &&
            await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, b.Authority.Request, ct) == b.Authority;
    }
}
