using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Durable preview authorization. Same path/size is not proof of the same mounted
/// source. A remount or restart deliberately requires a new, explicitly reviewed operation.</summary>
internal sealed record MediaRootOperationBinding(
    int Schema, long LibraryId, string RootPath, string RootIdentity, long RootVersion,
    string RootConfigurationDigest, string RootRuntimeDigest,
    string? TrashPath, string? TrashConfigurationDigest, string? TrashRuntimeDigest)
{
    internal const string Conflict = "root_conflict; refresh and create a new preview";

    internal string Encode() => JsonSerializer.Serialize(this);

    internal static async Task<MediaRootOperationBinding?> CaptureAsync(
        OpenListDbContext db, MountService mount, long libraryId, bool includeTrash,
        IReadOnlyCollection<string> libraryPaths, CancellationToken ct)
    {
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == libraryId, ct);
        if (lib == null) return null;
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!roots.OwnsForMutation(libraryId, lib.Path) ||
            roots.Resolve(lib.Path) is not { } root || root.Path != lib.Path ||
            !MediaRootPath.HasValidIdentity(root.Identity, root.Version) ||
            root.Identity != lib.RootIdentity || root.Version != lib.RootVersion ||
            libraryPaths.Any(path => !roots.OwnsForMutation(libraryId, path))) return null;

        var rows = await db.Storages.AsNoTracking().Select(s => new
        {
            s.Id, s.MountPath, s.Driver, s.Addition, s.Disabled
        }).ToListAsync(ct);
        // A disabled historical child or ancestor is not equivalent to the current parent
        // mount. Conservative refusal prevents fallback into the wrong underlying directory.
        bool HasDisabledBoundary(string path) => rows.Any(s => s.Disabled &&
            (MediaActiveRootResolver.ContainsIgnoringCase(path, s.MountPath) ||
                MediaActiveRootResolver.ContainsIgnoringCase(s.MountPath, path)));
        if (HasDisabledBoundary(root.Path)) return null;
        var configured = rows.Where(s => !s.Disabled).Select(s => new ConfiguredMount(s.Id, s.MountPath,
            MountService.ConfiguredIdentity(s.Id, s.MountPath, s.Driver, s.Addition))).ToArray();
        var source = mount.CaptureScope(root.Path, configured);
        if (!HasProof(source)) return null;

        string? trash = null;
        MountScopeSnapshot? trashScope = null;
        if (includeTrash)
        {
            trash = lib.TrashDirectory;
            if (string.IsNullOrEmpty(trash) || HasDisabledBoundary(trash) ||
                !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, trash, ct)) return null;
            trashScope = mount.CaptureScope(trash, configured);
            if (!HasProof(trashScope)) return null;
        }
        return new(1, libraryId, root.Path, root.Identity!, root.Version,
            source.ConfigurationDigest!, source.RuntimeDigest!, trash,
            trashScope?.ConfigurationDigest, trashScope?.RuntimeDigest);
    }

    internal static async Task<bool> MatchesAsync(OpenListDbContext db, MountService mount,
        long libraryId, string? json, bool includeTrash, IReadOnlyCollection<string> libraryPaths,
        CancellationToken ct)
    {
        if (json is not { Length: > 0 and <= 4096 }) return false;
        MediaRootOperationBinding? expected;
        try { expected = JsonSerializer.Deserialize<MediaRootOperationBinding>(json); }
        catch (JsonException) { return false; }
        if (expected == null || expected.Schema != 1 || expected.LibraryId != libraryId) return false;
        var current = await CaptureAsync(db, mount, libraryId, includeTrash, libraryPaths, ct);
        return current != null && current == expected;
    }

    internal bool HasScanProof(MediaScanLog? log) =>
        log is { Scope: "full", Coverage: "complete", RunId: not null, FinishedAt: not null } &&
        string.IsNullOrEmpty(log.Error) && log.FinishedAt >= log.StartedAt &&
        log.LibraryId == LibraryId && log.RootIdentity == RootIdentity && log.RootVersion == RootVersion &&
        MediaRootCoverageProof.Matches(log, RootPath, RootIdentity, RootVersion,
            RootConfigurationDigest, RootRuntimeDigest);

    private static bool HasProof(MountScopeSnapshot s) => s.State == MountScopeStates.Ok &&
        MediaRootCoverageProof.ValidDigest(s.ConfigurationDigest) &&
        MediaRootCoverageProof.ValidDigest(s.RuntimeDigest);
}
