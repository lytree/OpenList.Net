using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Vfs;

namespace OpenList.Media.Services;

internal sealed record PhysicalCleanupFile(long? FileId, long Revision, string Path,
    long Size, long Stamp, string? Destination);
internal sealed record PhysicalCleanupPreview(string Token, string Action, long TargetId, long LibraryId,
    string Path, bool Permanent, long TotalBytes, PhysicalCleanupFile[] Files, string[] Directories,
    bool RemovesEmptyDirectories, DateTimeOffset ExpiresAt);

public sealed partial class MediaCleanupService
{
    private const int MaxPhysicalReviewEntries = 2000;
    private static readonly MemoryCache PhysicalTickets = new(new MemoryCacheOptions { SizeLimit = 20000 });
    private static readonly object PhysicalTicketGate = new();
    private sealed record PhysicalSnapshot(string Action, long TargetId, long LibraryId, string Path,
        string? ItemDirectory, string? ItemTitle, DateTimeOffset? ItemUpdatedAt, string Binding,
        bool Permanent, PhysicalCleanupFile[] Files, string[] Directories, bool RemovesEmptyDirectories);
    private sealed record PhysicalTicket(long Owner, PhysicalSnapshot Snapshot, DateTimeOffset Expires);
    private sealed class PhysicalReviewException(string message, int code = RespCodes.Conflict) : Exception(message)
    {
        internal int Code { get; } = code;
    }

    internal Task<Resp<PhysicalCleanupPreview>> PreviewPhysicalItemAsync(long itemId, User user, CancellationToken ct)
        => PreviewPhysicalAsync("item", itemId, user, ct);

    internal Task<Resp<PhysicalCleanupPreview>> PreviewPhysicalTrashAsync(long libraryId, User user, CancellationToken ct)
        => PreviewPhysicalAsync("trash", libraryId, user, ct);

    internal Task<Resp> ConfirmPhysicalItemAsync(long itemId, string? token, bool confirmPermanent, User user, CancellationToken ct)
        => ConfirmPhysicalAsync("item", itemId, token, confirmPermanent, user, ct);

    internal Task<Resp> ConfirmPhysicalTrashAsync(long libraryId, string? token, bool confirmPermanent, User user, CancellationToken ct)
        => ConfirmPhysicalAsync("trash", libraryId, token, confirmPermanent, user, ct);

    private static void ReviewRequire(bool condition, string message, int code = RespCodes.Conflict)
    {
        if (!condition) throw new PhysicalReviewException(message, code);
    }

