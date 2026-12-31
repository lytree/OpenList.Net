namespace OpenList.Core.Drivers;

/// <summary>Native conditional create/update; never performs unconditional overwrite or copy/delete rename.</summary>
public interface IStorageNativeConditionalWriter
{
    bool NativeConditionalWriteEnabled { get; }
    bool NativeMatchVersionEnabled { get; }
    Task<NativeConditionalWriteResult> WriteNativeConditionallyAsync(
        string path, ReadOnlyMemory<byte> content, string? expectedVersion, CancellationToken ct);
}

public sealed record NativeConditionalWriteResult(bool Conflict, string? Version);

/// <summary>Write was attempted but outcome cannot be safely verified; callers must not retry automatically.</summary>
public sealed class NativeWriteOutcomeUnknownException : IOException
{
    public NativeWriteOutcomeUnknownException() : base("Native write outcome requires manual reconciliation.") { }
}
