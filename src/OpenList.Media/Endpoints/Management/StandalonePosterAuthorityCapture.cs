using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Providers;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.1a only: independent current administrator scope for the first verified
// text-provider chain. This stamp is comparison evidence, not a grant,
// transport approval or an object read ticket. No DI/route/host registration.
internal sealed record StandalonePosterRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandalonePosterRequest(long LibraryId, long ItemId, long ItemRevision,
    long PolicyRevision, string Source, string Kind);
internal sealed record StandalonePosterAuthorityStamp(long ActorId, ContentPlaybackAuthProof Auth,
    StandalonePosterRequest Request, StandaloneLibrarySnapshot Library, StandaloneWorkResult Work,
    long OwnerRevision, long MembershipRevision, long HistoryRevision, string PolicyDigest,
    string ProfileDigest, string RootConfigurationDigest, string RootRuntimeDigest,
    StandaloneProviderHostStamp Host, Guid RestoreGeneration, string ExternalId,
    Guid TextOperationId, Guid TextRequestId, string SnapshotDigest, string ChainDigest);

internal sealed class StandalonePosterAuthorityCapture(StandalonePosterRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost)
{
    internal Task<StandalonePosterAuthorityStamp?> CaptureAsync(StandalonePosterRequest request, CancellationToken ct = default)
        => StandaloneWorkEndpoints.CaptureStandalonePosterAuthorityAsync(runtime, http, db, mount, gate, isolatedHost, request, ct);
}

internal static partial class StandaloneWorkEndpoints
{
    private const int PosterReceiptInventoryLimit = 10_000;
    private const int PosterChainLimit = 130;

