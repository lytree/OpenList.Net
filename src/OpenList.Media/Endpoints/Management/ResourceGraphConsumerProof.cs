using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    // Shared current-byte proof; a path, stat or grant alone is not proof that an
    // original object persisted. Rebind receipts use the very same current digest.
    internal static async Task<bool> VerifyCurrentConfirmedSourceAsync(long itemId,long fileId,Guid resourceId,
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var current=await CaptureAsync(itemId,fileId,db,mount,ct);
        if(current==null)return false;
        var evidence=await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(itemId,fileId,resourceId,ct);
        return evidence!=null&&evidence==ObservationDigest(current);
    }
}
