using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    // User-facing read-only directory, with no management operation or grant mutation.
    // The existing stream and list handlers keep precisely the same owner/generation gates.
    internal static void MapLibraryPilotBrowsing(this RouteGroupBuilder g)
    {
        var browse = g.MapGroup("/libraries/{id:long}/additional-sources").RequireAuthorization();
        browse.MapGet("", BrowsePilotSourcesAsync);
        browse.MapGet("/{draftId:long}/files", ListPilotFilesAsync);
        browse.MapMethods("/{draftId:long}/{generation}/files/{ordinal:int}/stream", ["GET", "HEAD"], StreamPilotFileAsync);
    }

    private static async Task<Resp<object>> BrowsePilotSourcesAsync(long id, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id && l.Private, ct))
            return Resp<object>.Ok(Array.Empty<object>());
        var grants = await db.MediaRootPilots.AsNoTracking().Where(p => p.LibraryId == id &&
            p.OwnerId == owner && p.Enabled && (p.CanonicalGeneration == null || p.CanonicalGeneration != p.Generation)).OrderBy(p => p.DraftId).Take(33).ToArrayAsync(ct);
        if (grants.Length > 32) return Resp<object>.Fail("additional source state needs review", 409);
        var result = new List<object>();
        foreach (var grant in grants)
        {
            ct.ThrowIfCancellationRequested();
            var valid = await ResolvePilot(id, grant.DraftId, grant.Generation, owner, db, mount, ct);
            if (valid == null) continue;
            result.Add(new
            {
                draftId = grant.DraftId, generation = grant.Generation, path = valid.Value.Context.Draft.Path,
                fileCount = grant.FileCount, bytes = grant.Bytes, indexedAt = grant.IndexedAt,
                canonical = false, readOnly = true
            });
        }
        return Resp<object>.Ok(result.ToArray());
    }
}
