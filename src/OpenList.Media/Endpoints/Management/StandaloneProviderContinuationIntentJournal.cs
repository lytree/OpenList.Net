using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// The only business write in C2a is a separately gated, phase-1 pending
// text intent. No new item values, typed history, receipt or terminal row.
internal sealed class StandaloneProviderContinuationIntentJournal(StandaloneContinuationConfirmationRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    private bool Enabled => runtime.IsolatedEnabled && runtime.AdminUserId > 0;

    internal static bool SameStore(OpenListDbContext a, OpenListDbContext b)
    {
        if (ReferenceEquals(a, b) || a.Database.ProviderName != b.Database.ProviderName ||
            a.Database.GetDbConnection().DataSource != b.Database.GetDbConnection().DataSource ||
            a.Database.GetDbConnection().Database != b.Database.GetDbConnection().Database) return false;
        var first = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = a.Database.GetConnectionString() ?? "" };
        var second = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = b.Database.GetConnectionString() ?? "" };
        foreach (var key in new[] { "Password", "Pwd" }) { first.Remove(key); second.Remove(key); }
        // Never emit connection strings. Open drivers can redact passwords;
        // remaining provider/endpoint/database/identity options must match.
        return first.Count > 0 && first.EquivalentTo(second);
    }

    internal async Task<StandaloneProviderTextEvent?> BeginAsync(StandaloneProviderContinuationConfirmation.IssuedIntent proof, CancellationToken ct)
    {
        if (!Enabled) return null;
        var committed = await StandaloneWorkEndpoints.RecordContinuationIntentIsolatedAsync(runtime, http, db, mount, gate,
            isolatedHost, clock, proof, ct);
        // Known commit alone is not proof of same-store durable evidence.
        // Use the actual independently scoped, untracked read before returning.
        return committed != null && await IsPendingAsync(proof, committed, ct) ? committed : null;
    }

    internal async Task<bool> IsPendingAsync(StandaloneProviderContinuationConfirmation.IssuedIntent proof,
        StandaloneProviderTextEvent committed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled || !proof.IsAlive(clock) || db.Database.CurrentTransaction != null) return false;
        await using var scope = http.RequestServices.CreateAsyncScope();
        var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if (!SameStore(sibling, db) || sibling.Database.CurrentTransaction != null) return false;
        return await StandaloneWorkEndpoints.VerifyContinuationPendingIsolatedAsync(runtime, http, sibling, mount, gate,
            isolatedHost, proof.Binding, committed, ct) && proof.IsAlive(clock);
    }
}

