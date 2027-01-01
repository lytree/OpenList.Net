using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OpenList.Infrastructure.Data;

internal static partial class MediaWorkOriginSchema
{
    internal static bool IsStandaloneMigration(string id) => id.EndsWith("_StandaloneWorkPathShape",StringComparison.Ordinal) || id.EndsWith("_StandaloneWorkNoFileGuard",StringComparison.Ordinal);
    internal static async Task<bool> PathAllowsNullAsync(OpenListDbContext db,bool postgres,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var columns=await Columns(db.Database.GetDbConnection(),tx.GetDbTransaction(),postgres,ct);
        if(!columns.TryGetValue("DirectoryPath",out var path))throw Invalid();
        await tx.CommitAsync(ct);
        return !path.Required;
    }

    internal static async Task EnsureStandaloneShapeAsync(OpenListDbContext db,bool postgres,bool adoptingLegacy,CancellationToken ct)
    {
        if(db.Database.IsNpgsql()!=postgres)throw Invalid();
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        var conn=db.Database.GetDbConnection();var tx=transaction.GetDbTransaction();
        var columns=await Columns(conn,tx,postgres,ct);
        if(!columns.TryGetValue("DirectoryPath",out var path)||path.Required||
           !columns.TryGetValue("WorkOrigin",out var origin)||!origin.Required||
           !string.Equals(origin.Type,"integer",StringComparison.OrdinalIgnoreCase)||!IsZeroDefault(origin.Default)||
           !await HasUniqueDirectoryIndex(conn,tx,postgres,ct)||!await HasStandaloneCheck(conn,tx,postgres,ct)||
           (await Query(conn,tx,"""SELECT 1 FROM "x_media_items" WHERE "WorkOrigin" NOT IN (0,1) OR "WorkOrigin" IS NULL OR ("WorkOrigin"=0 AND "DirectoryPath" IS NULL) OR ("WorkOrigin"=1 AND "DirectoryPath" IS NOT NULL) LIMIT 1;""",ct)).Count!=0||
           (await Query(conn,tx,"""SELECT 1 FROM "x_media_items" i JOIN "x_media_files" f ON f."ItemId"=i."Id" WHERE i."WorkOrigin"=1 LIMIT 1;""",ct)).Count!=0)
            throw InvalidStandalone();
        var count=await GuardObjectCount(conn,tx,postgres,ct);
        if(count==0&&adoptingLegacy)
        {
            // An unversioned EnsureCreated model can only receive missing guards
            // before it has any standalone data. Never repair a partially installed
            // guard or a versioned damaged schema; never trust a history stamp.
            if((await Query(conn,tx,"""SELECT 1 FROM "x_media_items" WHERE "WorkOrigin"=1 LIMIT 1;""",ct)).Count!=0)throw InvalidStandalone();
            foreach(var statement in postgres?StandaloneWorkMigrationSql.PostgresUp:StandaloneWorkMigrationSql.SqliteUp)
                await Execute(conn,tx,statement,ct);
            count=await GuardObjectCount(conn,tx,postgres,ct);
        }
        if(count!=(postgres?5:4)||!await HasExactGuards(conn,tx,postgres,ct))throw InvalidStandalone();
        await transaction.CommitAsync(ct);
    }

    private static InvalidOperationException InvalidStandalone()=>new("Standalone work schema or no-file integrity guards are not proven; migration/adoption requires manual review.");

    private static async Task<bool> HasStandaloneCheck(DbConnection conn,DbTransaction tx,bool pg,CancellationToken ct)
    {
        if(pg)
        {
            var rows=await Query(conn,tx,"""
                SELECT pg_get_constraintdef(c.oid,true) FROM pg_constraint c JOIN pg_class t ON t.oid=c.conrelid
                JOIN pg_namespace n ON n.oid=t.relnamespace WHERE n.nspname=current_schema() AND t.relname='x_media_items'
                AND c.contype='c' AND c.convalidated AND NOT c.connoinherit AND c.conname='CK_x_media_items_work_origin_path';
                """,ct);
            return rows.Count==1&&IsStandaloneCheck(Tokenize(Text(rows[0][0])),0,true);
        }
        var table=await Query(conn,tx,"""SELECT sql FROM sqlite_master WHERE type='table' AND name='x_media_items';""",ct);
        if(table.Count!=1)return false;
        var tokens=Tokenize(Text(table[0][0]));var matches=0;
        for(var i=0;i+2<tokens.Count;i++)
        {
            if(!tokens[i].Word("CONSTRAINT")||!tokens[i+1].Identifier(StandaloneWorkMigrationSql.Constraint))continue;
            matches++;if(!IsStandaloneCheck(tokens,i+2,false))return false;
        }
        return matches==1;
    }

