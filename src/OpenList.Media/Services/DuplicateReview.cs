using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

internal record DuplicateReview(long Keep, long Remove, string? Token = null, bool ConfirmPermanent = false);

public sealed partial class MediaCleanupService
{
    private record CopyRow(long Id, long Revision, long Item, string Title, long Library, string Path, long Size, string? Trash);
    private record Verified(long User, CopyRow Keep, CopyRow Remove, string Signature, string Hash,
        MountScopeSnapshot KeepScope, MountScopeSnapshot RemoveScope,
        string KeepBinding, string RemoveBinding, DateTimeOffset Expires);

    private bool LocalCandidate(string path) => OperatingSystem.IsWindows() &&
        _mount.FindDriverForPath(path) is IFileSystemLocalPath { } driver &&
        driver.GetType().FullName == "OpenList.Drivers.Local.LocalDriver";

    private string Physical(string path)
    {
        var driver = _mount.FindDriverForPath(path);
        if (!LocalCandidate(path) || driver == null || driver.ReadOnly ||
            driver is not IFileSystemLocalPath local || driver.GetType().FullName != "OpenList.Drivers.Local.LocalDriver" ||
            path.Contains('\\') || path.Split('/').Any(p => p is ".." or ".") ||
            !local.TryMapLocalPath(_mount.ToDriverRelativePath(path), out var result))
            throw new IOException();
        return result;
    }

