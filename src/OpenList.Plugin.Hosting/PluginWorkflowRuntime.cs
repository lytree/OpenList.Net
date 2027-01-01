using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Download;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;

namespace OpenList.Plugin.Hosting;

internal sealed record PluginOperationBinding(string PluginId, string ProviderId, string Version, string InstanceId, long Revision)
{
    public string Scope => PluginId.ToUpperInvariant() + ":" + ProviderId.ToUpperInvariant() + ":" + InstanceId.ToUpperInvariant();
}
/// <summary>Exact reviewed subscriber identity for one business capability. Never an authorization by itself.</summary>
public sealed record PluginDispatchBinding(string Kind,string PluginId,string ProviderId,string Version,string InstanceId,long ConfigurationRevision);
/// <summary>Exact current subscriber lifecycle snapshot. This is evidence, never authorization.</summary>
public sealed record ResourceEventProposalBinding(PluginDispatchBinding Target,string LifecycleDigest);
public enum PluginOperationState { Completed, Unknown, RetryLater, AttemptsExhausted }
public sealed record PluginOperationOutcome<T>(PluginOperationState State, T? Receipt = default,
    int Attempts = 0, DateTimeOffset? NextAttemptAt = null);

/// <summary>
/// Host-owned durable coordination. Callers must supply a previously authorized download
/// source and opaque staging grant. These operations never grant access to a library,
/// create resources, send real notifications, or execute proposed automation actions on their own.
/// </summary>
public sealed class PluginWorkflowRuntime
{
    private readonly PluginHost _host;
    private readonly PluginWorkflowJournal _journal;
    private readonly TimeProvider _time;
    private readonly PluginWorkflowMaintenanceGate? _maintenance;
    public PluginWorkflowRuntime(PluginHost host, TimeProvider? time = null)
    {
        _host = host;
        _time = time ?? TimeProvider.System;
        // Native root-fence prototype cannot authorize provider or journal use.
        if (host.Options.RequirePrototypeRootFence || host.Options.PrototypeRootFence is not null)
            throw PluginErrors.Unavailable("Prototype root lease does not authorize workflow operations.");
        _maintenance = host.Options.PrototypeWorkflowMaintenance;
        _maintenance?.BindRoot(host.Options.DataDirectory);
        _journal = new PluginWorkflowJournal(host.Options.DataDirectory, _time, _maintenance);
    }

    private PluginWorkflowMaintenanceGate.Permit? EnterWorkflow() => _maintenance?.Enter();

    private PluginDownloadProvider Downloader(string providerId) =>
        _host.TryGetDownloadProvider(providerId, out var p) ? p : throw PluginErrors.Unavailable("Download provider is disabled or unavailable.");
    private PluginNotificationProvider Notifier(string providerId) =>
        _host.TryGetNotificationProvider(providerId, out var p) ? p : throw PluginErrors.Unavailable("Notification provider is disabled or unavailable.");
    private PluginEventProvider Handler(string providerId) =>
        _host.TryGetEventProvider(providerId, out var p) ? p : throw PluginErrors.Unavailable("Event provider is disabled or unavailable.");
    private static void ValidateDownload(DownloadSubmitRequest request) =>
        ExtraPluginProvider.Require(PluginDownloadProvider.ValidSubmit(request), "Invalid download request.");

    private static void CheckExpected(PluginOperationBinding current,DownloadSubmitRequest request,PluginDownloadBinding? expected)
    {
        if(expected is null)return;
        if(current.PluginId!=expected.PluginId||current.ProviderId!=expected.ProviderId||current.Version!=expected.Version||
            current.InstanceId!=expected.InstanceId||current.Revision!=expected.ConfigurationRevision||request.OperationId!=expected.OperationId||
            PluginDownloadVault.SourceDigest(request.Source)!=expected.SourceDigest)throw PluginErrors.Conflict("Reviewed download binding changed.");
    }
    public async Task<PluginOperationOutcome<DownloadSubmission>> SubmitDownloadAsync(string providerId, string instanceId,
        DownloadSubmitRequest request, CancellationToken ct = default, PluginDownloadBinding? expected=null)
    {
        using var admitted = EnterWorkflow();
        ValidateDownload(request);
        ct.ThrowIfCancellationRequested();
        var provider = Downloader(providerId);
        var binding = provider.Binding(instanceId);
        CheckExpected(binding,request,expected);
        var claim = _journal.Claim("download-submit", binding, request.OperationId, PluginWorkflowJournal.Digest(request), 1, permit:admitted);
        if (!claim.Acquired) return claim.Row.ToOutcome<DownloadSubmission>();
        try
        {
            var result = await provider.SubmitAsync(instanceId, request, ct, binding.Revision);
            return _journal.Complete(claim.Row, result, admitted).ToOutcome<DownloadSubmission>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Acceptance may have reached the provider. Preserve the prior claim.
            throw;
        }
        catch (PluginException) { return claim.Row.ToOutcome<DownloadSubmission>(); }
    }

