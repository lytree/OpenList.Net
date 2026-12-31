using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Core.Drivers;

namespace OpenList.Drivers.Cloud.AliyundriveOpen;

public sealed partial class AliyundriveOpenDriver : IStorageNativeIdentityReader
{
    public string? StableStorageIdentity =>
        ValidNativeId(UserId) && ValidNativeId(DriveId)
            ? NativeDigest("aliyun-drive-v1", UserId, DriveId)
            : null;

    public async Task<NativeStorageIdentity?> ReadNativeIdentityAsync(string path, bool isDirectory, long size, CancellationToken ct)
    {
        if (path == "/" || StableStorageIdentity is null) return null;
        int separator = path.LastIndexOf('/');
        if (separator < 0) throw new ArgumentException("Expected mount-relative absolute path.");
        var parent = separator == 0 ? "/" : path[..separator];
        var name = path[(separator + 1)..];
        var identities = await ReadNativeDirectoryIdentitiesAsync(parent, [new(name, isDirectory, size)], ct);
        return identities.GetValueOrDefault(name);
    }

    public async Task<IReadOnlyDictionary<string, NativeStorageIdentity>> ReadNativeDirectoryIdentitiesAsync(
        string parentPath, IReadOnlyList<NativeStorageObservation> observations, CancellationToken ct)
    {
        var result = new Dictionary<string, NativeStorageIdentity>(StringComparer.Ordinal);
        var scope = StableStorageIdentity;
        if (scope is null || observations.Count == 0) return result;
        // Always walk current provider lists. The legacy VFS path cache is not identity evidence.
        var parentId = RootFolderId;
        foreach (var name in parentPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var children = await GetFilesAsync(parentId, ct, maximumPages: 50);
            var matches = children.Where(x => x.EffectiveName == name && x.IsFolder &&
                ValidNativeId(x.FileId) && CompatibleParent(x, parentId)).Take(2).ToArray();
            if (matches.Length != 1) return result;
            parentId = matches[0].FileId!;
        }
        var current = await GetFilesAsync(parentId, ct, maximumPages: 50);
        var byName = current.GroupBy(x => x.EffectiveName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Take(2).ToArray(), StringComparer.Ordinal);
        var nativeCounts = current.Where(x => ValidNativeId(x.FileId))
            .GroupBy(x => x.FileId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var observation in observations)
        {
            if (!byName.TryGetValue(observation.Name, out var candidates) || candidates.Length != 1) continue;
            var file = candidates[0];
            if (!ValidNativeId(file.FileId) || nativeCounts.GetValueOrDefault(file.FileId!) != 1 ||
                !CompatibleParent(file, parentId) || file.IsFolder != observation.IsDirectory ||
                (!file.IsFolder && file.Size != observation.Size)) continue;
            result[observation.Name] = new(NativeDigest("aliyun-object-v1", scope, file.FileId!), null);
        }
        return result;
    }

    private bool CompatibleParent(AliyunFile file, string expectedParent) =>
        (string.IsNullOrWhiteSpace(file.DriveId) || file.DriveId == DriveId) &&
        (string.IsNullOrWhiteSpace(file.ParentFileId) || file.ParentFileId == expectedParent);

    private static bool ValidNativeId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 512 && !id.Any(char.IsControl);

    private static string NativeDigest(string kind, params string[] parts) =>
        kind + ":" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
}