    internal async Task<Resp<object>> ReviewCopies(DuplicateReview req, User user, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        if (!user.IsAdmin() || user.Id <= 0) return Resp<object>.Fail("permission denied",403);
        if (req.Keep == req.Remove || req.Token != null && !Guid.TryParseExact(req.Token,"N",out _))
            return Resp<object>.Fail("invalid pair",400);
        using var lease = gate.TryEnterBackgroundOperation();
        if (lease == null) return Resp<object>.Fail("maintenance",409);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy",409);
        await Decisions.WaitAsync(ct);
        try
        {
            var key = "copy:" + req.Token;
            Verified? preview = null;
            if (req.Token != null)
            {
                var saved = await _db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(d => d.RequestId == key && d.UserId == user.Id,ct);
                if (saved != null) return Resp<object>.Fail("已受理，请核对回执 " + saved.Result,409);
                if (!Previews.TryGetValue(key,out preview) || preview == null || preview.User != user.Id ||
                    preview.Keep.Id != req.Keep || preview.Remove.Id != req.Remove ||
                    (string.IsNullOrWhiteSpace(preview.Remove.Trash) && !req.ConfirmPermanent))
                    return Resp<object>.Fail("预览失效或缺少确认",409);
            }
            var query = (from f in _db.MediaFiles.AsNoTracking()
                join i in _db.MediaItems on f.ItemId equals i.Id
                join l in _db.MediaLibraries on i.LibraryId equals l.Id
                where (f.Id == req.Keep || f.Id == req.Remove) && f.Availability != MediaAvailability.Missing
                select new CopyRow(f.Id,f.Revision,i.Id,i.Title,l.Id,f.Path,f.Size,l.TrashDirectory));
            var rows = await query.ToListAsync(ct);
            if (rows.Count != 2) return Resp<object>.Fail("文件失联",409);
            var a = rows.Single(r => r.Id == req.Keep);
            var b = rows.Single(r => r.Id == req.Remove);
            if (a.Size != b.Size || !LocalCandidate(a.Path) || !LocalCandidate(b.Path) ||
                preview != null && (a != preview.Keep || b != preview.Remove))
                return Resp<object>.Fail("仅支持两份独立本地副本",409);
            using var first = MediaLibraryLease.TryAcquire(_db,a.Library);
            using var second = a.Library == b.Library ? null : MediaLibraryLease.TryAcquire(_db,b.Library);
            if (first == null || a.Library != b.Library && second == null) return Resp<object>.Fail("library busy",409);
            var fresh = await query.ToListAsync(ct);
            if (fresh.Count != 2 || !fresh.Contains(a) || !fresh.Contains(b))
                return Resp<object>.Fail("文件或归属已变化，请重新预览",409);
            var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
            if (!roots.OwnsForMutation(a.Library, a.Path) || !roots.OwnsForMutation(b.Library, b.Path))
                return Resp<object>.Fail("root_conflict",409);
            if (!string.IsNullOrWhiteSpace(b.Trash) &&
                !await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, roots, b.Trash, ct))
                return Resp<object>.Fail("unsafe trash directory",409);
            var keepBinding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, a.Library, false, [a.Path], ct);
            var removeBinding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, b.Library,
                !string.IsNullOrWhiteSpace(b.Trash), [b.Path], ct);
            if (keepBinding == null || removeBinding == null)
                return Resp<object>.Fail(MediaRootOperationBinding.Conflict,409);
            var keepBindingJson = keepBinding.Encode();
            var removeBindingJson = removeBinding.Encode();
            if (preview != null && (preview.KeepBinding != keepBindingJson || preview.RemoveBinding != removeBindingJson))
                return Resp<object>.Fail(MediaRootOperationBinding.Conflict,409);
            async Task<bool> Bound(CancellationToken token) =>
                await MediaRootOperationBinding.MatchesAsync(_db, _mount, a.Library, keepBindingJson, false, [a.Path], token) &&
                await MediaRootOperationBinding.MatchesAsync(_db, _mount, b.Library, removeBindingJson,
                    !string.IsNullOrWhiteSpace(b.Trash), [b.Path], token);
            var mounts = await MountsAsync(ct);
            var sa = preview?.KeepScope ?? _mount.CaptureScope(a.Path,mounts);
            var sb = preview?.RemoveScope ?? _mount.CaptureScope(b.Path,mounts);
            bool Valid() => sa.Mounts.Count > 0 && sb.Mounts.Count > 0 &&
                _mount.ValidateScope(sa,mounts).State == MountScopeStates.Ok &&
                _mount.ValidateScope(sb,mounts).State == MountScopeStates.Ok;
            if (!Valid()) throw new IOException();
            var keep = Physical(a.Path);
            var remove = Physical(b.Path);
            var trash = string.IsNullOrWhiteSpace(b.Trash) ? null : Physical(b.Trash);
            if (trash != null && (_mount.FindDriverForPath(b.Path) != _mount.FindDriverForPath(b.Trash!) ||
                IsUnder(b.Path,b.Trash!) || b.Trash == "/")) throw new IOException();
            using var folder = trash == null ? null : WindowsCopy.Open(trash,0,false,true);
            using var original = WindowsCopy.Open(keep,a.Size,false);
            using var duplicate = WindowsCopy.Open(remove,b.Size,true);
            if (original.Identity == duplicate.Identity) throw new IOException();
            var signature = JsonSerializer.Serialize(new {keep,remove,trash,a=original.Fingerprint,b=duplicate.Fingerprint});
            if (preview != null && signature != preview.Signature) throw new IOException();
            var hash = original.Hash(ct);
            if (hash != duplicate.Hash(ct) || preview != null && hash != preview.Hash)
                return Resp<object>.Fail("全文校验不一致",409);
            mounts = await MountsAsync(ct);
            if (!Valid() || !await Bound(ct)) return Resp<object>.Fail(MediaRootOperationBinding.Conflict,409);
            if (preview == null)
            {
                var token = Guid.NewGuid().ToString("N");
                var expires = DateTimeOffset.UtcNow.AddMinutes(5);
                Previews.Set("copy:"+token,new Verified(user.Id,a,b,signature,hash,sa,sb,keepBindingJson,removeBindingJson,expires),
                    new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = expires });
                var unaffected = await _db.MediaFiles.Where(f => f.ItemId == b.Item && f.Id != b.Id).Select(f => f.Path).ToListAsync(ct);
                return Resp<object>.Ok(new {token, keep = a, remove = b, unaffected, permanent = trash == null});
            }
            if (preview.Expires <= DateTimeOffset.UtcNow) throw new IOException();
            var file = await _db.MediaFiles.SingleAsync(f => f.Id == b.Id,ct);
            if (file.Revision != b.Revision || file.Path != b.Path || file.ItemId != b.Item) throw new IOException();
            var dest = trash == null ? null : Path.Combine(trash,req.Token+"-"+Path.GetFileName(remove));
            var receipt = new MediaDecision { UserId = user.Id, RequestId = key,
                Input = JsonSerializer.Serialize(new {a,b,hash,keepBinding=keepBindingJson,removeBinding=removeBindingJson}), Result = "review" };
            _db.Add(receipt);
            await _db.SaveChangesAsync(ct);
            Previews.Remove(key);
            if (!await Bound(CancellationToken.None))
                return Resp<object>.Fail(MediaRootOperationBinding.Conflict,409);
            duplicate.Remove(dest);
            duplicate.Dispose();
            if (!await Bound(CancellationToken.None))
                return Resp<object>.Fail("root_conflict; removal outcome requires manual verification",409);
            file.Availability = MediaAvailability.Missing;
            file.MissingSince = DateTimeOffset.UtcNow;
            file.Revision++;
            receipt.Result = dest == null ? "deleted" : "trashed";
            await _db.SaveChangesAsync(CancellationToken.None);
            return Resp<object>.Ok(new {fileId=b.Id,status=receipt.Result});
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Resp<object>.Fail("本地文件、挂载或回收站不可用或已变化。请核对文件及回执，勿重复执行。",409); }
        finally { Decisions.Release(); }
    }
}
