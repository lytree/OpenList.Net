namespace OpenList.Core.Drivers;

/// <summary>Provider-native object provenance; optional fields are never synthesized from a path or timestamp.</summary>
public sealed record NativeStorageIdentity(string? StableId, string? Version);

public sealed record NativeStorageObservation(string Name, bool IsDirectory, long Size);

/// <summary>Host-private capability for SDK adapters to read explicit provider identity/version tokens.</summary>
public interface IStorageNativeIdentityReader
{
    string? StableStorageIdentity { get; }
    Task<NativeStorageIdentity?> ReadNativeIdentityAsync(string path, bool isDirectory, long size, CancellationToken ct);
    Task<IReadOnlyDictionary<string, NativeStorageIdentity>> ReadNativeDirectoryIdentitiesAsync(
        string parentPath, IReadOnlyList<NativeStorageObservation> observations, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, NativeStorageIdentity>>(
            new Dictionary<string, NativeStorageIdentity>(StringComparer.Ordinal));
}
