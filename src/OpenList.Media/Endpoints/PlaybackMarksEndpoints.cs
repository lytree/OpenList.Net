using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

/// <summary>Personal playback marks retain the existing authenticated wire contract.</summary>
internal static class PlaybackMarksEndpoints
{
    internal sealed record MarksInput(double[] Marks, double Intro, double Outro, int Version);

    internal static void MapPlaybackMarks(this RouteGroupBuilder g)
    {
        g.MapGet("/files/{id:long}/bookmarks", async (long id, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if(db.FilterContentDisplay&&!await db.MediaFiles.AnyAsync(f=>f.Id==id&&db.MediaItems.Any(i=>i.Id==f.ItemId),ct))
                return Resp<MarksInput>.Fail("File missing",404);
            var row = await db.Set<PlaybackMarks>().FindAsync([principal.ToUser().Id, id], ct);
            return Resp<MarksInput>.Ok(row is null ? new([], 0, 0, 0) :
                new(JsonSerializer.Deserialize<double[]>(row.Marks) ?? [], row.Intro, row.Outro, row.Version));
        });
        g.MapPost("/files/{id:long}/bookmarks", async (long id, MarksInput input, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if (input.Marks is null || input.Marks.Length > 500 || input.Marks.Append(input.Intro).Append(input.Outro)
                .Any(n => !double.IsFinite(n) || n < 0 || n > 604800)) return Resp<int>.Fail("Invalid time", 400);
            var uid = principal.ToUser().Id;
            if (!await db.MediaFiles.AnyAsync(f => f.Id == id && (!db.FilterContentDisplay||db.MediaItems.Any(i=>i.Id==f.ItemId)), ct))
                return Resp<int>.Fail("File missing", 404);
            var row = await db.Set<PlaybackMarks>().FindAsync([uid, id], ct);
            if (row is null) db.Add(row = new PlaybackMarks { UserId = uid, FileId = id });
            if (row.Version != input.Version) return Resp<int>.Fail("Bookmarks changed", 409);
            row.Marks = JsonSerializer.Serialize(input.Marks.Distinct());
            row.Intro = input.Intro;
            row.Outro = input.Outro;
            row.Version++;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Resp<int>.Fail("Bookmarks changed", 409); }
            return Resp<int>.Ok(row.Version);
        });
    }
}
