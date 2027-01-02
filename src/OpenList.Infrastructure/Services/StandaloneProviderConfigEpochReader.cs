using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;

namespace OpenList.Infrastructure.Services;

/// <summary>Nonsecret local configuration-change proof only. Not provider
/// configuration, an ACL, a host binding or authorization to call a provider.</summary>
internal sealed record StandaloneProviderConfigEpoch(Guid StoreGeneration,long Revision,Guid RestoreGeneration);

/// <summary>Unregistered, intentionally independent of ISettingService and of
/// all credential reads. The migration-maintained local epoch is not a business
/// archive table. Missing/invalid guard or epoch makes a capture unavailable.</summary>
internal static class StandaloneProviderConfigEpochReader
{
    internal const string TableName="x_standalone_provider_config_epoch";
    internal const long LastRevision=9223372036854775806L;

    private const string SqliteGuards="""
        SELECT COUNT(*) FROM sqlite_master WHERE type='trigger' AND tbl_name='x_settings' AND
        name IN ('trg_standalone_provider_epoch_insert','trg_standalone_provider_epoch_update','trg_standalone_provider_epoch_delete');
        """;
    private const string PgGuards="""
        SELECT COUNT(*) FROM pg_catalog.pg_trigger t
        JOIN pg_catalog.pg_proc p ON p.oid=t.tgfoid
        JOIN pg_catalog.pg_class c ON c.oid=t.tgrelid
        WHERE t.tgrelid=pg_catalog.to_regclass('x_settings') AND NOT t.tgisinternal
        AND t.tgenabled='O' AND p.proname='standalone_provider_epoch_advance' AND p.pronamespace=c.relnamespace
        AND ((t.tgname='trg_standalone_provider_epoch_rows' AND t.tgtype=29)
          OR (t.tgname='trg_standalone_provider_epoch_truncate' AND t.tgtype=32));
        """;

    internal static async Task<StandaloneProviderConfigEpoch?> CaptureAsync(OpenListDbContext db,BackupMaintenanceGate maintenance,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        // Fixed-prefix migration, matching the existing deployed migration schema.
        // Unknown prefix/provider/schema cannot silently claim a verified epoch.
        var mapping=db.Model.FindEntityType(typeof(SettingItem));
        if(mapping?.GetTableName()!="x_settings"||mapping.GetSchema()!=null)return null;
        bool pg=db.Database.IsNpgsql();if(!pg&&!db.Database.IsSqlite())return null;
        using var lease=maintenance.TryEnterBackgroundOperation();if(lease==null)return null;
        var restore=maintenance.RestoreGeneration;if(restore==Guid.Empty)return null;
        var connection=db.Database.GetDbConnection();var ownOpen=connection.State==ConnectionState.Closed;
        try
        {
            if(ownOpen)await connection.OpenAsync(ct);
            if(connection.State!=ConnectionState.Open)return null;
            using(var guard=connection.CreateCommand())
            {
                guard.Transaction=db.Database.CurrentTransaction?.GetDbTransaction();
                guard.CommandText=pg?PgGuards:SqliteGuards;
                var value=await guard.ExecuteScalarAsync(ct);
                if(value==null||value==DBNull.Value||Convert.ToInt64(value)!=(pg?2L:3L))return null;
            }
            using var cmd=connection.CreateCommand();cmd.Transaction=db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText="SELECT \"Id\",\"StoreGeneration\",\"Revision\" FROM \""+TableName+"\";";
            await using var row=await cmd.ExecuteReaderAsync(ct);
            if(!await row.ReadAsync(ct)||row.IsDBNull(0)||row.IsDBNull(1)||row.IsDBNull(2)||row.GetInt64(0)!=1)return null;
            var text=row.GetString(1);var revision=row.GetInt64(2);
            if(text.Length!=32||text.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))||
                !Guid.TryParseExact(text,"N",out var generation)||generation==Guid.Empty||revision<=0||revision>=LastRevision||await row.ReadAsync(ct))return null;
            if(maintenance.IsRestoring||maintenance.RestoreGeneration!=restore)return null;
            return new(generation,revision,restore);
        }
        catch(DbException){return null;}
        catch(InvalidOperationException){return null;}
        catch(InvalidCastException){return null;}
        catch(FormatException){return null;}
        catch(OverflowException){return null;}
        finally {if(ownOpen&&connection.State!=ConnectionState.Closed)await connection.CloseAsync();}
    }
}
