using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenList.Core.Models;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

internal sealed record PhysicalReceiptSummary(long Id, long LibraryId, long TargetId, string Action,
    string Path, bool Permanent, int FileCount, int DirectoryCount, string Status, DateTimeOffset CreatedAt);
internal sealed record PhysicalReceiptEntry(string Kind, string Path, string? Destination, long? FileId,
    long Revision, long Size, long Stamp, string Status);
internal sealed record PhysicalReceiptDetail(PhysicalReceiptSummary Summary, PhysicalReceiptEntry[] Entries);
internal sealed record PhysicalReceiptPage(PhysicalReceiptSummary[] Content, long? NextBeforeId);

public sealed partial class MediaCleanupService
{
    // Existing durable decision table, isolated by a server-generated namespace and a
    // non-JSON marker that no client-controlled decision serializer can produce.
    private const string PhysicalReceiptMarker = "physical-cleanup-receipt-v1:";
    private const string PhysicalReceiptEntryMarker = "physical-cleanup-entry-v1:";
    private const string ReceiptPlanned = "not_started";
    private const string ReceiptIntent = "intent";
    private const string ReceiptVerified = "verified";
    private const string ReceiptUncertain = "uncertain";
    private const string ReceiptSkipped = "skipped";
    private const string ReceiptExecuting = "executing";
    private const string ReceiptCompleted = "completed";
    private const string ReceiptReviewRequired = "review_required";

    private sealed record ReceiptHead(long LibraryId, long TargetId, string Action, string Path,
        bool Permanent, int FileCount, int DirectoryCount, string ScopeDigest);
    private sealed record ReceiptInput(string Kind, string Path, string? Destination, long? FileId,
        long Revision, long Size, long Stamp);
    private sealed record ReceiptRows(MediaDecision Header, MediaDecision[] Files,
        Dictionary<string, MediaDecision> Directories);

