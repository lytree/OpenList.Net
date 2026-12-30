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
    internal sealed record ProfileInput(int Revision, bool Offline, LibraryField[] Fields, long? ItemId = null, int? SampleCount = null, LibraryPreferences? Preferences = null);
    internal sealed record ManualField(string Key, string Value, bool Locked);

    internal static void MapLibraryProfiles(this RouteGroupBuilder g)
    {
        MapProfileManagement(g); // legacy administrator contracts retained
        MapProfileManagement(g.MapGroup("/manage/profile").WithTags("MediaProfile").RequireAuthorization("admin"));
        MapPublicProfileViews(g); // public preferences/filters/visible fields only
    }

    private static void MapProfileManagement(RouteGroupBuilder g)
    {
        g.MapGet("/libraries/{id:long}/sources", async (long id, OpenListDbContext db, CancellationToken ct) =>
        {
            var profile = await db.Set<LibraryProfile>().FindAsync([id], ct);
            var fields = profile is null ? Array.Empty<LibraryField>() : LibraryExtraction.Fields(profile);
            return Resp<object>.Ok(new { plugins = MediaSourceRunner.PluginIds,
                sources = fields.Select(f => new { f.Key, f.Source, f.Enabled, f.Fallbacks }) });
        });

        g.MapGet("/extract/runs/{id:long}/issues", async (long id, int? offset, OpenListDbContext db, CancellationToken ct) =>
            Resp<object>.Ok(await db.Set<ExtractionIssue>().Where(i => i.RunId == id).OrderBy(i => i.Id)
                .Skip(Math.Max(0, offset ?? 0)).Take(50).ToListAsync(ct)));
        g.MapPost("/extract/issues/{id:long}/{decision}", Review);


        g.MapGet("/libraries/{id:long}/profile", async (long id, OpenListDbContext db, CancellationToken ct) =>
        {
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
            return Resp<ProfileInput>.Ok(profile is null ? new(0, true, [], Preferences: new()) :
                new(profile.Revision, profile.Offline, LibraryExtraction.Fields(profile), Preferences: LibraryExtraction.Preferences(profile)));
        });

        g.MapGet("/libraries/{id:long}/rules", async (long id, OpenListDbContext db, CancellationToken ct) =>
        {
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
            return Resp<LibraryExtraction.Revision[]>.Ok(profile is null ? [] : LibraryExtraction.History(profile));
        });

        g.MapGet("/libraries/{id:long}/extract/runs", async (long id, OpenListDbContext db, CancellationToken ct) =>
            Resp<List<LibraryExtractionRun>>.Ok(await db.Set<LibraryExtractionRun>().Where(r => r.LibraryId == id)
                .OrderByDescending(r => r.Id).Take(10).ToListAsync(ct)));
        g.MapPost("/libraries/{id:long}/extract/run", async (long id, bool? incremental, OpenListDbContext db, CancellationToken ct) =>
        {
            var p = await db.Set<LibraryProfile>().FirstOrDefaultAsync(v => v.LibraryId == id, ct);
            if (p is null) return Results.Ok(Resp.Fail("Save a profile first", 400));
            if (await db.Set<LibraryExtractionRun>().AnyAsync(r => r.LibraryId == id && (r.State == "running" || r.State == "paused"), ct))
                return Results.Ok(Resp.Fail("Extraction already active", 409));
            var run = new LibraryExtractionRun { Incremental = incremental == true, LibraryId = id, Revision = p.Revision,
                LastId = await db.MediaItems.Where(i => i.LibraryId == id).MaxAsync(i => (long?)i.Id, ct) ?? 0 };
            db.Add(run);
            await db.SaveChangesAsync(ct);
            return Results.Ok(Resp<LibraryExtractionRun>.Ok(run));
        });
        g.MapGet("/extract/runs/{id:long}/changes", async (long id, int? offset, OpenListDbContext db, CancellationToken ct) =>
        {
            var changes = await db.Set<LibraryFieldChange>().AsNoTracking().Where(c => c.RunId == id)
                .OrderBy(c => c.ItemId).ThenBy(c => c.Key).Skip(Math.Max(0, offset ?? 0)).Take(51).ToListAsync(ct);
            return Resp<object>.Ok(new
            {
                more = changes.Count > 50,
                rows = changes.Take(50).Select(c => new
                {
                    c.ItemId, c.Key,
                    before = c.Before is null ? null : JsonSerializer.Deserialize<LibraryFieldValue>(c.Before)?.Value,
                    after = JsonSerializer.Deserialize<LibraryFieldValue>(c.After)?.Value
                })
            });
        });
        g.MapPost("/extract/runs/{id:long}/{action}", Control);
        g.MapPost("/libraries/{id:long}/profile", Save);
        g.MapPost("/libraries/{id:long}/extract/preview", Preview);
        g.MapPost("/items/{id:long}/fields", Edit);
        g.MapPost("/libraries/{id:long}/fields/import", Import);
    }

    private static void MapPublicProfileViews(RouteGroupBuilder g)
    {
        g.MapGet("/items/{id:long}/preferences", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries, OpenListDbContext db, CancellationToken ct) =>
        {
            var item = await libraries.GetItemAsync(id, principal.ToUser(), ct);
            if (item.Data is null) return Resp<LibraryPreferences>.Fail("Missing item", 404);
            var profile = await db.Set<LibraryProfile>().FindAsync([item.Data.LibraryId], ct);
            return Resp<LibraryPreferences>.Ok(LibraryExtraction.Preferences(profile));
        }).AllowAnonymous();

        g.MapGet("/libraries/{id:long}/filters", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries,
            OpenListDbContext db, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if ((await libraries.GetAsync(id, user, ct)).Code != 200) return Results.NotFound();
            var profile = await db.Set<LibraryProfile>().AsNoTracking().FirstOrDefaultAsync(p => p.LibraryId == id, ct);
            var fields = profile is null ? Array.Empty<LibraryField>() : LibraryExtraction.Fields(profile);
            return Results.Ok(Resp<object>.Ok(fields.Where(f => f.Enabled && (f.Filterable || f.Sortable) && (user.Id != 0 || f.Guest))
                .Select(f => new { f.Key, f.Label, f.Type, f.Filterable, f.Sortable })));
        }).AllowAnonymous();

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
                .Where(f => f.Enabled && (user.Id != 0 || f.Guest && f.Visible))
                .Select(f => new { f.Key, f.Label, f.Type, f.Placement, PersonId = values.GetValueOrDefault(f.Key)?.PersonId, Options = user.Id != 0 ? f.Options : null, f.Visible, f.Filterable,
                    Value = values.GetValueOrDefault(f.Key)?.Value,
                    Locked = values.GetValueOrDefault(f.Key)?.Locked ?? false });
            return Results.Ok(Resp<object>.Ok(result));
        }).AllowAnonymous();
    }

    private static async Task<Resp> Review(long id, string decision, OpenListDbContext db, CancellationToken ct)
    {
        var issue = await db.Set<ExtractionIssue>().FindAsync([id], ct);
        if (issue is null || issue.Reviewed || issue.Message != "review" || decision is not ("accept" or "keep"))
            return Resp.Fail("Invalid review", 409);
        var run = await db.Set<LibraryExtractionRun>().FindAsync([issue.RunId], ct);
        if (run is null || run.State is not ("completed" or "cancelled")) return Resp.Fail("Finish the run first", 409);
        if (decision == "accept" && issue.Candidate is { } candidate)
        {
            var profile = await db.Set<LibraryProfile>().FindAsync([run.LibraryId], ct);
            var row = await db.Set<LibraryFieldValue>().FindAsync([issue.ItemId, issue.Key], ct);
            if (profile is null || profile.Revision != run.Revision || row is null || row.Locked || row.Value != issue.Original)
                return Resp.Fail("Value or rule changed", 409);
            var field = LibraryExtraction.Fields(profile).Single(f => f.Key == issue.Key);
            var before = JsonSerializer.Serialize(row);
            try { row.PersonId = await LibraryExtraction.PersonAsync(db, field, candidate, ct); }
            catch (FormatException) { return Resp.Fail("Person changed", 409); }
            row.Value = candidate;
            row.Source = issue.Source;
            row.Fingerprint = null;
            LibraryExtraction.Configure(row, field, run.Revision);
            db.Add(new LibraryFieldChange { RunId = run.Id, ItemId = row.ItemId, Key = row.Key, Before = before, After = JsonSerializer.Serialize(row) });
            run.Version++;
        }
        issue.Reviewed = true;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Resp.Fail("Review changed", 409); }
        return Resp.Ok();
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
        if (input.Preferences is { } pref)
        {
            if (pref.Audio is null || pref.Audio.Length > 32 || pref.Subtitle is null || pref.Subtitle.Length > 32 ||
                pref.Card is null || pref.Card.Length > 256 || pref.Fit is not ("contain" or "cover" or "fill"))
                return Results.Ok(Resp.Fail("Invalid preferences", 400));
            profile.PreferencesJson = JsonSerializer.Serialize(pref, LibraryExtraction.Json);
        }
        profile.RulesJson = LibraryExtraction.SaveRevision(profile, input.Fields, input.Offline);
        profile.Revision++;
        profile.Offline = input.Offline;
        // 停用的字段按「已移除」处理：已有值保留但不再搜索/筛选/展示；重新启用并保存后恢复。
        var fields = input.Fields.Where(f => f.Enabled).ToDictionary(f => f.Key);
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
        if (input.SampleCount is < 1 or > 20) return Results.Ok(Resp.Fail("Expected 1–20 samples", 400));
        var items = await db.MediaItems.AsNoTracking().Where(i => i.LibraryId == id &&
                (input.ItemId == null || i.Id == input.ItemId) && db.MediaFiles.Any(f => f.ItemId == i.Id))
            .OrderBy(i => i.Id).Take(input.SampleCount ?? 1).ToListAsync(ct);
        var samples = new List<object>();
        var offline = input.Offline || await db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == id && p.Offline, ct);
        foreach (var item in items)
        {
            var file = await db.MediaFiles.AsNoTracking().Where(f => f.ItemId == item.Id).OrderBy(f => f.Path).FirstOrDefaultAsync(ct);
            if (file is null) continue;
            var fields = await LibraryExtraction.ExtractAsync(db, fs, item, file, input.Fields, input.Revision, false, offline, ct, video);
            samples.Add(new { itemId = item.Id, file.Path, fields });
        }
        if (samples.Count == 0) return Results.Ok(Resp.Fail("No matching media. Scan the library first.", 404));
        return Results.Ok(Resp<object>.Ok(input.SampleCount is null ? samples[0] : samples));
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
                try { entry.Value = LibraryExtraction.Normalize(value, field); entry.PersonId = await LibraryExtraction.PersonAsync(db, field, entry.Value, ct); entry.Fingerprint = null; }
                catch (FormatException) { return Resp.Fail($"Invalid {itemId} / {key}", 400); }
                entry.Source = "import";
                db.Add(new MediaMaintenanceEvidence { ItemId = itemId, Kind = "manual_import", FieldKey = key });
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
        try
        {
            row.Value = input.Value.Length == 0 ? "" : LibraryExtraction.Normalize(input.Value, field);
            row.PersonId = await LibraryExtraction.PersonAsync(db, field, row.Value, ct);
            row.Fingerprint = null;
        }
        catch (FormatException) { return Resp.Fail("Invalid " + field.Type, 400); }
        row.Locked = input.Locked;
        row.Source = "manual";
        db.Add(new MediaMaintenanceEvidence { ItemId = id, FieldKey = input.Key,
            Kind = input.Value.Length == 0 ? "manual_clear" : MediaRetentionReasons.ManualFields });
        if (input.Locked)
            db.Add(new MediaMaintenanceEvidence { ItemId = id, FieldKey = input.Key, Kind = MediaRetentionReasons.LockedFields });
        LibraryExtraction.Configure(row, field, profile.Revision);
        await db.SaveChangesAsync(ct);
        return Resp.Ok();
    }
}
