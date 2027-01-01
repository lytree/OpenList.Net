namespace OpenList.Core.Drivers;

/// <summary>
/// Provider-native exact-object stat. Missing must be an explicit authoritative object response;
/// listing omissions, inaccessible mounts, and unknown transport results must throw instead.
/// </summary>
public interface IStorageNativeExactStatReader
{
    Task<NativeStorageExactStat> ReadNativeExactStatAsync(string path, CancellationToken ct);
}

public sealed record NativeStorageExactStat(bool Exists, long Size, string? Version, DateTimeOffset? ModifiedAt);