    // Parse the complete, tiny expected boolean grammar, not a substring. SQL
    // providers can add/remove equivalent grouping parentheses around AND/OR.
    private static bool IsStandaloneCheck(IReadOnlyList<Token> tokens,int offset,bool requireEnd)
    {
        int p=offset;
        bool take(Func<Token,bool> test){if(p>=tokens.Count||!test(tokens[p]))return false;p++;return true;}
        string? atom()
        {
            if(take(t=>t.Symbol("(")))
            {
                var nested=or();return nested!=null&&take(t=>t.Symbol(")"))?nested:null;
            }
            if(take(t=>t.Identifier("WorkOrigin")))
            {
                if(!take(t=>t.Symbol("=")))return null;
                if(take(t=>t.Word("0")))return "o0";
                return take(t=>t.Word("1"))?"o1":null;
            }
            if(!take(t=>t.Identifier("DirectoryPath"))||!take(t=>t.Word("IS")))return null;
            var not=take(t=>t.Word("NOT"));return take(t=>t.Word("NULL"))?(not?"nonnull":"null"):null;
        }
        string? and(){var left=atom();if(left==null)return null;while(take(t=>t.Word("AND"))){var right=atom();if(right==null)return null;left="("+left+"&"+right+")";}return left;}
        string? or(){var left=and();if(left==null)return null;while(take(t=>t.Word("OR"))){var right=and();if(right==null)return null;left="("+left+"|"+right+")";}return left;}
        if(!take(t=>t.Word("CHECK"))||!take(t=>t.Symbol("(")))return false;
        if(or()!="((o0&nonnull)|(o1&null))"||!take(t=>t.Symbol(")")))return false;
        return requireEnd?p==tokens.Count:p<tokens.Count&&(tokens[p].Symbol(",")||tokens[p].Symbol(")"));
    }

    private static async Task<int> GuardObjectCount(DbConnection conn,DbTransaction tx,bool pg,CancellationToken ct)
    {
        if(!pg)return (await Query(conn,tx,"""
            SELECT name FROM sqlite_master WHERE name IN ('tr_standalone_item_insert','tr_standalone_item_update','tr_standalone_file_insert','tr_standalone_file_update');
            """,ct)).Count;
        var table=await Query(conn,tx,"""SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=current_schema() AND c.relname='x_media_work_file_mutex';""",ct);
        var functions=await Query(conn,tx,"""SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=current_schema() AND p.proname IN ('x_standalone_item_guard','x_standalone_file_guard');""",ct);
        var triggers=await Query(conn,tx,"""SELECT 1 FROM pg_trigger d JOIN pg_class c ON c.oid=d.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname=current_schema() AND d.tgname IN ('tr_standalone_item_guard','tr_standalone_file_guard');""",ct);
        return table.Count+functions.Count+triggers.Count;
    }

    private static async Task<bool> HasExactGuards(DbConnection conn,DbTransaction tx,bool pg,CancellationToken ct)
    {
        if(!pg)
        {
            var expected=new[]{("tr_standalone_item_insert",StandaloneWorkMigrationSql.SqliteItemInsert),
                ("tr_standalone_item_update",StandaloneWorkMigrationSql.SqliteItemUpdate),
                ("tr_standalone_file_insert",StandaloneWorkMigrationSql.SqliteFileInsert),
                ("tr_standalone_file_update",StandaloneWorkMigrationSql.SqliteFileUpdate)};
            foreach(var (name,sql) in expected)
            {
                var rows=await Query(conn,tx,"""SELECT sql FROM sqlite_master WHERE type='trigger' AND name=@name;""",ct,name);
                if(rows.Count!=1||!Tokenize(Text(rows[0][0]).TrimEnd(';')).SequenceEqual(Tokenize(sql.TrimEnd(';'))))return false;
            }
            return true;
        }
        var shape=await Query(conn,tx,"""
            SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_constraint k ON k.conrelid=c.oid
            WHERE n.nspname=current_schema() AND c.relname='x_media_work_file_mutex' AND c.relkind='r' AND k.contype='p' AND k.convalidated
            AND (SELECT count(*) FROM pg_attribute a WHERE a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped)=1
            AND EXISTS (SELECT 1 FROM pg_attribute a WHERE a.attrelid=c.oid AND a.attname='ItemId' AND a.attnum=ANY(k.conkey) AND a.atttypid='bigint'::regtype AND a.attnotnull);
            """,ct);
        if(shape.Count!=1)return false;
        var rowsPg=await Query(conn,tx,"""
            SELECT d.tgname,c.relname,p.proname,p.prosrc,
                (SELECT string_agg(a.attname,',' ORDER BY ord) FROM unnest(d.tgattr) WITH ORDINALITY k(attnum,ord) JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum=k.attnum)
            FROM pg_trigger d JOIN pg_class c ON c.oid=d.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_proc p ON p.oid=d.tgfoid JOIN pg_namespace fn ON fn.oid=p.pronamespace
            WHERE n.nspname=current_schema() AND fn.nspname=current_schema() AND d.tgname IN ('tr_standalone_item_guard','tr_standalone_file_guard')
            AND d.tgtype=21 AND d.tgenabled='O' AND NOT d.tgisinternal AND d.tgqual IS NULL AND d.tgnargs=0
            AND p.provolatile='v' AND NOT p.prosecdef AND p.pronargs=0 AND p.prorettype='trigger'::regtype AND p.proconfig IS NULL;
            """,ct);
        if(rowsPg.Count!=2)return false;
        return rowsPg.Any(r=>Text(r[0])=="tr_standalone_item_guard"&&Text(r[1])=="x_media_items"&&Text(r[2])=="x_standalone_item_guard"&&Text(r[3]).Trim()==StandaloneWorkMigrationSql.PgItemBody.Trim()&&Text(r[4])=="Id,WorkOrigin")&&
            rowsPg.Any(r=>Text(r[0])=="tr_standalone_file_guard"&&Text(r[1])=="x_media_files"&&Text(r[2])=="x_standalone_file_guard"&&Text(r[3]).Trim()==StandaloneWorkMigrationSql.PgFileBody.Trim()&&Text(r[4])=="ItemId");
    }
}
