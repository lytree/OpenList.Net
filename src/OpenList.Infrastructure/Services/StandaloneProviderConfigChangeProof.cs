using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;

namespace OpenList.Infrastructure.Services;

/// <summary>Only nonsecret mutation/restore version evidence. This does not
/// indicate that a provider is configured, authorized or available.</summary>
public sealed record StandaloneProviderConfigChangeProof(Guid StoreGeneration,long Revision,Guid RestoreGeneration);

/// <summary>Narrow in-process read-only facade; no setting access or mutable
/// transaction snapshot is exposed. Not registered in DI or any HTTP route.</summary>
public static class StandaloneProviderConfigChangeReader
{
    public static async Task<StandaloneProviderConfigChangeProof?> CaptureAsync(OpenListDbContext db,BackupMaintenanceGate maintenance,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        // A long-lived caller transaction can observe stale committed settings;
        // only fresh non-transactional captures are suitable for current proof.
        if(db.Database.CurrentTransaction!=null||System.Transactions.Transaction.Current!=null)return null;
        var value=await StandaloneProviderConfigEpochReader.CaptureAsync(db,maintenance,ct);
        return value==null?null:new(value.StoreGeneration,value.Revision,value.RestoreGeneration);
    }
}
