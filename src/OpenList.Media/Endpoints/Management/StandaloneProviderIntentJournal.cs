using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Unregistered isolated runtime. Separate from all actual provider routes and
// runtime configuration. There is no production implementation binding.
internal sealed record StandaloneProviderIntentRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderIntentBinding(Guid OperationId, Guid RequestId, StandaloneProviderTextRequest Request,
    StandaloneProviderAuthorityStamp Authority, string CandidateDigest, IReadOnlyList<string> OrderedFields);
internal sealed record StandaloneProviderDurableProposal(Guid OperationId, Guid RequestId, StandaloneProviderFieldProposal Proposal);
internal sealed class StandaloneProviderIntentJournal(StandaloneProviderIntentRuntime intent,
    StandaloneProviderTextRuntime text, HttpContext http, OpenListDbContext db, MountService mount,
    IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    public Task<bool> BeginAsync(StandaloneProviderIntentBinding binding, CancellationToken ct)
        => StandaloneWorkEndpoints.RecordStandaloneProviderIntentAsync(intent, text, http, db, mount, gate, isolatedHost, clock, binding, ct);
}

internal static partial class StandaloneWorkEndpoints
{
    // Only internal isolated callers can request a durable intent. A captured
    // stamp is comparison evidence, never authorization; all current authority
    // is independently re-read under the existing short leases and transaction.
    internal static async Task<bool> RecordStandaloneProviderIntentAsync(StandaloneProviderIntentRuntime intent,
        StandaloneProviderTextRuntime text, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock,
        StandaloneProviderIntentBinding binding, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = binding.Request;
        var expected = binding.Authority;
        if (!intent.IsolatedEnabled || intent.AdminUserId <= 0 || !text.IsolatedEnabled ||
            text.AdminUserId != intent.AdminUserId || binding.OperationId == Guid.Empty || binding.RequestId == Guid.Empty ||
            request.LibraryId <= 0 || request.ItemId <= 0 || request.ItemRevision <= 0 || request.PolicyRevision <= 0 ||
            expected.ActorId != intent.AdminUserId || expected.Current.Work.ItemId != request.ItemId ||
            expected.Current.Work.LibraryId != request.LibraryId || expected.Current.Work.Revision != request.ItemRevision ||
            expected.Policy.Revision != request.PolicyRevision || expected.Host.Source != request.Source ||
            expected.Current.Library.ProfileRevision is not > 0 ||
            binding.OrderedFields.Count is < 1 or > 3 || binding.OrderedFields.Distinct(StringComparer.Ordinal).Count() != binding.OrderedFields.Count ||
            binding.OrderedFields.Any(f => f is not ("original_title" or "year" or "overview")) ||
            !binding.OrderedFields.SequenceEqual(ManualFields.Where(binding.OrderedFields.Contains), StringComparer.Ordinal) ||
            !ProviderDigest(binding.CandidateDigest)) return false;

        // The prior owner-map is still the strict all-manual A1.1 ledger.
        // A previously cleared human-owned field is never allowed to be filled.
        var owners = ManualOwners(expected.Current.FieldOwnersJson);
        var work = expected.Current.Work;
        if (owners == null || binding.OrderedFields.Any(f => owners.ContainsKey(f) || (f switch
            {
                "original_title" => work.OriginalTitle != null,
                "year" => work.Year != null,
                "overview" => work.Overview != null,
                _ => true
            }))) return false;

        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (libraryLease == null) return false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await CaptureStandaloneProviderAuthorityHeldAsync(text, http, db, mount, gate, isolatedHost, request, ct) != expected) return false;
            // Exact current row fences also serialize against profile and
            // policy edits. No business field is changed by these no-op fences.
            if (!await FenceStandaloneProviderAuthorityAsync(db, request, expected, ct)) return false;
            if (await CaptureStandaloneProviderAuthorityHeldAsync(text, http, db, mount, gate, isolatedHost, request, ct) != expected ||
                await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == binding.RequestId, ct) ||
                await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.OperationId == binding.OperationId || e.RequestId == binding.RequestId, ct) ||
                await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.ItemId == request.ItemId && e.Phase == 1 &&
                    !db.Set<StandaloneProviderTextEvent>().Any(t => t.OperationId == e.OperationId && t.Phase == 2), ct)) return false;
            var row = new StandaloneProviderTextEvent
            {
                OperationId = binding.OperationId, RequestId = binding.RequestId, Phase = 1, ActorId = expected.ActorId,
                LibraryId = request.LibraryId, ItemId = request.ItemId, ExpectedItemRevision = request.ItemRevision,
                ExpectedHistoryRevision = expected.Current.HistoryRevision, SourceAlias = request.Source,
                ScopeDigest = ManualDigest(expected), CandidateDigest = binding.CandidateDigest,
                SelectionDigest = ManualDigest(binding.OrderedFields), RecordedAt = clock.GetUtcNow().ToUniversalTime()
            };
            if (!StandaloneProviderTextEventRules.Valid(row)) return false;
            db.Add(row);
            await db.SaveChangesAsync(ct);
            if (await CaptureStandaloneProviderAuthorityHeldAsync(text, http, db, mount, gate, isolatedHost, request, ct) != expected) return false;
            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            // Unknown result is not retried. A persisted pending event (if any)
            // remains quarantined; no actual provider or business apply follows.
            db.ChangeTracker.Clear();
            return false;
        }
        finally
        {
            // This unregistered isolated journal owns its scoped test context.
            // Never leave a rolled back intent tracked as a later implicit write.
            db.ChangeTracker.Clear();
        }
    }

    private static async Task<bool> FenceStandaloneProviderAuthorityAsync(OpenListDbContext db,
        StandaloneProviderTextRequest request, StandaloneProviderAuthorityStamp expected, CancellationToken ct)
    {
        if (await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == request.ItemId && o.PrimaryLibraryId == request.LibraryId &&
                    o.Revision == expected.Current.OwnerRevision && !o.Archived).ExecuteUpdateAsync(s => s.SetProperty(o => o.Revision, o => o.Revision), ct) != 1 ||
                await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == request.ItemId && m.LibraryId == request.LibraryId &&
                    m.Revision == expected.Current.MembershipRevision && m.Status == "included").ExecuteUpdateAsync(s => s.SetProperty(m => m.Revision, m => m.Revision), ct) != 1 ||
                await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == request.LibraryId && p.Revision == request.PolicyRevision)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision), ct) != 1 ||
                await db.Set<LibraryProfile>().Where(p => p.LibraryId == request.LibraryId && !p.Offline &&
                    p.Revision == expected.Current.Library.ProfileRevision).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision), ct) != 1 ||
                await db.MediaLibraries.Where(l => l.Id == request.LibraryId && l.Private && l.CreatedBy == expected.ActorId &&
                    l.RootIdentity == expected.Current.Library.RootIdentity && l.RootVersion == expected.Current.Library.RootVersion &&
                    l.UpdatedAt == expected.Current.Library.UpdatedAt).ExecuteUpdateAsync(s => s.SetProperty(l => l.RootVersion, l => l.RootVersion), ct) != 1 ||
                await VisibleAdminWorks(db, request.LibraryId).Where(i => i.Id == request.ItemId && i.Revision == request.ItemRevision)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Revision, i => i.Revision), ct) != 1) return false;
        return true;
    }

}