    private async Task<Resp<PhysicalCleanupPreview>> PreviewPhysicalAsync(string action, long targetId, User user, CancellationToken ct)
    {
        if (!user.IsAdmin() || user.Id <= 0) return Resp<PhysicalCleanupPreview>.Fail("permission denied", RespCodes.Forbidden);
        try
        {
            using var maintenance = _maintenance?.TryEnterBackgroundOperation();
            ReviewRequire(_maintenance == null || maintenance != null, "maintenance");
            using var rootLease = MediaRootOwnershipLease.TryRead(_db);
            ReviewRequire(rootLease != null, "library roots busy");
            long? libraryId = action == "trash" ? targetId : await _db.MediaItems.AsNoTracking()
                .Where(i => i.Id == targetId).Select(i => (long?)i.LibraryId).SingleOrDefaultAsync(ct);
            ReviewRequire(libraryId.HasValue, "item not found", RespCodes.NotFound);
            using var libraryLease = MediaLibraryLease.TryAcquire(_db, libraryId!.Value);
            ReviewRequire(libraryLease != null, "library busy");
            var snapshot = await CapturePhysicalAsync(action, targetId, libraryId.Value, user, ct);
            var token = Guid.NewGuid().ToString("N");
            var expires = DateTimeOffset.UtcNow.AddMinutes(5);
            lock (PhysicalTicketGate)
                PhysicalTickets.Set(token, new PhysicalTicket(user.Id, snapshot, expires),
                    new MemoryCacheEntryOptions
                    {
                        Size = Math.Max(1, snapshot.Files.Length + snapshot.Directories.Length),
                        AbsoluteExpiration = expires
                    });
            return Resp<PhysicalCleanupPreview>.Ok(new(token, action, targetId, libraryId.Value, snapshot.Path,
                snapshot.Permanent, snapshot.Files.Sum(x => x.Size), snapshot.Files, snapshot.Directories,
                snapshot.RemovesEmptyDirectories, expires));
        }
        catch (PhysicalReviewException ex) { return Resp<PhysicalCleanupPreview>.Fail(ex.Message, ex.Code); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "physical cleanup preview failed");
            return Resp<PhysicalCleanupPreview>.Fail("source_unavailable; refresh and create a new preview", RespCodes.Conflict);
        }
    }

    private static bool SafeReviewPath(string path) => MediaScanRootPlan.IsCanonicalPath(path) && path != "/" &&
        path.Split('/').Skip(1).All(p => p == p.Trim() && !p.Contains(':'));

    // Local storage paths can traverse Windows junctions or Unix symlinks even
    // though the VFS name is canonical. Do not follow them during reviewed I/O.
    internal static bool NoLocalLink(MountService mount, string path, bool requireExists)
    {
        var driver = mount.FindDriverForPath(path);
        if (driver?.GetType().FullName != "OpenList.Drivers.Local.LocalDriver") return true;
        if (driver is not IFileSystemLocalPath local ||
            !local.TryMapLocalPath(mount.ToDriverRelativePath(path), out var physical) ||
            !local.TryMapLocalPath("/", out var physicalRoot)) return false;
        try
        {
            var full = Path.GetFullPath(physical);
            var root = Path.GetFullPath(physicalRoot);
            var relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
            if (requireExists && !File.Exists(full) && !Directory.Exists(full)) return false;
            for (string? current = full; current != null; current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
                }
                catch (FileNotFoundException) { if (requireExists) return false; }
                catch (DirectoryNotFoundException) { if (requireExists) return false; }
            }
            return true;
        }
        catch { return false; }
    }

    private bool StrictOccupied(string path)
    {
        ReviewRequire(NoLocalLink(_mount, path, false), "local link or inaccessible path requires manual review");
        var p = new UPath(path);
        return _mount.Root.FileExists(p) || _mount.Root.DirectoryExists(p);
    }

    private (long Size, long Stamp) ReadPhysicalStamp(string path)
    {
        ReviewRequire(SafeReviewPath(path) && NoLocalLink(_mount, path, true), "unsafe or linked file path");
        var p = new UPath(path);
        ReviewRequire(_mount.Root.FileExists(p) && !_mount.Root.DirectoryExists(p), "reviewed file missing or changed");
        var size = _mount.Root.GetFileLength(p);
        var stamp = _mount.Root.GetLastWriteTime(p).Ticks;
        ReviewRequire(size >= 0 && stamp > 0, "file has no reliable stat evidence");
        return (size, stamp);
    }

    private bool SamePhysicalStamp(PhysicalCleanupFile file)
    {
        var stat = ReadPhysicalStamp(file.Path);
        return stat.Size == file.Size && stat.Stamp == file.Stamp;
    }

    private string ChooseReviewedDestination(string root, string source, HashSet<string> reserved)
    {
        var first = root + source;
        ReviewRequire(SafeReviewPath(first) && MediaRootPath.Contains(root, first), "unsafe trash destination");
        if (!StrictOccupied(first) && reserved.Add(first)) return first;
        var slash = first.LastIndexOf('/');
        var dir = first[..slash];
        var name = first[(slash + 1)..];
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[dot..] : "";
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{dir}/{stem} ({i}){ext}";
            if (!StrictOccupied(candidate) && reserved.Add(candidate)) return candidate;
        }
        throw new PhysicalReviewException("trash destination collision; review manually");
    }

    private async Task<PhysicalSnapshot> CapturePhysicalAsync(string action, long targetId, long libraryId, User user, CancellationToken ct)
    {
        var lib = await _db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == libraryId, ct);
        ReviewRequire(lib != null && _libraries.CanSeeLibrary(user, lib), "library not found", RespCodes.NotFound);
        var library = lib!;
        var trash = library.TrashDirectory;
        bool trashAction = action == "trash";
        bool hasTrash = !string.IsNullOrWhiteSpace(trash);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);

        if (trashAction)
        {
            ReviewRequire(hasTrash, "trash directory not configured", RespCodes.BadRequest);
            ReviewRequire(SafeReviewPath(trash!) && await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, roots, trash!, ct),
                "unsafe trash directory", RespCodes.BadRequest);
            ReviewRequire(await ExclusiveTrashAsync(libraryId, trash!, ct), "shared or overlapping trash directory");
        }
        ReviewRequire(SourceRootExists(library.Path), "source_unavailable");
        if (hasTrash)
        {
            ReviewRequire(SafeReviewPath(trash!) && await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, roots, trash!, ct),
                "unsafe trash directory");
            ReviewRequire(NoLocalLink(_mount, trash!, true) && _mount.Root.DirectoryExists(new UPath(trash!)),
                "trash_unavailable; create or reconnect the directory");
        }
        var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, libraryId, hasTrash, [], ct);
        ReviewRequire(binding != null, MediaRootOperationBinding.Conflict);
        var bindingJson = binding!.Encode();

        if (trashAction)
        {
            var (files, dirs) = ReadTrashSnapshot(trash!, ct);
            ReviewRequire(await MediaRootOperationBinding.MatchesAsync(_db, _mount, libraryId, bindingJson, true, [], ct) &&
                await ExclusiveTrashAsync(libraryId, trash!, ct), MediaRootOperationBinding.Conflict);
            return new(action, targetId, libraryId, trash!, null, null, null, bindingJson,
                true, files, dirs, CanRemoveEmptyDirectories(trash!));
        }

        var item = await DirectoryWork.Query(_db.MediaItems.AsNoTracking()).SingleOrDefaultAsync(i => i.Id == targetId && i.LibraryId == libraryId, ct);
        ReviewRequire(item != null && DirectoryWork.IsDirectory(item), "item not found", RespCodes.NotFound);
        ReviewRequire(await ItemsOwnedAsync([item!], roots, ct), "root_conflict");
        var rows = await _db.MediaFiles.AsNoTracking().Where(f => f.ItemId == targetId).OrderBy(f => f.Id)
            .Take(MaxPhysicalReviewEntries + 1).ToListAsync(ct);
        ReviewRequire(rows.Count is > 0 and <= MaxPhysicalReviewEntries, "no files or too many files; review individually", RespCodes.BadRequest);
        var filesPlan = new List<PhysicalCleanupFile>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            ReviewRequire(row.Availability != MediaAvailability.Missing, "missing record requires separate review");
            ReviewRequire(seen.Add(row.Path) && roots.OwnsForMutation(libraryId, row.Path), "root_conflict");
            var current = ReadPhysicalStamp(row.Path);
            ReviewRequire(current.Size == row.Size, "file size changed; refresh the scan and review again");
            var sourceDriver = _mount.FindDriverForPath(row.Path);
            ReviewRequire(sourceDriver != null && !sourceDriver.ReadOnly, "source_unavailable");
            string? destination = null;
            if (hasTrash)
            {
                destination = ChooseReviewedDestination(trash!, row.Path, reserved);
                ReviewRequire(ReferenceEquals(sourceDriver, _mount.FindDriverForPath(destination)), "cross_mount trash move not supported");
            }
            filesPlan.Add(new(row.Id, row.Revision, row.Path, current.Size, current.Stamp, destination));
        }
        ReviewRequire(await MediaRootOperationBinding.MatchesAsync(_db, _mount, libraryId, bindingJson,
            hasTrash, filesPlan.Select(f => f.Path).ToArray(), ct), MediaRootOperationBinding.Conflict);
        return new(action, targetId, libraryId, library.Path, item!.DirectoryPath, item.Title, item.UpdatedAt, bindingJson,
            !hasTrash, filesPlan.ToArray(), [], false);
    }

    private async Task<bool> ExclusiveTrashAsync(long libraryId, string path, CancellationToken ct)
    {
        var other = await _db.MediaLibraries.AsNoTracking()
            .Where(l => l.Id != libraryId && l.TrashDirectory != null && l.TrashDirectory != "" && l.TrashDirectory != "/")
            .Select(l => l.TrashDirectory!).ToListAsync(ct);
        return !other.Any(p => MediaActiveRootResolver.ContainsIgnoringCase(path, p) ||
            MediaActiveRootResolver.ContainsIgnoringCase(p, path));
    }

    private (PhysicalCleanupFile[] Files, string[] Directories) ReadTrashSnapshot(string root, CancellationToken ct)
    {
        ReviewRequire(NoLocalLink(_mount, root, true) && _mount.Root.DirectoryExists(new UPath(root)), "trash_unavailable");
        var pending = new Stack<UPath>();
        pending.Push(new UPath(root));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<PhysicalCleanupFile>();
        var dirs = new List<string>();
        while (pending.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            ReviewRequire(NoLocalLink(_mount, dir.FullName, true), "linked trash directory requires manual review");
            foreach (var p in _mount.Root.EnumeratePaths(dir))
            {
                ct.ThrowIfCancellationRequested();
                var path = p.FullName;
                ReviewRequire(SafeReviewPath(path) && p.GetDirectory() == dir && path != root &&
                    MediaRootPath.Contains(root, path) && seen.Add(path) && NoLocalLink(_mount, path, true),
                    "unsafe, linked or ambiguous trash entry");
                ReviewRequire(seen.Count <= MaxPhysicalReviewEntries, "trash review too large; review smaller scope", RespCodes.BadRequest);
                if (_mount.Root.DirectoryExists(p))
                {
                    ReviewRequire(!_mount.Root.FileExists(p), "ambiguous trash entry");
                    pending.Push(p);
                    dirs.Add(path);
                }
                else
                {
                    var stat = ReadPhysicalStamp(path);
                    ReviewRequire(_mount.FindDriverForPath(path) is { ReadOnly: false }, "trash_unavailable");
                    files.Add(new(null, 0, path, stat.Size, stat.Stamp, null));
                }
            }
        }
        return (files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray(), dirs.OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    private bool CanRemoveEmptyDirectories(string path)
    {
        // Some remote VFS providers ignore their nonrecursive directory-delete flag.
        // They retain empty directory structure; never send them a recursive delete.
        if (!_mount.Root.TryResolve(new UPath(path), out _, out var fs)) return false;
        return fs is MemoryFileSystem || _mount.FindDriverForPath(path)?.GetType().FullName == "OpenList.Drivers.Local.LocalDriver";
    }

    private static bool SameSnapshot(PhysicalSnapshot a, PhysicalSnapshot b) =>
        a.Action == b.Action && a.TargetId == b.TargetId && a.LibraryId == b.LibraryId && a.Path == b.Path &&
        a.ItemDirectory == b.ItemDirectory && a.ItemTitle == b.ItemTitle && a.ItemUpdatedAt == b.ItemUpdatedAt &&
        a.Permanent == b.Permanent && a.Binding == b.Binding &&
        a.RemovesEmptyDirectories == b.RemovesEmptyDirectories &&
        a.Files.SequenceEqual(b.Files) && a.Directories.SequenceEqual(b.Directories);

    private async Task<Resp> ConfirmPhysicalAsync(string action, long targetId, string? token, bool confirmPermanent, User user, CancellationToken ct)
    {
        if (!user.IsAdmin() || user.Id <= 0) return Resp.Fail("permission denied", RespCodes.Forbidden);
        PhysicalTicket ticket;
        lock (PhysicalTicketGate)
        {
            if (token is not { Length: 32 } || !PhysicalTickets.TryGetValue<PhysicalTicket>(token, out var found) ||
                found == null || found.Owner != user.Id || found.Snapshot.Action != action ||
                found.Snapshot.TargetId != targetId || found.Expires <= DateTimeOffset.UtcNow)
                return Resp.Fail("physical_review_required; create a new preview", RespCodes.Conflict);
            if (found.Snapshot.Permanent && !confirmPermanent)
                return Resp.Fail("permanent_confirmation_required", RespCodes.BadRequest);
            ticket = found;
            // Consume once even if execution later fails. No automatic replay.
            PhysicalTickets.Remove(token);
        }

        var plan = ticket.Snapshot;
        var changed = 0;
        ReceiptRows? audit = null;
        MediaDecision? inFlight = null;
        try
        {
            using var maintenance = _maintenance?.TryEnterBackgroundOperation();
            ReviewRequire(_maintenance == null || maintenance != null, "maintenance");
            using var rootLease = action == "trash" ? MediaRootOwnershipLease.TryWrite(_db) : MediaRootOwnershipLease.TryRead(_db);
            ReviewRequire(rootLease != null, "library roots busy");
            using var libraryLease = MediaLibraryLease.TryAcquire(_db, plan.LibraryId);
            ReviewRequire(libraryLease != null, "library busy");
            var current = await CapturePhysicalAsync(action, targetId, plan.LibraryId, user, ct);
            ReviewRequire(SameSnapshot(plan, current), "physical_review_changed; create a new preview");
            bool includeTrash = !plan.Permanent || action == "trash";
            var sourcePaths = action == "item" ? plan.Files.Select(f => f.Path).ToArray() : [];
            async Task<bool> StillBound(CancellationToken cancellation) =>
                await MediaRootOperationBinding.MatchesAsync(_db, _mount, plan.LibraryId, plan.Binding,
                    includeTrash, sourcePaths, cancellation) &&
                (action != "trash" || await ExclusiveTrashAsync(plan.LibraryId, plan.Path, cancellation));

            audit = await PersistPhysicalPlanAsync(plan, user, ct);
            for (var i = 0; i < plan.Files.Length; i++)
            {
                var file = plan.Files[i];
                ct.ThrowIfCancellationRequested();
                ReviewRequire(await StillBound(ct) && SamePhysicalStamp(file), "physical_review_changed; review outcomes");
                inFlight = audit.Files[i];
                await TransitionReceiptAsync(inFlight, ReceiptPlanned, ReceiptIntent);
                ReviewRequire(await StillBound(ct) && SamePhysicalStamp(file), "physical_review_changed; review outcomes");
                Resp performed;
                if (file.Destination is { } dest)
                {
                    ReviewRequire(!StrictOccupied(dest), "trash destination changed");
                    var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, plan.LibraryId, true, sourcePaths, ct);
                    ReviewRequire(binding?.EquivalentTo(plan.Binding) == true && binding.TrashPath is not null, MediaRootOperationBinding.Conflict);
                    await EnsureReviewedTrashDirectoryAsync(binding!.TrashPath!, new UPath(dest).GetDirectory().FullName, StillBound, ct);
                    ReviewRequire(await StillBound(ct) && SamePhysicalStamp(file) && !StrictOccupied(dest), "physical_review_changed");
                    performed = await _fs.MoveFileOnlyAsync(file.Path, dest, CleanerUser, CancellationToken.None);
                }
                else
                {
                    // The filesystem primitive never falls through to deleting directories.
                    performed = await _fs.RemoveFileOnlyAsync(file.Path, CleanerUser, CancellationToken.None);
                }
                ReviewRequire(performed.Code == 200, "physical cleanup outcome requires manual verification");
                changed++;
                ReviewRequire(await StillBound(CancellationToken.None) && !StrictOccupied(file.Path),
                    "physical cleanup outcome requires manual verification");
                if (file.Destination is { } target)
                {
                    var actual = ReadPhysicalStamp(target);
                    ReviewRequire(actual.Size == file.Size, "physical cleanup outcome requires manual verification");
                }
                await TransitionReceiptAsync(inFlight, ReceiptIntent, ReceiptVerified);
                inFlight = null;
            }

            if (action == "trash")
            {
                foreach (var dir in plan.Directories.OrderByDescending(p => p.Length))
                {
                    var row = audit.Directories[dir];
                    ReviewRequire(await StillBound(CancellationToken.None), MediaRootOperationBinding.Conflict);
                    var p = new UPath(dir);
                    if (!plan.RemovesEmptyDirectories || !NoLocalLink(_mount, dir, true) ||
                        !_mount.Root.DirectoryExists(p) || _mount.Root.EnumeratePaths(p).Any())
                    {
                        await TransitionReceiptAsync(row, ReceiptPlanned, ReceiptSkipped);
                        continue;
                    }
                    inFlight = row;
                    await TransitionReceiptAsync(row, ReceiptPlanned, ReceiptIntent);
                    ReviewRequire(await StillBound(CancellationToken.None) && NoLocalLink(_mount, dir, true) &&
                        _mount.Root.DirectoryExists(p) && !_mount.Root.EnumeratePaths(p).Any(), "trash directory changed");
                    _mount.Root.DeleteDirectory(p, false);
                    ReviewRequire(await StillBound(CancellationToken.None) && !StrictOccupied(dir), "trash directory outcome requires review");
                    await TransitionReceiptAsync(row, ReceiptIntent, ReceiptVerified);
                    inFlight = null;
                }
                var remaining = ReadTrashSnapshot(plan.Path, CancellationToken.None);
                ReviewRequire(await StillBound(CancellationToken.None) && remaining.Files.Length == 0,
                    "new or unchanged trash content remains; create a new preview");
                await TransitionReceiptAsync(audit.Header, ReceiptExecuting, ReceiptCompleted);
                return Resp.Ok();
            }

            var item = await _db.MediaItems.SingleOrDefaultAsync(i => i.Id == plan.TargetId && i.LibraryId == plan.LibraryId, CancellationToken.None);
            var rows = await _db.MediaFiles.AsNoTracking().Where(f => f.ItemId == plan.TargetId)
                .OrderBy(f => f.Id).ToListAsync(CancellationToken.None);
            ReviewRequire(item != null && DirectoryWork.IsDirectory(item) && item.DirectoryPath == plan.ItemDirectory && item.Title == plan.ItemTitle &&
                item.UpdatedAt == plan.ItemUpdatedAt && rows.Count == plan.Files.Length &&
                rows.Zip(plan.Files).All(pair => pair.First.Id == pair.Second.FileId &&
                    pair.First.Revision == pair.Second.Revision && pair.First.Path == pair.Second.Path &&
                    pair.First.Size == pair.Second.Size) && await StillBound(CancellationToken.None),
                "item records changed; review physical outcomes");
            await DeleteItemRowsAsync([item!], CancellationToken.None);
            await TransitionReceiptAsync(audit.Header, ReceiptExecuting, ReceiptCompleted);
            return Resp.Ok();
        }
        catch (PhysicalReviewException ex)
        {
            await FlagReceiptAsync(audit, inFlight);
            return Resp.Fail(changed > 0 ? $"{changed} file operation(s); {ex.Message}; manual review required" : ex.Message,
                changed > 0 ? RespCodes.Conflict : ex.Code);
        }
        catch (Exception ex)
        {
            await FlagReceiptAsync(audit, inFlight);
            _logger.LogWarning(ex, "physical cleanup outcome requires review after {Changed} confirmed operations", changed);
            return Resp.Fail("physical cleanup outcome requires manual verification; create a new preview", RespCodes.Conflict);
        }
    }

    private async Task EnsureReviewedTrashDirectoryAsync(string root, string target,
        Func<CancellationToken, Task<bool>> stillBound, CancellationToken ct)
    {
        ReviewRequire(MediaRootPath.Contains(root, target) && _mount.Root.DirectoryExists(new UPath(root)), "trash_unavailable");
        if (target == root) return;
        var current = root;
        foreach (var part in target[(root.Length + 1)..].Split('/'))
        {
            current += "/" + part;
            var path = new UPath(current);
            ReviewRequire(await stillBound(ct) && NoLocalLink(_mount, current, false) && !_mount.Root.FileExists(path),
                "trash directory changed");
            if (_mount.Root.DirectoryExists(path)) continue;
            var made = await _fs.MkdirAsync(current, CleanerUser, ct);
            ReviewRequire(made.Code == 200 && await stillBound(ct) && NoLocalLink(_mount, current, true) &&
                _mount.Root.DirectoryExists(path), "trash directory changed");
        }
    }
}
