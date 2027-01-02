using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Providers;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Services;

/// <summary>P2c1: one scope, one host object, one local store generation.
/// Actual current host/config-change evidence only. This is not a real
/// provider binding, configured status, actor permission, or history read.
/// No service or route registration. No settings or credentials are read.</summary>
internal sealed class StandaloneOfficialTextHostEpochCapture(StandaloneProviderTextRuntime runtime,
    StandaloneProviderTextRequest scope,MediaLibraryType workType,PluginHost host,OpenListDbContext db,BackupMaintenanceGate maintenance)
{
    private readonly Guid instance=Guid.NewGuid();
    private readonly SemaphoreSlim capture=new(1,1);
    private Guid? store;
    private long lastRevision;
    private bool invalid;

    private StandaloneOfficialTextFixtureHost? ReadDescriptor(StandaloneProviderConfigChangeProof epoch)
    {
        // ConfigurationDigest proves only a version change; it is not a digest
        // of provider settings. The supplied request is the fixed server scope.
        string pluginId="official."+OfficialScraperSdkCatalog.ProviderIdFor(scope.Source);
        var d=host.Find(pluginId);if(d==null||d.Version==null)return null;
        string digest=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { kind="standalone-official-text-epoch-v1",instance,scope.LibraryId,scope.ItemId,scope.ItemRevision,scope.PolicyRevision,
            scope.Source,workType,pluginId,d.Version,epoch.StoreGeneration,epoch.Revision,epoch.RestoreGeneration })));
        var evidence=new StandaloneOfficialTextFixtureHost(new(scope.Source,pluginId,"standalone:"+instance.ToString("N"),d.Version,epoch.Revision,digest),d);
        return StandaloneOfficialTextSdkBoundary.MatchesOfficialDescriptor(scope.Source,workType,evidence)?evidence:null;
    }

    internal async Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest request,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        if(!runtime.IsolatedEnabled||runtime.AdminUserId<=0||request!=scope||scope.LibraryId<=0||scope.ItemId<=0||
            scope.ItemRevision<=0||scope.PolicyRevision<=0||!OfficialScraperSdkAdapter.SupportedSources.Contains(scope.Source,StringComparer.Ordinal))return null;
        // DbContext is the exact scoped object: no concurrent or cached proof.
        if(!await capture.WaitAsync(0,ct))return null;
        try
        {
            if(invalid)return null;
            using var lease=maintenance.TryEnterBackgroundOperation();if(lease==null)return null;
            var before=await StandaloneProviderConfigChangeReader.CaptureAsync(db,maintenance,ct);
            if(before==null)return null;
            if(store is not null&&(store.Value!=before.StoreGeneration||before.Revision<lastRevision)){invalid=true;return null;}
            var first=ReadDescriptor(before);if(first==null)return null;
            var after=await StandaloneProviderConfigChangeReader.CaptureAsync(db,maintenance,ct);
            if(after==null)return null;
            if((store is not null&&store.Value!=after.StoreGeneration)||after.StoreGeneration!=before.StoreGeneration||after.Revision<before.Revision)
            {invalid=true;return null;}
            if(after!=before||maintenance.IsRestoring||maintenance.RestoreGeneration!=after.RestoreGeneration)return null;
            var current=ReadDescriptor(after);
            if(current==null||current.Stamp!=first.Stamp)return null;
            ct.ThrowIfCancellationRequested();store=after.StoreGeneration;lastRevision=after.Revision;
            return current;
        }
        catch(PluginHostException){return null;}
        finally{capture.Release();}
    }
}