internal static partial class StandaloneWorkEndpoints
{
    private static bool ValidContinuationIntentBinding(StandaloneContinuationConfirmationRuntime runtime,
        StandaloneContinuationIntentBinding binding)
    {
        var expected = binding.Authority;
        var current = expected.Current;
        var request = binding.Request;
        var ids = new[] { binding.OperationId, binding.RequestId, binding.ReviewNonce };
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || current.ActorId != runtime.AdminUserId ||
            ids.Any(x => x == Guid.Empty) || ids.Distinct().Count() != 3 || current.Work.ItemId != request.ItemId ||
            current.Work.LibraryId != request.LibraryId || current.Work.Revision != request.ItemRevision ||
            current.HistoryRevision != request.ItemRevision - 1 || current.PolicyRevision != request.PolicyRevision ||
            current.Work.Revision >= PosterChainLimit || current.Library.ProfileRevision is not > 0 ||
            current.RestoreGeneration == Guid.Empty || expected.Host.Source != request.Source ||
            !ProviderDigest(binding.ScopeDigest) || !ProviderDigest(binding.CandidateDigest) ||
            !ProviderDigest(binding.SelectionDigest)) return false;
        var normalized = ProjectContinuationCandidate(current.Work.Type, request.Source, new(binding.Candidate.Id,
            binding.Candidate.Fields.Title!, binding.Candidate.Fields.OriginalTitle, binding.Candidate.Fields.Year, binding.Candidate.Fields.Overview));
        if (normalized != binding.Candidate) return false;
        var selection = SelectContinuationFields(current.Work, current.OwnersJson, binding.Candidate, binding.Selection.ChangedFields);
        if (selection == null || selection.Proposed != binding.Selection.Proposed ||
            !selection.ChangedFields.SequenceEqual(binding.Selection.ChangedFields, StringComparer.Ordinal) ||
            !selection.AvailableFields.SequenceEqual(binding.Selection.AvailableFields, StringComparer.Ordinal) ||
            !selection.ProtectedFields.SequenceEqual(binding.Selection.ProtectedFields, StringComparer.Ordinal)) return false;
        var calculated = NewContinuationIntentBinding(binding.OperationId, binding.RequestId, request, expected, binding.ReviewNonce,
            binding.Candidate, selection);
        return calculated.ScopeDigest == binding.ScopeDigest && calculated.CandidateDigest == binding.CandidateDigest &&
            calculated.SelectionDigest == binding.SelectionDigest;
    }

    internal static async Task<StandaloneProviderTextEvent?> RecordContinuationIntentIsolatedAsync(
        StandaloneContinuationConfirmationRuntime runtime, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock,
        StandaloneProviderContinuationConfirmation.IssuedIntent issued, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || !issued.ConsumeForJournal(clock) || db.ChangeTracker.HasChanges() ||
            !ValidContinuationIntentBinding(runtime, issued.Binding)) return null;
        var binding = issued.Binding;
        var expected = binding.Authority;
        var request = binding.Request;
        var continuation = new StandaloneContinuationRuntime(true, runtime.AdminUserId);

        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (library == null) return null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await CaptureContinuationHeldAsync(continuation, http, db, mount, gate, isolatedHost, request, ct) != expected ||
                !await FenceMixedManualAsync(db, expected.Current, ct) ||
                await CaptureContinuationHeldAsync(continuation, http, db, mount, gate, isolatedHost, request, ct) != expected ||
                // Existing proven global JSON preview/request/operation namespace
                // check, including the separate ephemeral review nonce.
                !await MixedManualIdsAvailableAsync(db, binding.OperationId, binding.RequestId, ct) ||
                !await MixedManualIdsAvailableAsync(db, binding.ReviewNonce, binding.RequestId, ct) ||
                !issued.IsAlive(clock)) return null;

            var row = new StandaloneProviderTextEvent
            {
                OperationId = binding.OperationId, RequestId = binding.RequestId, Phase = 1,
                ActorId = expected.Current.ActorId, LibraryId = request.LibraryId, ItemId = request.ItemId,
                ExpectedItemRevision = request.ItemRevision, ExpectedHistoryRevision = expected.Current.HistoryRevision,
                SourceAlias = request.Source, ScopeDigest = binding.ScopeDigest,
                CandidateDigest = binding.CandidateDigest, SelectionDigest = binding.SelectionDigest,
                RecordedAt = ProviderRecordedAt(clock)
            };
            if (!ContinuationPendingMatches(row, binding)) return null;
            db.Add(row);
            await db.SaveChangesAsync(ct);
            // The ordinary C1 capture now (correctly) refuses the work. Only
            // this exact private intent can re-verify the complete prefix and
            // stored pending under the same transaction and short leases.
            if (!await CaptureContinuationPendingHeldAsync(runtime, http, db, mount, gate, isolatedHost, binding, row, ct) ||
                !await CaptureContinuationPendingHeldAsync(runtime, http, db, mount, gate, isolatedHost, binding, row, ct) ||
                !issued.IsAlive(clock)) return null;
            await tx.CommitAsync(ct);
            // The caller must still do independent same-store readback.
            return row;
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            // A lost/unknown commit result can leave durable pending. It is
            // never reconstructed, retried, finalized, or sent to synthetic detail.
            return null;
        }
        finally { db.ChangeTracker.Clear(); }
    }
}
