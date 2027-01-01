using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;

namespace OpenList.Server.Services;

/// <summary>The production composition remains opt-in. Only the trusted built-in S3 adapter
/// may perform a conditional write, with exact current scope and a single-use authorization.</summary>
internal sealed class OfficialPrimaryMetadataWriter(OpenListDbContext db, OfficialSdkBridgeBindings bindings,
    IConfiguration config) : IPrimaryMetadataConditionalWriter
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private bool Enabled => config.GetValue<bool>("OpenList:Plugins:PrimaryMetadataConditionalSync:Enabled");

    public async Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target, CancellationToken ct)
    {
        if (!Enabled) return new("read_only");
        try
        {
            var scope = await PrimaryMetadataTargetAccess.ResolveAsync(db, target, ct);
            if (scope == null) return new("read_only");
            await using var session = await OpenAsync(target, scope, ct);
            return await ObserveExactAsync(session, scope.RelativeTarget, ct);
        }
        catch (PluginException e) { return Classify(e); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new("offline"); }
    }

    public async Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target, byte[] bytes, string? expectedVersion, CancellationToken ct)
    {
        if (!Enabled || bytes.Length > MaxBytes) return new("read_only");
        var dispatched = false;
        try
        {
            var scope = await PrimaryMetadataTargetAccess.ResolveAsync(db, target, ct);
            if (scope == null) return new("read_only");
            var mode = expectedVersion == null ? StorageWriteMode.CreateOnly : StorageWriteMode.MatchVersion;
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            int consumed = 0;
            async Task<bool> Authorize(OfficialStorageWriteAuthorization request, CancellationToken token)
            {
                if (request.VirtualPath != target.Path || request.Mode != mode || request.ExpectedVersion != expectedVersion ||
                    request.Length != bytes.LongLength || !string.Equals(request.Sha256, digest, StringComparison.OrdinalIgnoreCase) ||
                    !await ValidateAsync(target, scope, token)) return false;
                return Interlocked.Exchange(ref consumed, 1) == 0;
            }
            await using var session = await OpenAsync(target, scope, ct, Authorize);
            if (session is not IStorageWriteSession writer) return new("read_only");
            using var content = new MemoryStream(bytes, writable: false);
            dispatched = true;
            var result = await writer.WriteAsync(new StorageWriteRequest { Path = scope.RelativeTarget, Content = content,
                Mode = mode, ExpectedVersion = expectedVersion, Length = bytes.LongLength }, ct);
            if (result.Outcome == StorageWriteOutcome.Conflict) return new("conflict");
            if (result.Outcome == StorageWriteOutcome.NotSupported) return new("read_only");
            if (result.Object is not { Version: not null } written || consumed != 1 ||
                result.Outcome != (mode == StorageWriteMode.CreateOnly ? StorageWriteOutcome.Created : StorageWriteOutcome.Updated)) return new("unknown");
            var verified = await ObserveExactAsync(session, scope.RelativeTarget, ct);
            return verified.State == "found" && verified.Version == written.Version && verified.Digest == digest
                ? verified : new("unknown");
        }
        catch (PluginException e) when (!dispatched || e.Kind is PluginErrorKind.Conflict or PluginErrorKind.NotSupported or PluginErrorKind.InvalidRequest)
        { return Classify(e); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new(dispatched ? "unknown" : "offline"); }
    }

    private Task<IStorageMountSession> OpenAsync(WorkMetadataSyncTarget target, PrimaryMetadataWriteScope scope, CancellationToken ct,
        Func<OfficialStorageWriteAuthorization, CancellationToken, Task<bool>>? authorizeWrite = null) =>
        bindings.OpenStorageAsync(scope.Storage, scope.ConfigurationRevision, scope.RelativeParent,
            async token => await ValidateAsync(target, scope, token) ?
                await db.Storages.AsNoTracking().SingleOrDefaultAsync(s => s.Id == scope.Storage.Id, token) : null,
            async (path, token) => (path == scope.Parent || path == target.Path) && await ValidateAsync(target, scope, token), ct, authorizeWrite);

    private async Task<bool> ValidateAsync(WorkMetadataSyncTarget target, PrimaryMetadataWriteScope scope, CancellationToken ct) =>
        Enabled && await PrimaryMetadataTargetAccess.ResolveAsync(db, target, ct) is { } current && PrimaryMetadataTargetAccess.Same(scope, current);

    private static async Task<PrimaryTargetObservation> ObserveExactAsync(IStorageMountSession session, string path, CancellationToken ct)
    {
        StorageObjectInfo before;
        try { before = await session.StatAsync(path, ct); }
        catch (PluginException e) when (e.Kind == PluginErrorKind.NotFound) { return new("missing"); }
        if (before.IsDirectory || before.Size is < 0 or > MaxBytes || string.IsNullOrEmpty(before.Version)) return new("read_only");
        await using var source = await session.OpenReadAsync(path, 0, before.Size, ct);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long remaining = before.Size;
        while (remaining > 0)
        {
            int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (n == 0) return new("unknown");
            hash.AppendData(buffer, 0, n); remaining -= n;
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), ct) != 0) return new("unknown");
        var after = await session.StatAsync(path, ct);
        if (after.IsDirectory || before.Size != after.Size || before.Version != after.Version) return new("unknown");
        return new("found", before.Version, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static PrimaryTargetObservation Classify(PluginException e) => new(e.Kind switch
    {
        PluginErrorKind.Conflict => "conflict",
        PluginErrorKind.NotSupported or PluginErrorKind.InvalidRequest or PluginErrorKind.NotConfigured => "read_only",
        PluginErrorKind.RateLimited => "rate_limited",
        PluginErrorKind.AuthExpired or PluginErrorKind.TemporarilyUnavailable => "offline",
        _ => "unknown",
    });
}