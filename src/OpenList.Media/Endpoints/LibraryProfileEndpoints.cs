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

internal static class LibraryProfileEndpoints
{
    internal sealed record ProfileInput(int Revision, bool Offline, LibraryField[] Fields, long? ItemId = null);
    internal sealed record ManualField(string Key, string Value, bool Locked);

    internal static void MapLibraryProfiles(this RouteGroupBuilder g)
    {
        g.MapGet("/libraries/{id:long}/filters", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries,
            OpenListDbContext db, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if ((await libraries.GetAsync(id, user, ct)).Code != 200) return Results.NotFound();
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
            var fields = profile is null ? Array.Empty<LibraryField>() : LibraryExtraction.Fields(profile);
            return Results.Ok(Resp<object>.Ok(fields.Where(f => f.Filterable && (user.Id != 0 || f.Guest))
                .Select(f => new { f.Key, f.Label })));
        }).AllowAnonymous();

        g.MapGet("/libraries/{id:long}/profile", async (long id, OpenListDbContext db, CancellationToken ct) =>
        {
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
            return Resp<ProfileInput>.Ok(profile is null ? new(0, true, []) :
                new(profile.Revision, profile.Offline, LibraryExtraction.Fields(profile)));
        });

        g.MapGet("/libraries/{id:long}/extract/runs", async (long id, OpenListDbContext db, CancellationToken ct) =>
            Resp<List<LibraryExtractionRun>>.Ok(await db.Set<LibraryExtractionRun>().Where(r => r.LibraryId == id)
                .OrderByDescending(r => r.Id).Take(10).ToListAsync(ct)));
        g.MapPost("/libraries/{id:long}/extract/run", async (long id, OpenListDbContext db, CancellationToken ct) =>
        {
            var p = await db.Set<LibraryProfile>().FirstOrDefaultAsync(v => v.LibraryId == id, ct);
            if (p is null) return Results.Ok(Resp.Fail("Save a profile first", 400));
            if (await db.Set<LibraryExtractionRun>().AnyAsync(r => r.LibraryId == id && (r.State == "running" || r.State == "paused"), ct))
                return Results.Ok(Resp.Fail("Extraction already active", 409));
            var run = new LibraryExtractionRun { LibraryId = id, Revision = p.Revision,
                LastId = await db.MediaItems.Where(i => i.LibraryId == id).MaxAsync(i => (long?)i.Id, ct) ?? 0 };
            db.Add(run);
            await db.SaveChangesAsync(ct);
            return Results.Ok(Resp<LibraryExtractionRun>.Ok(run));
        });
        g.MapPost("/extract/runs/{id:long}/{action}", Control);
        g.MapPost("/libraries/{id:long}/profile", Save);
        g.MapPost("/libraries/{id:long}/extract/preview", Preview);
        g.MapPost("/items/{id:long}/fields", Edit);
        g.MapPost("/libraries/{id:long}/fields/import", Import);

