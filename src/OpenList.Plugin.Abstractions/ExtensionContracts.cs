namespace OpenList.Plugin.Abstractions;

public sealed record SubtitleQuery(string Title, int? Year, string Language, int? Season = null, int? Episode = null,
    string? Edition = null);
public sealed record SubtitleMatch(string Id, string Name, string Language, string Format, int Downloads = 0);
public interface ISubtitlePlugin : IOpenListPlugin
{
    Task<IReadOnlyList<SubtitleMatch>> SearchAsync(PluginInvocationContext context, SubtitleQuery query);
    Task<byte[]> DownloadAsync(PluginInvocationContext context, string candidateId);
}

public sealed record DownloadRequest(string RequestId, string Url, string StagingDirectory);
public sealed record DownloadStatus(string State, long Downloaded, long Total, string? Error = null);
public interface IDownloadPlugin : IOpenListPlugin
{
    Task<string> SubmitAsync(PluginInvocationContext context, DownloadRequest request);
    Task<DownloadStatus> GetStatusAsync(PluginInvocationContext context, string taskId);
    Task CancelAsync(PluginInvocationContext context, string taskId);
}

public sealed record PreviewRequest(string Name, Stream Content, int MaxBytes);
public sealed record PreviewContent(string ContentType, byte[] Content);
public interface IPreviewPlugin : IOpenListPlugin
{
    IReadOnlyList<string> DescribeFormats();
    Task<PreviewContent> CreatePreviewAsync(PluginInvocationContext context, PreviewRequest request);
}

public sealed record NotificationMessage(string MessageId, string Title, string Body);
public sealed record DeliveryReceipt(string DeliveryId, bool Delivered, TimeSpan? RetryAfter = null);
public interface INotificationPlugin : IOpenListPlugin
{
    Task<bool> ValidateChannelAsync(PluginInvocationContext context);
    Task<DeliveryReceipt> SendAsync(PluginInvocationContext context, NotificationMessage message);
}

public sealed record PluginEvent(Guid Id, string Type, DateTimeOffset OccurredAt, string Subject, long Revision);
public sealed record PluginAction(string Kind, string TargetProvider, string Title, string Body);
public interface IEventHandlerPlugin : IOpenListPlugin
{
    IReadOnlyList<string> Subscriptions { get; }
    Task<IReadOnlyList<PluginAction>> HandleAsync(PluginInvocationContext context, PluginEvent message);
}
