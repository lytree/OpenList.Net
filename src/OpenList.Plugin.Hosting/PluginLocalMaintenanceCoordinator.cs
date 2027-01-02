namespace OpenList.Plugin.Hosting;

/// <summary>Programmatic prototype only. Coordinates the original cooperative
/// workflow and SDK drain tokens of one already-bound PluginHost. Cannot
/// authorize root/DB/all-store freeze, backup, recovery or host shutdown.</summary>
internal static class PluginLocalMaintenanceCoordinator
{
    internal static Task<PluginLocalMaintenanceLease?> TryBeginAsync(PluginHost host,
        PluginWorkflowMaintenanceGate workflow, TimeSpan timeout, CancellationToken ct = default) =>
        TryBeginAsync(host, workflow, timeout, TimeProvider.System, ct);

    internal static async Task<PluginLocalMaintenanceLease?> TryBeginAsync(PluginHost host,
        PluginWorkflowMaintenanceGate workflow, TimeSpan timeout, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(workflow);
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ct.ThrowIfCancellationRequested();

        // F1-B is a deliberately non-activating native root prototype. It
        // cannot be combined with an actual loaded workflow/provider here.
        if (!Eligible(host, workflow)) return null;
        var started = clock.GetTimestamp();
        PluginWorkflowMaintenanceGate.DrainLease? workflowLease = null;
        PluginDispatchDrainLease? sdkLease = null;
        bool sdkStateKnown = true;
        try
        {
            // First drain workflow offers, leaving SDK admission open for
            // already durably claimed work to finish provider + journal.
            // Reversing this order could orphan a valid in-flight claim.
            workflowLease = await workflow.TryBeginDrainAsync(timeout, clock, ct).ConfigureAwait(false);
            if (workflowLease is null) return null;
            ct.ThrowIfCancellationRequested();
            var remaining = timeout - clock.GetElapsedTime(started);
            if ((timeout != TimeSpan.Zero && remaining <= TimeSpan.Zero) || !Eligible(host, workflow))
                return null;

            // Then drain independently admitted SDK calls/returned resources.
            // No second full timeout budget and no forced resource disposal.
            sdkStateKnown = false;
            try
            {
                sdkLease = await host.TryBeginDispatchDrainAsync(
                    remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, ct).ConfigureAwait(false);
                sdkStateKnown = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The SDK's documented cancellation path releases its own
                // attempted barrier in finally, so this outcome is known.
                sdkStateKnown = true;
                throw;
            }
            if (sdkLease is null) return null;
            ct.ThrowIfCancellationRequested();
            if ((timeout != TimeSpan.Zero && clock.GetElapsedTime(started) > timeout) || !Eligible(host, workflow))
                return null;

            var result = new PluginLocalMaintenanceLease(sdkLease, workflowLease);
            sdkLease = null;
            workflowLease = null;
            return result;
        }
        finally
        {
            // Only tokens acquired by this attempt. Release SDK first so a
            // reopened workflow cannot create a claim behind a closed SDK.
            // If SDK release itself is unexpectedly uncertain, do not
            // reopen workflow behind it. No guessed thaw is provided.
            if (sdkStateKnown)
            {
                sdkLease?.Dispose();
                workflowLease?.Dispose();
            }
            // Unexpected SDK acquisition exception without a returned token:
            // no proof of thaw, keep workflow closed rather than guessing.
        }
    }

    private static bool Eligible(PluginHost host, PluginWorkflowMaintenanceGate workflow) =>
        !host.Options.RequirePrototypeRootFence &&
        host.Options.PrototypeRootFence is null &&
        workflow.IsBoundHost(host);
}

internal sealed class PluginLocalMaintenanceLease : IDisposable
{
    private Action? _release;
    internal PluginLocalMaintenanceLease(IDisposable sdk, IDisposable workflow) =>
        _release = () =>
        {
            // Never reopen workflow if release of the SDK token failed.
            sdk.Dispose();
            workflow.Dispose();
        };

    internal bool CanSealBackup => false;
    internal bool IsGlobalFreeze => false;
    internal bool HasNativeRootFence => false;

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
