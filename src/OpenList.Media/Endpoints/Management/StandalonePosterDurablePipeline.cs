using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

internal sealed record StandalonePosterPendingSummary(Guid OperationId, Guid RequestId, string CanonicalSha256, string SourceSha256);

internal sealed partial class StandalonePosterPipeline
{
    private static readonly object IntentMarker = new();
    private static readonly object CanonicalMarker = new();

    // Issued only after own preview approval/consumption. An internal caller
    // or synthetic transport cannot produce the private marker, even if it
    // copied a complete scope and descriptor. This is not a route token.
    internal sealed class PreparedPosterIntent(object issued, StandalonePosterIntentBinding binding, TimeProvider issuedClock,
        DateTimeOffset previewExpires, long previewStart, DateTimeOffset operationExpires, long operationStart)
    {
        private int consumed;
        internal StandalonePosterIntentBinding Binding { get; } = binding;
        internal bool Alive(TimeProvider clock)
        {
            if (!ReferenceEquals(issued, IntentMarker) || !ReferenceEquals(clock, issuedClock)) return false;
            var now = clock.GetTimestamp(); var utc = clock.GetUtcNow();
            return utc < previewExpires && utc < operationExpires && now >= previewStart && now >= operationStart &&
                clock.GetElapsedTime(previewStart, now) < Lifetime && clock.GetElapsedTime(operationStart, now) < OperationBudget;
        }
        internal TimeSpan Remaining(TimeProvider clock)
        {
            if (!ReferenceEquals(issued, IntentMarker) || !ReferenceEquals(clock, issuedClock)) return TimeSpan.Zero;
            var now = clock.GetTimestamp(); var utc = clock.GetUtcNow();
            if (now < previewStart || now < operationStart) return TimeSpan.Zero;
            return new[] { previewExpires - utc, operationExpires - utc, Lifetime - clock.GetElapsedTime(previewStart, now),
                OperationBudget - clock.GetElapsedTime(operationStart, now) }.Min();
        }
        internal bool TryConsumeForIntent(TimeProvider clock) => Alive(clock) && Interlocked.Exchange(ref consumed, 1) == 0;
    }

    // Not a durable receipt or asset permission. B1.2c must separately
    // validate and consume this private proof in an exact write transaction.
    internal sealed class PreparedCanonical(object marker, PreparedPosterIntent issued, StandalonePosterEvent pending, Candidate candidate)
    {
        private int consumed;
        internal PreparedPosterIntent Intent { get; } = issued;
        internal StandalonePosterEvent Pending { get; } = pending;
        internal Candidate Candidate { get; } = candidate;
        internal bool Issued => ReferenceEquals(marker, CanonicalMarker);
        internal bool Alive(TimeProvider clock) => Issued && Intent.Alive(clock);
        internal bool TryConsumeForWrite(TimeProvider clock) => Alive(clock) && Interlocked.Exchange(ref consumed, 1) == 0;
    }

    internal async Task<StandalonePosterPendingSummary?> ConfirmWithDurableIntentAsync(Preview preview, StandalonePosterApproval approval,
        Guid requestId, StandalonePosterIntentJournal journal, CancellationToken ct = default)
    {
        var verified = await ConfirmDurableCoreAsync(preview, approval, requestId, journal, null, ct);
        return verified is { Issued: true }
            ? new(verified.Pending.OperationId, verified.Pending.RequestId, verified.Candidate.CanonicalSha256, verified.Candidate.SourceSha256)
            : null;
    }

    internal async Task<StandalonePosterAppliedSummary?> ConfirmAndApplyIsolatedAsync(Preview preview, StandalonePosterApproval approval,
        Guid requestId, StandalonePosterIntentJournal journal, StandalonePosterAtomicApply writer, CancellationToken ct = default)
    {
        var verified = await ConfirmDurableCoreAsync(preview, approval, requestId, journal, writer, ct);
        return verified == null ? null : await writer.ApplyAsync(verified, ct);
    }

    private async Task<PreparedCanonical?> ConfirmDurableCoreAsync(Preview preview, StandalonePosterApproval approval,
        Guid requestId, StandalonePosterIntentJournal journal, StandalonePosterAtomicApply? writer, CancellationToken ct)
    {
        if (!preview.BelongsTo(marker) || !preview.TryConsume()) return null;
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || !journal.EnabledFor(runtime) || writer != null && !writer.EnabledFor(runtime) || requestId == Guid.Empty || !approval.Approved ||
            approval.Kind != "poster" || approval.PreviewNonce != preview.Nonce || approval.DescriptorId != preview.Descriptor.Id ||
            !Alive(preview.StartStamp, preview.ExpiresAt, Lifetime) || !await serial.WaitAsync(0, ct)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(OperationBudget);
        var cancel = timeout.Token;
        var start = clock.GetTimestamp(); var expires = clock.GetUtcNow() + OperationBudget;
        try
        {
            var stamp = preview.Authority;
            var binding = new StandalonePosterIntentBinding(Guid.NewGuid(), requestId, stamp, preview.Descriptor, approval, preview.Nonce);
            var issued = new PreparedPosterIntent(IntentMarker, binding, clock, preview.ExpiresAt, preview.StartStamp, expires, start);
            if (!issued.Alive(clock) || !await StillCurrent(stamp, cancel) || !issued.Alive(clock)) return null;
            if (writer != null && (!await writer.PreflightAsync(stamp, cancel) || !issued.Alive(clock))) return null;
            // No confirm-phase transport before successful durable intent.
            // Unknown commit/uniqueness/collision returns null, never retries.
            var pending = await journal.BeginAsync(issued, cancel);
            async Task<bool> PendingAsync() => pending != null && issued.Alive(clock) &&
                await StillCurrent(stamp, cancel) && await journal.IsPendingAsync(binding, pending, cancel) && issued.Alive(clock);
            if (!await PendingAsync()) return null;
            if (writer != null && (!await writer.PreflightAsync(stamp, cancel) || !await PendingAsync())) return null;
            var query = Query(stamp);
            var fresh = await transport.DescribeAsync(query, cancel);
            if (!Exact(fresh, query) || fresh != preview.Descriptor || !await PendingAsync()) return null;
            if (writer != null && (!await writer.PreflightAsync(stamp, cancel) || !await PendingAsync())) return null;
            cancel.ThrowIfCancellationRequested();
            var incoming = await transport.FetchSyntheticAsync(fresh!, cancel);
            if (!issued.Alive(clock) || incoming == null || incoming.Descriptor != fresh || incoming.ContentType != "image/png" ||
                !Digest(incoming.SourceSha256) || incoming.Bytes is not { Length: > 0 and <= StandalonePosterPngValidation.MaxInputBytes }) return null;
            var bytes = (byte[])incoming.Bytes.Clone();
            if (Convert.ToHexString(SHA256.HashData(bytes)) != incoming.SourceSha256 || !await PendingAsync()) return null;
            var verified = StandalonePosterPngValidation.Verify(bytes, incoming.ContentType, clock, cancel);
            if (verified == null || verified.SourceSha256 != incoming.SourceSha256 || !await PendingAsync()) return null;
            cancel.ThrowIfCancellationRequested();
            // Pending remains permanent until a separately reviewed terminal
            // writer/restore policy. No object or terminal is written here.
            return new(CanonicalMarker, issued, pending!, new Candidate(verified));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException or
            System.Data.Common.DbException or DbUpdateException) { return null; }
        finally { serial.Release(); }
    }
}
