using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Endpoints;

namespace OpenList.Media.Services;

// No public HTTP entry point. Only the isolated graph runtime can divert a
// scheduler/verified completed-transfer event to the candidate queue.
internal sealed class ResourceIntakeBackgroundDiscovery(OpenListDbContext db,MountService mount,MediaLibraryScanner scanner,
    IOperationMaintenanceGate maintenance,ResourceGraphRuntime runtime,TimeProvider clock)
{
    public bool Enabled=>runtime.IsolatedEnabled&&runtime.BackgroundDiscoveryEnabled&&OperatingSystem.IsWindows();
    internal Task<AutomaticIntakeResult> DiscoverScanUnderExistingLeaseAsync(long libraryId,CancellationToken ct)=>Enabled
        ? ResourceGraphManagementEndpoints.RunAutomaticIntakeAsync(libraryId,null,db,mount,scanner,clock,ct)
        : Task.FromResult(new AutomaticIntakeResult(false,0,0,0,0,0,"resource_graph_writes_closed"));
    // Caller has verified the completed transfer and its target lease. Acquire
    // our own library/maintenance/root leases before the actual bounded walk.
    internal async Task<AutomaticIntakeResult> DiscoverCompletedDownloadAsync(long libraryId,long downloadId,IOfflineMediaTargetLease? verifiedLease,CancellationToken ct)
    {
        if(!Enabled||verifiedLease==null)return new AutomaticIntakeResult(false,0,0,0,0,0,"resource_graph_writes_closed");
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,libraryId);
        if(lease==null)return new AutomaticIntakeResult(false,0,0,0,0,0,"resource_graph_busy");
        return await ResourceGraphManagementEndpoints.RunAutomaticIntakeAsync(libraryId,downloadId,db,mount,scanner,clock,ct,verifiedLease);
    }
}