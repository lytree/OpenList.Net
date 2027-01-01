using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

/// <summary>Candidate terms for public item fields. Restricted relationships stay in the live permission query.</summary>
public sealed class MediaTextIndex
{
    public long ItemId { get; set; }
    public MediaItem Item { get; set; } = null!;
    public string Term { get; set; } = "";

    internal static void Configure(ModelBuilder model, string prefix)
    {
        model.Entity<MediaTextIndex>(e =>
        {
            e.ToTable(prefix + "media_text_terms");
            e.HasKey(x => new {x.ItemId,x.Term});
            e.HasIndex(x => new {x.Term,x.ItemId});
            e.Property(x => x.Term).HasMaxLength(64);
            e.HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    internal static HashSet<string> Terms(MediaItem item)
    {
        // This index serves ordinary public directory candidate queries only.
        if(item.WorkOrigin!=MediaWorkOrigin.Directory)return new(StringComparer.Ordinal);
        string?[] fields = [item.Title,item.OriginalTitle,item.Code,item.Overview,item.DirectoryPath,item.GenresJson];
        return fields.Where(x => x != null).SelectMany(x => SearchTerms.Index(x!)).ToHashSet(StringComparer.Ordinal);
    }

    // Update only tracked item fields. Apply term additions and removals in the same SaveChanges transaction.
    internal static async Task Sync(OpenListDbContext db, bool sync, CancellationToken ct)
    {
        var items = db.ChangeTracker.Entries<MediaItem>().Where(e => e.State == EntityState.Added ||
            e.State == EntityState.Modified && e.Properties.Any(p => p.IsModified &&
                p.Metadata.Name is "Title" or "OriginalTitle" or "Code" or "Overview" or "DirectoryPath" or "GenresJson" or "WorkOrigin"))
            .Select(e => e.Entity).ToList();
        if (items.Count == 0) return;
        var ids = items.Where(x => x.Id > 0).Select(x => x.Id).ToArray();
        var query = db.Set<MediaTextIndex>().IgnoreQueryFilters().Where(x => ids.Contains(x.ItemId));
        List<MediaTextIndex> old = ids.Length == 0 ? [] : sync ? query.ToList() : await query.ToListAsync(ct);
        Update(db, items, old);
    }

    private static void Update(OpenListDbContext db, List<MediaItem> items, List<MediaTextIndex> old)
    {
        var rows = old.ToLookup(x => x.ItemId);
        foreach (var item in items)
        {
            var terms = Terms(item);
            foreach (var previous in rows[item.Id])
                if (!terms.Remove(previous.Term)) db.Remove(previous);
            foreach (var term in terms) db.Add(new MediaTextIndex { Item = item, Term = term });
        }
    }

    public static async Task<int> Rebuild(OpenListDbContext db, CancellationToken ct)
    {
        long last = 0;
        int count = 0;
        while (true)
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
            var items = await db.MediaItems.IgnoreQueryFilters().Where(x => x.Id > last).OrderBy(x => x.Id).Take(64).ToListAsync(ct);
            if (items.Count == 0) return count;
            var ids = items.Select(x => x.Id).ToArray();
            var old = await db.Set<MediaTextIndex>().IgnoreQueryFilters().Where(x => ids.Contains(x.ItemId)).ToListAsync(ct);
            Update(db,items,old);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            last = ids[^1];
            count += ids.Length;
            db.ChangeTracker.Clear();
        }
    }
}
