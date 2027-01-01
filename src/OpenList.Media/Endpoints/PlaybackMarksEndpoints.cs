using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

/// <summary>Personal playback marks retain the existing authenticated wire contract.</summary>
internal static class PlaybackMarksEndpoints
{
    internal sealed record MarksInput(double[] Marks, double Intro, double Outro, int Version);

    internal static void MapPlaybackMarks(this RouteGroupBuilder g)
    {
        g.MapGet("/files/{id:long}/bookmarks", async (long id, ClaimsPrincipal principal, OpenListDbContext db,
            IMediaLibraryService libraries,HttpContext http,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            using var lease=MediaRootOwnershipLease.TryRead(db);
            if(lease==null||!await CanReadAsync(db,libraries,principal.ToUser(),id,ct))
                return Resp<MarksInput>.Fail("File missing",404);
            var row = await db.Set<PlaybackMarks>().AsNoTracking().SingleOrDefaultAsync(m=>m.UserId==principal.ToUser().Id&&m.FileId==id,ct);
            if(!await CanReadAsync(db,libraries,principal.ToUser(),id,ct))return Resp<MarksInput>.Fail("File missing",404);
            return Resp<MarksInput>.Ok(row is null ? new([], 0, 0, 0) :
                new(JsonSerializer.Deserialize<double[]>(row.Marks) ?? [], row.Intro, row.Outro, row.Version));
        });
        g.MapPost("/files/{id:long}/bookmarks", async (long id, MarksInput input, ClaimsPrincipal principal, OpenListDbContext db,
            IMediaLibraryService libraries,IOperationMaintenanceGate maintenance,HttpContext http,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            if (input.Marks is null || input.Marks.Length > 500 || input.Marks.Append(input.Intro).Append(input.Outro)
                .Any(n => !double.IsFinite(n) || n < 0 || n > 604800)) return Resp<int>.Fail("Invalid time", 400);
            var user=principal.ToUser();
            using var permit=maintenance.TryEnterBackgroundOperation();
            using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
            if(lease==null)return Resp<int>.Fail("File missing",404);
            try
            {
                await using var tx=db.Database.CurrentTransaction==null?await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct):null;
                if(!await CanReadAsync(db,libraries,user,id,ct))return Resp<int>.Fail("File missing",404);
                var row = await db.Set<PlaybackMarks>().FindAsync([user.Id, id], ct);
                if (row is null) db.Add(row = new PlaybackMarks { UserId = user.Id, FileId = id });
                if (row.Version != input.Version) return Resp<int>.Fail("Bookmarks changed", 409);
                row.Marks = JsonSerializer.Serialize(input.Marks.Distinct());
                row.Intro = input.Intro;
                row.Outro = input.Outro;
                row.Version++;
                if(!await CanReadAsync(db,libraries,user,id,ct)){db.ChangeTracker.Clear();return Resp<int>.Fail("File missing",404);}
                await db.SaveChangesAsync(ct);if(tx!=null)await tx.CommitAsync(ct);
                return Resp<int>.Ok(row.Version);
            }
            catch (Exception e) when(e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException)
            {db.ChangeTracker.Clear();return Resp<int>.Fail("Bookmarks changed",409);}
        });
    }
    private static async Task<bool> CanReadAsync(OpenListDbContext db,IMediaLibraryService libraries,User user,long fileId,CancellationToken ct)
    {
        if(user.Id<=0||libraries is not MediaLibraryService real)return false;
        var item=await db.MediaFiles.AsNoTracking().Where(f=>f.Id==fileId).Select(f=>(long?)f.ItemId).SingleOrDefaultAsync(ct);
        return item.HasValue&&(await real.PersonalFileIdsAsync(user,item.Value,[fileId],ct)).Contains(fileId);
    }
}
