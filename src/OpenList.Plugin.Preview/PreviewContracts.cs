using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Preview;

/// <summary>Pure stream renderer. It does not receive paths, credentials, URLs or file-system services.</summary>
public interface IPreviewPlugin : IOpenListPlugin
{
    Task<IReadOnlyList<PreviewFormat>> DescribeFormatsAsync(PluginInvocationContext context, CancellationToken ct);
    Task<PreviewResult> CreatePreviewAsync(PreviewRequest request, PluginInvocationContext context, CancellationToken ct);
}
public enum PreviewKind { PlainText, Png, Jpeg }
public sealed record PreviewFormat(string Extension, long MaxSourceBytes, PreviewKind Kind);
/// <summary>Source is authorized by the application and wrapped by the host; renderer must not persist it.</summary>
public sealed record PreviewRequest(string Extension, long SourceBytes, Stream Source, long MaxOutputBytes);
public enum PreviewOutcome { Rendered, Unsupported }
public sealed record PreviewResult(PreviewOutcome Outcome, PreviewKind? Kind = null, Stream? Content = null);
public sealed record VerifiedPreview(PreviewOutcome Outcome, PreviewKind? Kind = null, ReadOnlyMemory<byte> Content = default);