        g.MapGet("/items/{id:long}/fields", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries,
            OpenListDbContext db, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            var item = await libraries.GetItemAsync(id, user, ct);
            if (item.Code != 200 || item.Data is null) return Results.NotFound();
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == item.Data.LibraryId, ct);
            if (profile is null) return Results.Ok(Resp<object>.Ok(Array.Empty<object>()));
            var values = await db.Set<LibraryFieldValue>().AsNoTracking().Where(v => v.ItemId == id)
                .ToDictionaryAsync(v => v.Key, ct);
            var result = LibraryExtraction.Fields(profile)
                .Where(f => user.Id != 0 || f.Guest && f.Visible)
                .Select(f => new { f.Key, f.Label, f.Type, f.Visible, f.Filterable,
                    Value = values.GetValueOrDefault(f.Key)?.Value,
                    Locked = values.GetValueOrDefault(f.Key)?.Locked ?? false });
            return Results.Ok(Resp<object>.Ok(result));
        }).AllowAnonymous();
    }

    private static async Task<Resp> Control(long id, string action, OpenListDbContext db, CancellationToken ct)
    {
        var run = await db.Set<LibraryExtractionRun>().FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return Resp.Fail("run not found", 404);
        var target = (action, run.State) switch
        {
            ("pause", "running") => "paused",
            ("resume", "paused") => "running",
            ("cancel", "paused" or "running") => "cancelled",
            ("rollback", "completed" or "cancelled") => "rolled-back",
            _ => null
        };
        if (target is null) return Resp.Fail("invalid transition", 409);
        if (action == "rollback")
        {
            var changes = await db.Set<LibraryFieldChange>().Where(c => c.RunId == id).ToListAsync(ct);
            foreach (var change in changes)
            {
                var row = await db.Set<LibraryFieldValue>().FindAsync([change.ItemId, change.Key], ct);
                if (row is null || row.Locked || JsonSerializer.Serialize(row) != change.After) continue;
                if (change.Before is null) db.Remove(row);
                else db.Entry(row).CurrentValues.SetValues(JsonSerializer.Deserialize<LibraryFieldValue>(change.Before)!);
            }
        }
        run.State = target;
        run.Version++;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Resp.Fail("Run changed, refresh and retry", 409); }
        return Resp.Ok();
    }

    private static async Task<IResult> Save(long id, ProfileInput input, OpenListDbContext db, CancellationToken ct)
    {
        if (LibraryExtraction.Validate(input.Fields) is { } error) return Results.Ok(Resp.Fail(error, 400));
        if (!await db.MediaLibraries.AnyAsync(l => l.Id == id, ct)) return Results.Ok(Resp.Fail("library not found", 404));
        var profile = await db.Set<LibraryProfile>().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
        if ((profile?.Revision ?? 0) != input.Revision) return Results.Ok(Resp.Fail("Profile changed. Reload first.", 409));
        if (profile is null)
        {
            profile = new() { LibraryId = id };
            db.Add(profile);
        }
        if (await db.Set<LibraryExtractionRun>().AnyAsync(r => r.LibraryId == id && (r.State == "running" || r.State == "paused"), ct))
            return Results.Ok(Resp.Fail("Cancel extraction first", 409));
        profile.Revision++;
        profile.Offline = input.Offline;
        profile.RulesJson = JsonSerializer.Serialize(input.Fields, LibraryExtraction.Json);
        var fields = input.Fields.ToDictionary(f => f.Key);
        var values = await db.Set<LibraryFieldValue>()
            .Where(v => db.MediaItems.Any(i => i.LibraryId == id && v.ItemId == i.Id)).ToListAsync(ct);
        foreach (var row in values)
        {
            if (fields.TryGetValue(row.Key, out var field)) LibraryExtraction.Configure(row, field, profile.Revision);
            else row.Guest = row.Searchable = row.Filterable = row.Visible = false;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Results.Ok(Resp.Fail("Profile changed. Reload first.", 409)); }
        return Results.Ok(Resp<int>.Ok(profile.Revision));
    }

    private static async Task<IResult> Preview(long id, ProfileInput input, OpenListDbContext db, IFileSystemService fs, OpenList.Infrastructure.Transcode.VideoTranscodeService video, CancellationToken ct)
    {
        if (LibraryExtraction.Validate(input.Fields) is { } error) return Results.Ok(Resp.Fail(error, 400));
        var sample = await (from file in db.MediaFiles
                            join item in db.MediaItems on file.ItemId equals item.Id
                            where item.LibraryId == id && (input.ItemId == null || item.Id == input.ItemId)
                            orderby item.Id, file.Path
                            select new { item, file }).FirstOrDefaultAsync(ct);
        if (sample is null) return Results.Ok(Resp.Fail("No matching media. Scan the library first.", 404));
        var fields = await LibraryExtraction.ExtractAsync(db, fs, sample.item, sample.file, input.Fields, input.Revision, false, input.Offline, ct, video);
        return Results.Ok(Resp<object>.Ok(new { sample.file.Path, fields }));
    }

    private static async Task<Resp> Import(long id, Dictionary<string, string>[] rows, OpenListDbContext db, CancellationToken ct)
    {
        if (rows.Length is < 1 or > 1000) return Resp.Fail("Expected 1–1000 rows", 400);
        var profile = await db.Set<LibraryProfile>().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
        if (profile is null) return Resp.Fail("profile not found", 404);
        var fields = LibraryExtraction.Fields(profile).ToDictionary(f => f.Key);
        var seen = new HashSet<long>();
        foreach (var row in rows)
        {
            if (row is null || !long.TryParse(row.GetValueOrDefault("item_id"), out var itemId) || !seen.Add(itemId) ||
                !await db.MediaItems.AnyAsync(i => i.Id == itemId && i.LibraryId == id, ct))
                return Resp.Fail("Invalid or duplicate item_id", 400);
            var existing = await db.Set<LibraryFieldValue>().Where(v => v.ItemId == itemId).ToDictionaryAsync(v => v.Key, ct);
            foreach (var (key, value) in row)
            {
                if (key == "item_id" || string.IsNullOrWhiteSpace(value)) continue;
                if (!fields.TryGetValue(key, out var field)) return Resp.Fail("Unknown field " + key, 400);
                if (!existing.TryGetValue(key, out var entry))
                {
                    entry = new LibraryFieldValue { ItemId = itemId, Key = key };
                    db.Add(entry);
                }
                if (entry.Locked) continue;
                try { entry.Value = LibraryExtraction.Normalize(value, field.Type); }
                catch (FormatException) { return Resp.Fail($"Invalid {itemId} / {key}", 400); }
                entry.Source = "import";
                entry.Locked = true;
                LibraryExtraction.Configure(entry, field, profile.Revision);
            }
        }
        await db.SaveChangesAsync(ct);
        return Resp.Ok();
    }

    private static async Task<Resp> Edit(long id, ManualField input, OpenListDbContext db, CancellationToken ct)
    {
        var profile = await db.Set<LibraryProfile>().FirstOrDefaultAsync(p =>
            db.MediaItems.Any(i => i.Id == id && i.LibraryId == p.LibraryId), ct);
        var field = profile is null ? null : LibraryExtraction.Fields(profile).FirstOrDefault(f => f.Key == input.Key);
        if (profile is null || field is null) return Resp.Fail("field not found", 404);
        if (input.Value is null) return Resp.Fail("missing value", 400);
        var row = await db.Set<LibraryFieldValue>().FirstOrDefaultAsync(v => v.ItemId == id && v.Key == input.Key, ct);
        if (row is null)
        {
            row = new() { Key = input.Key, ItemId = id };
            db.Add(row);
        }
        try { row.Value = input.Value.Length == 0 ? "" : LibraryExtraction.Normalize(input.Value, field.Type); }
        catch (FormatException) { return Resp.Fail("Invalid " + field.Type, 400); }
        row.Locked = input.Locked;
        row.Source = "manual";
        LibraryExtraction.Configure(row, field, profile.Revision);
        await db.SaveChangesAsync(ct);
        return Resp.Ok();
    }
}