    /// <summary>After restart, reconcile the same request by its original idempotency key, never by re-submitting.</summary>
    public async Task<DownloadStatus> RecoverDownloadAsync(string providerId, string instanceId,
        DownloadSubmitRequest request, CancellationToken ct = default, PluginDownloadBinding? expected=null)
    {
        using var admitted = EnterWorkflow();
        ValidateDownload(request);
        var provider = Downloader(providerId);
        var binding = provider.Binding(instanceId);
        CheckExpected(binding,request,expected);
        var row = _journal.RequireRecord("download-submit", binding, request.OperationId, PluginWorkflowJournal.Digest(request), admitted);
        var receipt = row.ToOutcome<DownloadSubmission>().Receipt;
        var current = await provider.GetStatusAsync(instanceId, new(request.OperationId, receipt?.ExternalTaskId), ct, binding.Revision);
        // Unknown/NotFound alone is not proof that a submission never happened.
        if (receipt is null && current.ExternalTaskId is not null &&
            current.State is not (DownloadState.Unknown or DownloadState.NotFound))
            _journal.Complete(row, new DownloadSubmission(request.OperationId, current.ExternalTaskId), admitted);
        return current;
    }

    public async Task<PluginOperationOutcome<DownloadStatus>> CancelDownloadAsync(string providerId, string instanceId,
        DownloadSubmitRequest request, string cancellationId, CancellationToken ct = default, PluginDownloadBinding? expected=null)
    {
        using var admitted = EnterWorkflow();
        ValidateDownload(request);
        ExtraPluginProvider.Require(ExtraPluginProvider.Token(cancellationId), "Invalid cancellation identifier.");
        ct.ThrowIfCancellationRequested();
        var provider = Downloader(providerId);
        var binding = provider.Binding(instanceId);
        CheckExpected(binding,request,expected);
        var original = _journal.RequireRecord("download-submit", binding, request.OperationId, PluginWorkflowJournal.Digest(request), admitted);
        var submission = original.ToOutcome<DownloadSubmission>().Receipt ??
            throw PluginErrors.Conflict("Reconcile the submitted download before cancellation.");
        // Exactly one cancellation operation per download. A new request ID may not
        // bypass an unknown prior attempt; query again before manual reconciliation.
        var digest = PluginWorkflowJournal.Digest(new { cancellationId, Submission = submission });
        var claim = _journal.Claim("download-cancel", binding, request.OperationId, digest, 1, permit:admitted);
        if (!claim.Acquired) return claim.Row.ToOutcome<DownloadStatus>();
        try
        {
            var result = await provider.CancelAsync(instanceId, new(submission.OperationId, submission.ExternalTaskId), ct, binding.Revision);
            if (result.State == DownloadState.Unknown) return claim.Row.ToOutcome<DownloadStatus>();
            return _journal.Complete(claim.Row, result, admitted).ToOutcome<DownloadStatus>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PluginException) { return claim.Row.ToOutcome<DownloadStatus>(); }
    }

    public async Task<Stream> OpenDownloadArtifactAsync(string providerId, string instanceId, DownloadSubmitRequest request,
        DownloadArtifact artifact, long offset = 0, long? length = null, CancellationToken ct = default, PluginDownloadBinding? expected=null)
    {
        using var admitted = EnterWorkflow();
        ValidateDownload(request);
        var provider = Downloader(providerId);
        var binding = provider.Binding(instanceId);
        CheckExpected(binding,request,expected);
        var original = _journal.RequireRecord("download-submit", binding, request.OperationId, PluginWorkflowJournal.Digest(request), admitted);
        var receipt = original.ToOutcome<DownloadSubmission>().Receipt ??
            throw PluginErrors.Conflict("Reconcile the submitted download before fetching artifacts.");
        return await provider.OpenFetchAsync(instanceId, new(new(receipt.OperationId, receipt.ExternalTaskId), artifact, offset, length), ct, binding.Revision);
    }

