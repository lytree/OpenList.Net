namespace OpenList.Infrastructure.Services;

/// <summary>Pure PNG byte validation, not a provider, asset or access grant.</summary>
public static class StandalonePosterPngValidation
{
    public const int MaxInputBytes = StandalonePosterPngVerifier.MaxInput;

    public sealed record Sanitized(int Width, int Height, int Channels, byte[] CanonicalBytes,
        string SourceSha256, string CanonicalSha256);

    public static Sanitized? Verify(ReadOnlySpan<byte> png, string? contentType, TimeProvider clock,
        CancellationToken cancellationToken = default)
    {
        var result = StandalonePosterPngVerifier.Verify(png, contentType, clock, cancellationToken);
        return result == null ? null : new(result.Width, result.Height, result.Channels,
            result.CanonicalBytes, result.SourceSha256, result.CanonicalSha256);
    }
}
