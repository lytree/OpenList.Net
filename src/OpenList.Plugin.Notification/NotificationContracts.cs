using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Notification;

/// <summary>Provider receives a bounded event summary, not user data, arbitrary URLs or credentials.</summary>
public interface INotificationPlugin : IOpenListPlugin
{
    Task<NotificationChannelValidation> ValidateChannelAsync(PluginInvocationContext context, CancellationToken ct);
    Task<NotificationReceipt> SendAsync(NotificationRequest request, PluginInvocationContext context, CancellationToken ct);
}
public enum NotificationTopic { IntakeReviewRequired, ScanCompleted, DownloadCompleted, TaskFailed }
public sealed record NotificationRequest(string MessageId, NotificationTopic Topic, int Count);
public sealed record NotificationChannelValidation(bool Valid);
public enum NotificationDelivery { Delivered, DefinitelyNotDelivered, Unknown }
/// <summary>Only DefinitelyNotDelivered permits a bounded retry. Unknown must be reconciled explicitly.</summary>
public sealed record NotificationReceipt(string MessageId, NotificationDelivery Delivery, TimeSpan? RetryAfter = null);