    /// <summary>Verify the entire staged artifact against its declared SHA-256 before a controlled importer may consider it.</summary>
    public async Task VerifyDownloadArtifactAsync(string providerId,string instanceId,DownloadSubmitRequest request,
        DownloadArtifact artifact,CancellationToken ct=default, PluginDownloadBinding? expected=null)
    {
        ExtraPluginProvider.Require(artifact.Sha256 is {Length:64} && artifact.Sha256.All(char.IsAsciiHexDigit),"A full SHA-256 is required for verified intake.");
        await using var stream=await OpenDownloadArtifactAsync(providerId,instanceId,request,artifact,0,null,ct,expected);
        var digest=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct));
        if(!string.Equals(digest,artifact.Sha256,StringComparison.OrdinalIgnoreCase))
            throw PluginErrors.Conflict("Staged download digest does not match the reviewed artifact.");
    }
    private static PluginDispatchBinding Reviewed(string kind,PluginOperationBinding b)=>new(kind,b.PluginId,b.ProviderId,b.Version,b.InstanceId,b.Revision);
    public PluginDispatchBinding CaptureNotificationBinding(string providerId,string instanceId)
    {
        using var admitted = EnterWorkflow();
        return Reviewed("notification",Notifier(providerId).Binding(instanceId));
    }
    public PluginDispatchBinding CaptureEventBinding(string providerId,string instanceId)
    {
        using var admitted = EnterWorkflow();
        return Reviewed("event",Handler(providerId).Binding(instanceId));
    }
    private static void CheckReviewed(string kind,PluginOperationBinding current,PluginDispatchBinding? expected)
    {
        if(expected is not null&&Reviewed(kind,current)!=expected)
            throw PluginErrors.Conflict("Reviewed subscriber version, instance or settings changed.");
    }

    public PluginOperationOutcome<NotificationReceipt> ReadReviewedNotification(NotificationRequest request,PluginDispatchBinding expected)
    {
        using var admitted = EnterWorkflow();
        ExtraPluginProvider.Require(PluginNotificationProvider.ValidMessage(request),"Invalid notification request.");
        var binding=Notifier(expected.ProviderId).Binding(expected.InstanceId);CheckReviewed("notification",binding,expected);
        return _journal.RequireRecord("notification",binding,request.MessageId,PluginWorkflowJournal.Digest(request),admitted).ToOutcome<NotificationReceipt>();
    }
    public PluginOperationOutcome<EventHandlerResult> ReadReviewedEvent(string eventId,PluginDispatchBinding expected)
    {
        using var admitted = EnterWorkflow();
        var evt=_journal.FindEvent(eventId, admitted)??throw PluginErrors.NotFound("Event does not exist.");
        var binding=Handler(expected.ProviderId).Binding(expected.InstanceId);CheckReviewed("event",binding,expected);
        return _journal.RequireRecord("event-delivery",binding,eventId,PluginWorkflowJournal.Digest(evt),admitted).ToOutcome<EventHandlerResult>();
    }
    public async Task<PluginOperationOutcome<NotificationReceipt>> DeliverNotificationAsync(string providerId, string instanceId,
        NotificationRequest request, CancellationToken ct = default, PluginDispatchBinding? expected = null, bool retryOnly=false,Func<CancellationToken,Task<bool>>? retryAuthorization=null)
    {
        using var admitted = EnterWorkflow();
        ExtraPluginProvider.Require(PluginNotificationProvider.ValidMessage(request), "Invalid notification request.");
        ct.ThrowIfCancellationRequested();
        var provider = Notifier(providerId);
        var binding = provider.Binding(instanceId);
        CheckReviewed("notification",binding,expected);
        if(retryOnly&&(expected is null||retryAuthorization is null))throw PluginErrors.InvalidRequest("Retry requires original reviewed binding.");
        var claim = _journal.Claim("notification", binding, request.MessageId, PluginWorkflowJournal.Digest(request), 3,retryOnly,admitted);
        if (!claim.Acquired) return claim.Row.ToOutcome<NotificationReceipt>();
        try
        {
            if(retryOnly&&!await retryAuthorization!(ct))return claim.Row.ToOutcome<NotificationReceipt>();
            var receipt = await provider.SendAsync(instanceId, request, ct, binding.Revision);
            return receipt.Delivery switch
            {
                NotificationDelivery.Delivered => _journal.Complete(claim.Row, receipt, admitted).ToOutcome<NotificationReceipt>(),
                NotificationDelivery.DefinitelyNotDelivered => _journal.PlanRetry(claim.Row, receipt, Delay(claim.Row.Attempts, receipt.RetryAfter), admitted).ToOutcome<NotificationReceipt>(),
                _ => claim.Row.ToOutcome<NotificationReceipt>()
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PluginException) { return claim.Row.ToOutcome<NotificationReceipt>(); }
    }

    private static TimeSpan Delay(int attempts, TimeSpan? min)
    {
        var backoff = TimeSpan.FromSeconds(Math.Pow(2, attempts));
        return min is { } specified && specified > backoff ? specified : backoff;
    }

    /// <summary>Persist a business event after its owning transaction has committed.</summary>
    public PluginEvent RecordEvent(PluginEvent @event)
    {
        using var admitted = EnterWorkflow();
        return _journal.RecordEvent(@event, admitted);
    }
    public PluginEvent? FindEvent(string eventId)
    {
        using var admitted = EnterWorkflow();
        return _journal.FindEvent(eventId, admitted);
    }
    public IReadOnlyList<PluginEvent> ListEvents(int limit = 100)
    {
        using var admitted = EnterWorkflow();
        return _journal.ListEvents(limit, admitted);
    }

    private static bool Sha256Text(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit);
    private static string? ResourceEventLifecycleDigest(PluginStateDocument state,PluginDispatchBinding target)
    {
        if(state.PendingInstall is not null||state.PendingRemovals.Contains(target.PluginId)||
            state.Plugins.TryGetValue(target.PluginId,out var entry)&&(!entry.Enabled||entry.PendingVersion is not null||
                entry.ActiveVersion!=null&&entry.ActiveVersion!=target.Version||entry.DesiredVersion!=null&&entry.DesiredVersion!=target.Version))return null;
        // Include the target state revision/time and all lifecycle receipts. Any observed
        // mutation is conservatively a different review, including changes to other plugins.
        return PluginWorkflowJournal.Digest(new{state.SchemaVersion,
            Receipts=state.LifecycleReceipts.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>new{x.Key,x.Value.Fingerprint,x.Value.ResultJson}).ToArray(),
            Entries=state.Plugins.OrderBy(x=>x.Key,StringComparer.Ordinal).Select(x=>new{x.Key,x.Value.Enabled,x.Value.DesiredVersion,x.Value.ActiveVersion,x.Value.PendingVersion,x.Value.PreviousVersion,x.Value.UpdatedAt}).ToArray(),
            Removals=state.PendingRemovals.OrderBy(x=>x,StringComparer.Ordinal).ToArray()});
    }
    public ResourceEventProposalBinding CaptureResourceEventProposalBinding(string providerId,string instanceId)
    {
        using var admitted = EnterWorkflow();
        var target=Reviewed("event",Handler(providerId).Binding(instanceId));
        var digest=ResourceEventLifecycleDigest(_host.StateStore.Load(),target)??throw PluginErrors.Conflict("Subscriber lifecycle is unavailable.");
        return new(target,digest);
    }
    private static void ValidateResourceProposal(PluginEvent evt,ResourceEventProposalBinding expected,string approvalDigest)
    {
        ExtraPluginProvider.Require(evt.Type==PluginEventType.ResourceDiscovered&&evt.Revision>0&&evt.CausationId is null&&evt.CorrelationId==evt.EventId&&
            ExtraPluginProvider.Token(evt.ResourceId)&&ExtraPluginProvider.Token(evt.WorkId)&&expected.Target.Kind=="event"&&
            Sha256Text(expected.LifecycleDigest)&&Sha256Text(approvalDigest),"Resource proposal review evidence is incomplete.");
    }
    private static string ResourceProposalDigest(PluginEvent evt,ResourceEventProposalBinding expected,string approvalDigest)
        =>PluginWorkflowJournal.Digest(new{kind="resource-event-proposal-once-v1",evt,expected,approvalDigest});
    private static PluginOperationOutcome<EventHandlerResult> CheckedOnceOutcome(WorkflowRow row,PluginEvent evt)
    {
        if(row.MaxAttempts!=1||row.Attempts!=1||row.Status is not(JournalStatus.Completed or JournalStatus.Unknown)||
            row.Status==JournalStatus.Unknown&&row.ReceiptJson is not null)throw PluginErrors.Conflict("Invalid one-shot proposal history.");
        var result=row.ToOutcome<EventHandlerResult>();
        if(row.Status==JournalStatus.Completed&&!(result.Receipt?.Actions is {Count:<=8} actions&&actions.All(a=>a is not null&&
            Enum.IsDefined(a.Kind)&&ExtraPluginProvider.Token(a.SubjectId)&&(a.SubjectId==evt.ResourceId||a.SubjectId==evt.WorkId))&&actions.Distinct().Count()==actions.Count))
            throw PluginErrors.Conflict("Invalid historical proposal subjects.");
        return result;
    }
    /// <summary>Read only an exact already-recorded one-shot attempt. This cannot
    /// claim or rebind a journal entry and does not require the provider to be live.</summary>
    public PluginOperationOutcome<EventHandlerResult> ReadResourceEventProposalOnce(string eventId,ResourceEventProposalBinding expected,string approvalDigest)
    {
        using var admitted = EnterWorkflow();
        var evt=_journal.FindEvent(eventId, admitted)??throw PluginErrors.NotFound("Resource event does not exist.");
        ValidateResourceProposal(evt,expected,approvalDigest);
        var target=expected.Target;
        var binding=new PluginOperationBinding(target.PluginId,target.ProviderId,target.Version,target.InstanceId,target.ConfigurationRevision);
        return CheckedOnceOutcome(_journal.RequireRecord("event-delivery",binding,eventId,ResourceProposalDigest(evt,expected,approvalDigest),admitted),evt);
    }
    /// <summary>One-shot proposal computation. The caller must supply a distinct
    /// durable human intent digest and current authority callback; neither SDK nor
    /// journal authenticates application principals. No action is executed.</summary>
    public async Task<PluginOperationOutcome<EventHandlerResult>> DeliverResourceEventProposalOnceAsync(string eventId,
        ResourceEventProposalBinding expected,string approvalDigest,Func<CancellationToken,Task<bool>> authorize,CancellationToken ct=default)
    {
        using var admitted = EnterWorkflow();
        ArgumentNullException.ThrowIfNull(authorize);ct.ThrowIfCancellationRequested();
        var evt=_journal.FindEvent(eventId, admitted)??throw PluginErrors.NotFound("Resource event does not exist.");
        ValidateResourceProposal(evt,expected,approvalDigest);
        var provider=Handler(expected.Target.ProviderId);
        var binding=provider.Binding(expected.Target.InstanceId);
        CheckReviewed("event",binding,expected.Target);
        var claim=_journal.Claim("event-delivery",binding,eventId,ResourceProposalDigest(evt,expected,approvalDigest),1,permit:admitted);
        // Same operation key as legacy event delivery, but a distinct digest and one
        // attempt policy; old SDK calls cannot replay/retry a reviewed operation.
        if(!claim.Acquired)return CheckedOnceOutcome(claim.Row,evt);
        try
        {
            if(!await authorize(ct))return CheckedOnceOutcome(claim.Row,evt);
            var result=await provider.HandleReviewedOnceAsync(binding.InstanceId,evt,binding.Revision,
                state=>ResourceEventLifecycleDigest(state,expected.Target)==expected.LifecycleDigest,authorize,ct);
            return CheckedOnceOutcome(_journal.Complete(claim.Row,result,admitted),evt);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return CheckedOnceOutcome(claim.Row,evt);}
        // No RetryLater branch, even if plugin reports retriable pure computation.
    }
    /// <summary>Durable delivery to one subscriber. Actions are merely proposals in its receipt, not executed here.</summary>
    public async Task<PluginOperationOutcome<EventHandlerResult>> DeliverEventAsync(string providerId, string instanceId,
        string eventId, CancellationToken ct = default, PluginDispatchBinding? expected = null, bool retryOnly=false,Func<CancellationToken,Task<bool>>? retryAuthorization=null)
    {
        using var admitted = EnterWorkflow();
        ct.ThrowIfCancellationRequested();
        var @event = _journal.FindEvent(eventId, admitted) ?? throw PluginErrors.NotFound("Event does not exist.");
        var provider = Handler(providerId);
        var binding = provider.Binding(instanceId);
        CheckReviewed("event",binding,expected);
        if(retryOnly&&(expected is null||retryAuthorization is null))throw PluginErrors.InvalidRequest("Retry requires original reviewed binding.");
        var claim = _journal.Claim("event-delivery", binding, @event.EventId, PluginWorkflowJournal.Digest(@event), 3,retryOnly,admitted);
        if (!claim.Acquired) return claim.Row.ToOutcome<EventHandlerResult>();
        try
        {
            if(retryOnly&&!await retryAuthorization!(ct))return claim.Row.ToOutcome<EventHandlerResult>();
            var result = await provider.HandleAsync(instanceId, @event, ct, binding.Revision);
            return _journal.Complete(claim.Row, result, admitted).ToOutcome<EventHandlerResult>();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (PluginException ex) when (ex.Retryable && admitted?.JournalIsUncertain != true)
        {
            // Handler contract is pure action proposals. Only declared retryable
            // failures are scheduled; unknown/cancelled attempts stay unresolved.
            return _journal.PlanRetry<EventHandlerResult>(claim.Row, null, Delay(claim.Row.Attempts, ex.RetryAfter), admitted).ToOutcome<EventHandlerResult>();
        }
        catch (PluginException) { return claim.Row.ToOutcome<EventHandlerResult>(); }
    }
}