    private static string ReceiptPrefix(long libraryId) =>
        "physical-v1:" + libraryId.ToString(CultureInfo.InvariantCulture) + ":";
    private static string EncodeReceipt<T>(string marker, T data) => marker + JsonSerializer.Serialize(data);
    private static T? DecodeReceipt<T>(string marker, string data) where T : class
    {
        if (!data.StartsWith(marker, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<T>(data[marker.Length..]); }
        catch (JsonException) { return null; }
    }

    private async Task<ReceiptRows> PersistPhysicalPlanAsync(PhysicalSnapshot plan, User user, CancellationToken ct)
    {
        var key = ReceiptPrefix(plan.LibraryId) + Guid.NewGuid().ToString("N") + ":";
        var now = DateTimeOffset.UtcNow;
        MediaDecision Row(string suffix, string input, string status) => new()
        {
            UserId = user.Id, RequestId = key + suffix, Input = input, Result = status, CreatedAt = now
        };
        var head = new ReceiptHead(plan.LibraryId, plan.TargetId, plan.Action, plan.Path, plan.Permanent,
            plan.Files.Length, plan.Directories.Length,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.Binding))));
        var summary = Row("head", EncodeReceipt(PhysicalReceiptMarker, head), ReceiptExecuting);
        var files = plan.Files.Select((file, i) => Row("file:" + i.ToString("D4", CultureInfo.InvariantCulture),
            EncodeReceipt(PhysicalReceiptEntryMarker, new ReceiptInput("file", file.Path, file.Destination,
                file.FileId, file.Revision, file.Size, file.Stamp)), ReceiptPlanned)).ToArray();
        var directories = plan.Directories.Select((path, i) => (path, row: Row(
            "dir:" + i.ToString("D4", CultureInfo.InvariantCulture),
            EncodeReceipt(PhysicalReceiptEntryMarker, new ReceiptInput("directory", path, null, null, 0, 0, 0)), ReceiptPlanned)))
            .ToDictionary(x => x.path, x => x.row, StringComparer.Ordinal);
        _db.Add(summary);
        _db.AddRange(files);
        _db.AddRange(directories.Values);
        // One committed SaveChanges before any filesystem operation. A failure here
        // is fail-closed. Individual transitions are committed independently below.
        await _db.SaveChangesAsync(ct);
        return new(summary, files, directories);
    }

    private async Task TransitionReceiptAsync(MediaDecision row, string expected, string next)
    {
        var changed = await _db.Set<MediaDecision>()
            .Where(d => d.Id == row.Id && d.UserId == row.UserId && d.RequestId == row.RequestId && d.Result == expected)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Result, next), CancellationToken.None);
        ReviewRequire(changed == 1, "physical cleanup receipt update failed");
    }

    private async Task FlagReceiptAsync(ReceiptRows? audit, MediaDecision? inFlight)
    {
        if (audit == null) return;
        // Never retry I/O or convert an uncertain operation into success. If the
        // database itself is unavailable, persisted intent is already sufficient.
        if (inFlight != null)
            try { await TransitionReceiptAsync(inFlight, ReceiptIntent, ReceiptUncertain); }
            catch (Exception ex) { _logger.LogWarning(ex, "physical cleanup intent remains unresolved"); }
        try { await TransitionReceiptAsync(audit.Header, ReceiptExecuting, ReceiptReviewRequired); }
        catch (Exception ex) { _logger.LogWarning(ex, "physical cleanup header remains unresolved"); }
    }

    private async Task<bool> CanReadPhysicalReceiptsAsync(long libraryId, User user, CancellationToken ct)
    {
        if (libraryId <= 0 || !user.IsAdmin() || user.Id <= 0) return false;
        var lib = await _db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == libraryId, ct);
        return lib != null && _libraries.CanSeeLibrary(user, lib);
    }

    private static PhysicalReceiptSummary? ReadReceiptSummary(MediaDecision row, long libraryId)
    {
        var input = DecodeReceipt<ReceiptHead>(PhysicalReceiptMarker, row.Input);
        if (input == null || input.LibraryId != libraryId || input.FileCount < 0 || input.DirectoryCount < 0 ||
            input.FileCount + (long)input.DirectoryCount > MaxPhysicalReviewEntries ||
            input.Action is not ("item" or "trash")) return null;
        // ReceiptExecuting includes an operation still running or interrupted by a crash;
        // it never implies a completed result or enables replay.
        return new(row.Id, input.LibraryId, input.TargetId, input.Action, input.Path, input.Permanent,
            input.FileCount, input.DirectoryCount, row.Result == ReceiptCompleted ? ReceiptCompleted : ReceiptReviewRequired, row.CreatedAt);
    }

    internal async Task<Resp<PhysicalReceiptPage>> ListPhysicalReceiptsAsync(long libraryId, long? beforeId, User user, CancellationToken ct)
    {
        if (!await CanReadPhysicalReceiptsAsync(libraryId, user, ct))
            return Resp<PhysicalReceiptPage>.Fail("library not found", RespCodes.NotFound);
        var prefix = ReceiptPrefix(libraryId);
        var rows = await _db.Set<MediaDecision>().AsNoTracking()
            .Where(d => d.UserId == user.Id && d.RequestId.StartsWith(prefix) && d.RequestId.EndsWith(":head")
                && d.Input.StartsWith(PhysicalReceiptMarker) && (!beforeId.HasValue || d.Id < beforeId.Value))
            .OrderByDescending(d => d.Id).Take(31).ToListAsync(ct);
        var content = rows.Take(30).Select(r => ReadReceiptSummary(r, libraryId)).OfType<PhysicalReceiptSummary>().ToArray();
        return Resp<PhysicalReceiptPage>.Ok(new(content, rows.Count == 31 ? rows[29].Id : null));
    }

    internal async Task<Resp<PhysicalReceiptDetail>> GetPhysicalReceiptAsync(long libraryId, long id, User user, CancellationToken ct)
    {
        if (!await CanReadPhysicalReceiptsAsync(libraryId, user, ct))
            return Resp<PhysicalReceiptDetail>.Fail("library not found", RespCodes.NotFound);
        var prefix = ReceiptPrefix(libraryId);
        var row = await _db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == id &&
            d.UserId == user.Id && d.RequestId.StartsWith(prefix) && d.RequestId.EndsWith(":head")
            && d.Input.StartsWith(PhysicalReceiptMarker), ct);
        var summary = row == null ? null : ReadReceiptSummary(row, libraryId);
        if (summary == null) return Resp<PhysicalReceiptDetail>.Fail("receipt not found", RespCodes.NotFound);
        var group = row!.RequestId[..^4];
        var children = await _db.Set<MediaDecision>().AsNoTracking()
            .Where(d => d.UserId == user.Id && d.RequestId.StartsWith(group) && d.Input.StartsWith(PhysicalReceiptEntryMarker))
            .OrderBy(d => d.RequestId).Take(MaxPhysicalReviewEntries + 1).ToListAsync(ct);
        var entries = new List<PhysicalReceiptEntry>();
        foreach (var child in children)
        {
            var input = DecodeReceipt<ReceiptInput>(PhysicalReceiptEntryMarker, child.Input);
            if (input == null || input.Kind is not ("file" or "directory"))
                return Resp<PhysicalReceiptDetail>.Fail("receipt evidence incomplete", RespCodes.Conflict);
            entries.Add(new(input.Kind, input.Path, input.Destination, input.FileId, input.Revision, input.Size,
                input.Stamp, child.Result switch { ReceiptPlanned => ReceiptPlanned, ReceiptVerified => ReceiptVerified, ReceiptSkipped => ReceiptSkipped, _ => ReceiptUncertain }));
        }
        if (entries.Count != summary.FileCount + summary.DirectoryCount ||
            entries.Count(e => e.Kind == "file") != summary.FileCount)
            return Resp<PhysicalReceiptDetail>.Fail("receipt evidence incomplete", RespCodes.Conflict);
        return Resp<PhysicalReceiptDetail>.Ok(new(summary, entries.ToArray()));
    }
}