    private static bool PosterPolicy(PrimaryMetadataPolicy p, StandalonePosterRequest request)
    {
        if (p.LibraryId != request.LibraryId || p.Revision != request.PolicyRevision ||
            p.Mode is not ("manual" or "confirm_first" or "automatic") ||
            string.IsNullOrWhiteSpace(p.Language) || p.Language.Length > 32 ||
            !p.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || p.SourcesJson.Length > 4096) return false;
        try
        {
            var sources = JsonSerializer.Deserialize<string[]>(p.SourcesJson);
            return sources is { Length: > 0 and <= 16 } && sources.Distinct(StringComparer.Ordinal).Count() == sources.Length &&
                sources.All(s => OfficialScraperSdkAdapter.SupportedSources.Contains(s, StringComparer.Ordinal)) &&
                sources.Contains(request.Source, StringComparer.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    // Parse the bounded complete receipt inventory, not just a vulnerable
    // textual ItemId marker. In this first strict subset a malformed relevant
    // standalone receipt anywhere refuses capture, rather than hiding an extra
    // chain row behind alternate JSON escapes. Other graph actions are not
    // provider provenance; exact event request-id lookup is checked too.
    private static async Task<List<ResourceGraphReceipt>?> PosterReceiptsAsync(OpenListDbContext db, long id, CancellationToken ct)
    {
        var query = db.Set<ResourceGraphReceipt>().AsNoTracking();
        if (await query.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return null;
        var inventory = await query.Take(PosterReceiptInventoryLimit + 1).ToListAsync(ct);
        if (inventory.Count > PosterReceiptInventoryLimit) return null;
        var result = new List<ResourceGraphReceipt>();
        foreach (var row in inventory)
        {
            ct.ThrowIfCancellationRequested();
            if (row.ResultJson.Length > 8192) return null;
            try
            {
                using var doc = JsonDocument.Parse(row.ResultJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (root.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return null;
                if (!root.TryGetProperty("Binding", out var binding) || binding.ValueKind != JsonValueKind.Object) continue;
                if (binding.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return null;
                if (!binding.TryGetProperty("Action", out var action) || action.ValueKind != JsonValueKind.String) continue;
                var kind = action.GetString();
                if (kind != Operation && kind != ManualAction && kind?.StartsWith("standalone_provider", StringComparison.Ordinal) != true) continue;
                if (!root.TryGetProperty("Result", out var value) || value.ValueKind != JsonValueKind.Object ||
                    value.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1) ||
                    !value.TryGetProperty("ItemId", out var item) || item.ValueKind != JsonValueKind.Number ||
                    !item.TryGetInt64(out var itemId) || itemId <= 0) return null;
                if (itemId != id) continue;
                result.Add(row);
                if (result.Count > PosterChainLimit) return null;
            }
            catch (JsonException)
            {
                if (row.ResultJson.Contains(Operation, StringComparison.Ordinal) || row.ResultJson.Contains(ManualAction, StringComparison.Ordinal) ||
                    row.ResultJson.Contains("standalone_provider", StringComparison.Ordinal)) return null;
            }
        }
        return result;
    }

    internal static async Task<StandalonePosterAuthorityStamp?> CaptureStandalonePosterAuthorityAsync(
        StandalonePosterRuntime runtime, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || request.LibraryId <= 0 || request.ItemId <= 0 ||
            request.ItemRevision is < 2 or > 130 || request.PolicyRevision <= 0 || request.Kind != "poster" ||
            request.Source is not ("tmdb" or "code")) return null;
        var auth = await ManualAdminAsync(http, db);
        if (auth == null || auth.Value.Actor.Id != runtime.AdminUserId) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (libraryLease == null) return null;
        // Two complete short-lease reads, never old CaptureManual (which must
        // continue rejecting provider history) or an S2/text reader grant.
        var first = await CaptureStandalonePosterHeldAsync(runtime, http, db, mount, gate, isolatedHost, request, ct);
        if (first == null || first.Auth != auth.Value.Proof) return null;
        return await CaptureStandalonePosterHeldAsync(runtime, http, db, mount, gate, isolatedHost, request, ct) == first ? first : null;
    }

    private static async Task<StandalonePosterAuthorityStamp?> CaptureStandalonePosterHeldAsync(
        StandalonePosterRuntime runtime, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterRequest request, CancellationToken ct)
    {
        if (!TryRestoreGeneration(http, gate, out var generation)) return null;
        var auth = await ManualAdminAsync(http, db);
        if (!runtime.IsolatedEnabled || auth == null || auth.Value.Actor.Id != runtime.AdminUserId) return null;
        var actor = auth.Value.Actor.Id;
        var library = await LibraryAsync(db, actor, request.LibraryId, ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion)) return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == request.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(request.LibraryId, path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return null;
        var root = mount.CaptureScope(path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || !ProviderDigest(root.ConfigurationDigest) || !ProviderDigest(root.RuntimeDigest)) return null;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || profile.Revision != library.ProfileRevision ||
            policy == null || !PosterPolicy(policy, request)) return null;
        var item = await VisibleAdminWorks(db, request.LibraryId).SingleOrDefaultAsync(i => i.Id == request.ItemId &&
            i.Revision == request.ItemRevision && i.Status == MediaItemStatus.Ignored && !i.Folded, ct);
        if (item == null || !Compatible(library.Type, item.Type) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == item.Id, ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == item.Id, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == item.Id).Take(2).ToListAsync(ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != library.Id || owner.Revision <= 0 ||
            members.Count != 1 || members[0].LibraryId != library.Id || members[0].Status != "included" || members[0].Revision <= 0) return null;
        var member = members[0];
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == item.Id)
            .OrderBy(r => r.Revision).Take(PosterChainLimit + 1).ToListAsync(ct);
        var ledger = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == item.Id)
            .OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
        var receipts = await PosterReceiptsAsync(db, item.Id, ct);
        if (receipts == null || !StandaloneProviderHistoryValidation.VerifyFirstApplication(item, actor, history, receipts, ledger)) return null;
        var terminal = ledger[1];
        var last = history[^1];
        // The strict verifier above already proves exact typed serialization,
        // complete chain/pair/receipt and persisted current result. Restrict
        // this new scope to that exact provider identity and authority revision.
        if (terminal.SourceAlias != request.Source || last.PolicyRevision != policy.Revision || last.AuthorityRevision != owner.Revision) return null;
        var graph = receipts.Single(r => r.RequestId == terminal.RequestId);
        var snapshot = JsonSerializer.Deserialize<ProviderTextSnapshot>(last.MetadataJson);
        var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<ProviderTextReceipt>>(graph.ResultJson);
        if (snapshot == null || envelope is not { Result: not null } || envelope.Result.MembershipRevision != member.Revision ||
            snapshot.Source != request.Source || snapshot.OperationId != terminal.OperationId || snapshot.RequestId != terminal.RequestId ||
            await db.Set<ResourceGraphReceipt>().CountAsync(r => r.RequestId == terminal.RequestId, ct) != 1) return null;
        var host = isolatedHost();
        if (!StandaloneProviderTextPipeline.HostMatches(request.Source, item.Type, host) ||
            (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof ||
            !TryRestoreGeneration(http, gate, out var finalGeneration) || finalGeneration != generation) return null;
        return new(actor, auth.Value.Proof, request, library, Result(item), owner.Revision, member.Revision,
            last.Revision, ManualDigest(policy), ManualDigest(profile), root.ConfigurationDigest!, root.RuntimeDigest!, host!, generation,
            snapshot.ExternalId, terminal.OperationId, terminal.RequestId, terminal.SnapshotDigest!,
            ManualDigest(new { history, receipts = receipts.OrderBy(r => r.RequestId), ledger, owner, member }));
    }
}