internal enum JournalStatus { Unknown, Completed, RetryLater, AttemptsExhausted }
internal sealed record WorkflowRow(string Kind, PluginOperationBinding Binding, string Id, string Digest,
    int MaxAttempts, int Attempts, string AttemptId, JournalStatus Status, DateTimeOffset UpdatedAt,
    DateTimeOffset? NextAttemptAt = null, string? ReceiptJson = null)
{
    public PluginOperationOutcome<T> ToOutcome<T>()
    {
        T? receipt = default;
        try
        {
            if (ReceiptJson is not null)
                receipt = JsonSerializer.Deserialize<T>(ReceiptJson) ?? throw new JsonException("Missing receipt.");
        }
        catch (JsonException) { throw PluginErrors.Unavailable("Durable plugin receipt is invalid."); }
        return new(Status switch { JournalStatus.Completed => PluginOperationState.Completed, JournalStatus.Unknown => PluginOperationState.Unknown, JournalStatus.RetryLater => PluginOperationState.RetryLater, _ => PluginOperationState.AttemptsExhausted }, receipt, Attempts, NextAttemptAt);
    }
}
internal sealed record WorkflowClaim(WorkflowRow Row, bool Acquired);
internal sealed record StoredPluginEvent(PluginEvent Event, string Digest, int Depth);

