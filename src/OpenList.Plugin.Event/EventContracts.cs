using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Event;

/// <summary>Handlers propose actions; the host validates and executes them separately, never blind writes or ACL changes.</summary>
public interface IEventHandlerPlugin : IOpenListPlugin
{
    Task<IReadOnlyList<EventSubscription>> SubscriptionsAsync(PluginInvocationContext context, CancellationToken ct);
    Task<EventHandlerResult> HandleAsync(PluginEvent @event, PluginInvocationContext context, CancellationToken ct);
}
public enum PluginEventType { ResourceDiscovered, IntakeReviewRequired, ScanCompleted, DownloadCompleted, MetadataReviewRequired }
public sealed record EventSubscription(PluginEventType Type, int SchemaVersion);
public sealed record PluginEvent(string EventId, PluginEventType Type, int SchemaVersion, DateTimeOffset OccurredAt,
    string? ResourceId, string? WorkId, long Revision, string CorrelationId, string? CausationId);
public enum ProposedActionKind { RequestRescan, CreateMetadataCandidate, SendNotification }
/// <summary>Scope must be the event's same authorized subject. Explicit approval precedes controlled consumer execution.</summary>
public sealed record ProposedPluginAction(ProposedActionKind Kind, string SubjectId);
public sealed record EventHandlerResult(IReadOnlyList<ProposedPluginAction> Actions);
