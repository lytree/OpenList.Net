using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// Schema-only guard; independent restore rotation must be implemented before
// any nonempty poster reader evidence may be restored.
internal static class StandalonePosterReaderSchemaRestoreGuard
{
    internal static async Task RequireEmptyAsync(OpenListDbContext db, bool imported, CancellationToken ct)
    {
        if (await db.Set<StandalonePosterReaderEpoch>().AsNoTracking().AnyAsync(ct) ||
            await db.Set<StandalonePosterReaderGrantEvent>().AsNoTracking().AnyAsync(ct))
            throw new BackupException(imported
                ? "standalone poster reader evidence import is closed"
                : "standalone poster reader evidence restore is closed", 409);
    }
}