/// <summary>
/// One durable record per key, write-to-new-and-rename, disk flush before replacing.
/// A separate cross-process file lock serializes journal transitions, never external calls.
/// Unknown claims are never silently evicted or re-issued. Records contain digests and
/// typed receipts only (not download URLs, plugin exceptions, free text or credentials).
/// </summary>
internal sealed class PluginWorkflowJournal(string dataDirectory, TimeProvider time,
    PluginWorkflowMaintenanceGate? maintenance = null)
{
    private const int MaxRecords = 50000, MaxRecordBytes = 1024 * 1024;
    private readonly string _root = JournalRoot(dataDirectory, maintenance);
    private static string JournalRoot(string dataDirectory,PluginWorkflowMaintenanceGate? maintenance)
    {
        maintenance?.BindRoot(dataDirectory);
        return Path.GetFullPath(Path.Combine(dataDirectory, "workflow-journal"));
    }
    internal static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    private string OperationPath(string kind, PluginOperationBinding binding, string id) =>
        Path.Combine(_root, "operations", HashKey(kind + "\n" + binding.Scope + "\n" + id) + ".json");
    private string EventPath(string id) => Path.Combine(_root, "events", HashKey(id) + ".json");

    private static void RequireDirectory(string dir)
    {
        Directory.CreateDirectory(dir);
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            throw PluginErrors.Unavailable("Plugin journal path is not trusted.");
    }
    private void RequirePermit(PluginWorkflowMaintenanceGate.Permit? permit)
    {
        if (maintenance is null && permit is not null)
            throw new PluginException(PluginErrorKind.TemporarilyUnavailable, "Workflow journal is not enrolled in this gate.", retryable: false);
        maintenance?.Require(permit);
    }
    private IDisposable Gate(PluginWorkflowMaintenanceGate.Permit? permit)
    {
        RequirePermit(permit);
        try
        {
            var gate = GateCore();
            return permit is null ? gate : new JournalDiskLease(gate, permit);
        }
        catch
        {
            // Even a nominal read can create directories or the lock file;
            // failure after this boundary cannot be declared settled.
            permit?.JournalUncertain();
            throw;
        }
    }

    private sealed class JournalDiskLease(FileStream gate, PluginWorkflowMaintenanceGate.Permit permit) : IDisposable
    {
        public void Dispose()
        {
            try { gate.Dispose(); }
            catch { permit.JournalUncertain(); throw; }
        }
    }
    private FileStream GateCore()
    {
        RequireDirectory(_root);
        RequireDirectory(Path.Combine(_root, "operations"));
        RequireDirectory(Path.Combine(_root, "events"));
        var path = Path.Combine(_root, "journal.lock");
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw PluginErrors.Unavailable("Plugin journal lock is not trusted.");
        for (var i = 0; i < 100; i++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (i < 99) { Thread.Sleep(20); }
            catch (IOException) { break; }
            catch (UnauthorizedAccessException) { break; }
        }
        throw PluginErrors.Unavailable("Plugin journal is busy.");
    }

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxRecordBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new JsonException("Invalid journal record.");
            return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? throw new JsonException("Invalid journal record.");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        { throw PluginErrors.Unavailable("Plugin journal record is unreadable; original record retained."); }
    }

    private static void Write<T>(string path, T doc, PluginWorkflowMaintenanceGate.Permit? permit)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        if (bytes.Length > MaxRecordBytes) throw PluginErrors.InvalidRequest("Plugin journal record exceeds limit.");
        if (!File.Exists(path) && Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.json").Take(MaxRecords).Count() >= MaxRecords)
            throw PluginErrors.Unavailable("Plugin journal capacity reached; no previous receipts are evicted.");
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var writer = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16384, FileOptions.WriteThrough))
            {
                writer.Write(bytes);
                writer.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            permit?.JournalUncertain();
            if (permit is not null) throw new PluginException(PluginErrorKind.TemporarilyUnavailable,
                "Prototype journal commit is uncertain.", retryable: false);
            throw PluginErrors.Unavailable("Plugin journal record could not be committed.");
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (IOException) { permit?.JournalUncertain(); }
                catch (UnauthorizedAccessException) { permit?.JournalUncertain(); }
            }
        }
    }

    private static WorkflowRow? ReadRow(string path, string kind, PluginOperationBinding binding, string id, string digest)
    {
        var row = Read<WorkflowRow>(path);
        if (row is null) return null;
        if (row.Kind != kind || row.Id != id || row.Digest != digest || row.Binding != binding)
            throw PluginErrors.Conflict("Plugin operation identity, request, version or configuration changed.");
        if (row.MaxAttempts is < 1 or > 3 || row.Attempts < 1 || row.Attempts > row.MaxAttempts ||
            !Guid.TryParseExact(row.AttemptId, "N", out _) || !Enum.IsDefined(row.Status) ||
            row.Status == JournalStatus.Completed && string.IsNullOrEmpty(row.ReceiptJson) ||
            row.Status == JournalStatus.RetryLater && row.NextAttemptAt is null ||
            row.Status != JournalStatus.RetryLater && row.NextAttemptAt is not null)
            throw PluginErrors.Unavailable("Durable plugin operation is invalid.");
        return row;
    }

    internal WorkflowClaim Claim(string kind, PluginOperationBinding binding, string id, string digest, int attempts,bool retryOnly=false, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        using var gate = Gate(permit);
        var path = OperationPath(kind, binding, id);
        var previous = ReadRow(path, kind, binding, id, digest);
        if(retryOnly&&previous is null)throw PluginErrors.NotFound("No durably attempted delivery; automatic first attempt prohibited.");
        if(retryOnly&&previous?.Status==JournalStatus.RetryLater && (previous.Attempts>=previous.MaxAttempts||
            (kind=="notification"&&(previous.ToOutcome<NotificationReceipt>().Receipt is not {Delivery:NotificationDelivery.DefinitelyNotDelivered} receipt||receipt.MessageId!=id))||
            (kind=="event-delivery"&&previous.ReceiptJson is not null)))throw PluginErrors.Conflict("No verified retryable original attempt.");
        if (previous is not null && (previous.MaxAttempts != attempts))
            throw PluginErrors.Conflict("Plugin attempt policy changed.");
        var now = time.GetUtcNow();
        if (previous is not null && (previous.Status != JournalStatus.RetryLater || previous.NextAttemptAt > now))
            return new(previous, false);
        if(kind=="notification") CheckNotificationFrequency(binding,now);
        var row = new WorkflowRow(kind, binding, id, digest, attempts, previous is null ? 1 : previous.Attempts + 1,
            Guid.NewGuid().ToString("N"), JournalStatus.Unknown, now);
        if (row.Attempts > attempts) throw PluginErrors.Unavailable("Plugin attempts exhausted.");
        Write(path, row, permit);
        return new(row, true);
    }

    private void CheckNotificationFrequency(PluginOperationBinding binding,DateTimeOffset now)
    {
        // Replays do not enter this check. Counting durable attempts before admission
        // prevents a caller from bypassing the ceiling with ever-changing message IDs.
        var window=now-TimeSpan.FromMinutes(1);
        var count=0;
        foreach(var path in Directory.EnumerateFiles(Path.Combine(_root,"operations"),"*.json"))
        {
            var row=Read<WorkflowRow>(path) ?? throw PluginErrors.Unavailable("Plugin operation record disappeared.");
            if(row.Binding is null)throw PluginErrors.Unavailable("Plugin operation record is invalid.");
            if(row.Kind=="notification" && row.Binding.Scope==binding.Scope && row.UpdatedAt>=window && (count+=row.Attempts)>=30)
                throw new PluginException(PluginErrorKind.RateLimited,"Plugin notification frequency exceeds permitted ceiling.",retryable:true,retryAfter:TimeSpan.FromMinutes(1));
        }
    }

    internal WorkflowRow RequireRecord(string kind, PluginOperationBinding binding, string id, string digest, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        using var gate = Gate(permit);
        return ReadRow(OperationPath(kind, binding, id), kind, binding, id, digest) ??
            throw PluginErrors.NotFound("Plugin operation was not recorded.");
    }
    internal WorkflowRow Complete<T>(WorkflowRow attempt, T result, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        RequirePermit(permit);
        try
        {
            using var gate = Gate(permit);
            var path = OperationPath(attempt.Kind, attempt.Binding, attempt.Id);
            var current = ReadRow(path, attempt.Kind, attempt.Binding, attempt.Id, attempt.Digest)
                ?? throw PluginErrors.Unavailable("Plugin operation record disappeared.");
            var receipt = JsonSerializer.Serialize(result);
            if (current.Status == JournalStatus.Completed && current.ReceiptJson == receipt) return current;
            if (current.Status != JournalStatus.Unknown || current.AttemptId != attempt.AttemptId)
                throw PluginErrors.Conflict("Plugin operation receipt conflicts with a recorded attempt.");
            var finished = current with { Status = JournalStatus.Completed, UpdatedAt = time.GetUtcNow(), ReceiptJson = receipt };
            Write(path, finished, permit);
            return finished;
        }
        catch { permit?.JournalUncertain(); throw; }
    }

    internal WorkflowRow PlanRetry<T>(WorkflowRow attempt, T? receipt, TimeSpan delay, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        RequirePermit(permit);
        try
        {
            using var gate = Gate(permit);
            var path = OperationPath(attempt.Kind, attempt.Binding, attempt.Id);
            var current = ReadRow(path, attempt.Kind, attempt.Binding, attempt.Id, attempt.Digest)
                ?? throw PluginErrors.Unavailable("Plugin operation record disappeared.");
            if (current.Status != JournalStatus.Unknown || current.AttemptId != attempt.AttemptId)
                throw PluginErrors.Conflict("Plugin retry conflicted with a recorded attempt.");
            var now = time.GetUtcNow();
            var exhausted = current.Attempts >= current.MaxAttempts;
            var next = current with { Status = exhausted ? JournalStatus.AttemptsExhausted : JournalStatus.RetryLater,
                UpdatedAt = now, NextAttemptAt = exhausted ? null : now + delay,
                ReceiptJson = receipt is null ? null : JsonSerializer.Serialize(receipt) };
            Write(path, next, permit);
            return next;
        }
        catch { permit?.JournalUncertain(); throw; }
    }

    private StoredPluginEvent? ReadEvent(string id)
    {
        var row = Read<StoredPluginEvent>(EventPath(id));
        if (row is not null && (row.Event is null || row.Event.EventId != id || !PluginEventProvider.ValidEvent(row.Event) ||
            row.Digest != Digest(row.Event) || row.Depth is < 0 or > 8))
            throw PluginErrors.Unavailable("Plugin event record is invalid.");
        return row;
    }

    internal PluginEvent RecordEvent(PluginEvent @event, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        ExtraPluginProvider.Require(PluginEventProvider.ValidEvent(@event), "Invalid event envelope.");
        using var gate = Gate(permit);
        var digest = Digest(@event);
        var previous = ReadEvent(@event.EventId);
        if (previous is not null)
        {
            if (previous.Digest != digest) throw PluginErrors.Conflict("Event identity was reused with different content.");
            return previous.Event;
        }
        var depth = 0;
        var cursor = @event.CausationId;
        var seen = new HashSet<string>(StringComparer.Ordinal) { @event.EventId };
        while (cursor is not null)
        {
            if (!seen.Add(cursor) || ++depth > 8) throw PluginErrors.Conflict("Automation causation cycle or depth limit.");
            var parent = ReadEvent(cursor) ?? throw PluginErrors.Conflict("Automation causation is not durable.");
            if (parent.Event.CorrelationId != @event.CorrelationId || parent.Event.OccurredAt > @event.OccurredAt ||
                parent.Event.Type == @event.Type && parent.Event.ResourceId == @event.ResourceId &&
                parent.Event.WorkId == @event.WorkId && parent.Event.Revision == @event.Revision)
                throw PluginErrors.Conflict("Automation causation does not match, or repeats the same action subject.");
            cursor = parent.Event.CausationId;
        }
        Write(EventPath(@event.EventId), new StoredPluginEvent(@event, digest, depth), permit);
        return @event;
    }

    internal PluginEvent? FindEvent(string id, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        ExtraPluginProvider.Require(ExtraPluginProvider.Token(id), "Invalid event identity.");
        using var gate = Gate(permit);
        return ReadEvent(id)?.Event;
    }

    internal IReadOnlyList<PluginEvent> ListEvents(int limit, PluginWorkflowMaintenanceGate.Permit? permit=null)
    {
        ExtraPluginProvider.Require(limit is > 0 and <= 500, "Invalid event page limit.");
        using var gate = Gate(permit);
        var rows = Directory.EnumerateFiles(Path.Combine(_root, "events"), "*.json")
            .Select(p => Read<StoredPluginEvent>(p) ?? throw PluginErrors.Unavailable("Plugin event record disappeared."))
            .Select(x => x.Event is null ? throw PluginErrors.Unavailable("Plugin event record invalid.") : ReadEvent(x.Event.EventId)?.Event ?? throw PluginErrors.Unavailable("Plugin event record disappeared."));
        return rows.OrderBy(e => e.OccurredAt).ThenBy(e => e.EventId, StringComparer.Ordinal).Take(limit).ToArray();
    }
}
