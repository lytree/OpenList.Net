using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OpenList.Infrastructure.Data;

/// <summary>
/// S0-b only: additive directory-origin marker, with the database still
/// forbidding every non-directory origin. Legacy adoption may add the one
/// missing column to a proven old table; an already recorded/partial schema
/// must not be repaired silently. No path, identity, membership or ACL changes.
/// </summary>
internal static partial class MediaWorkOriginSchema
{
    internal const string Constraint = "CK_media_items_work_origin_directory_only";
    // The inline CHECK permits SQLite to add the column without rebuilding the
    // large media table (or temporarily disabling foreign keys).
    internal const string AddSqlite =
        """ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" INTEGER NOT NULL DEFAULT 0 CONSTRAINT "CK_media_items_work_origin_directory_only" CHECK ("WorkOrigin" = 0);""";
    internal const string AddPostgres =
        """ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" integer NOT NULL DEFAULT 0 CONSTRAINT "CK_media_items_work_origin_directory_only" CHECK ("WorkOrigin" = 0);""";

    internal static async Task EnsureDirectoryOnlyAsync(OpenListDbContext db,bool postgres,bool adoptingLegacy,CancellationToken ct)
    {
        if(db.Database.IsNpgsql()!=postgres)throw Invalid();
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        var conn=db.Database.GetDbConnection();
        var tx=transaction.GetDbTransaction();
        var columns=await Columns(conn,tx,postgres,ct);
        if(!columns.TryGetValue("DirectoryPath",out var path)||!path.Required||
            !await HasUniqueDirectoryIndex(conn,tx,postgres,ct))
            throw Invalid();
        if(!columns.ContainsKey("WorkOrigin"))
        {
            if(!adoptingLegacy)throw Invalid();
            await Execute(conn,tx,postgres?AddPostgres:AddSqlite,ct);
            columns=await Columns(conn,tx,postgres,ct);
        }
        if(!columns.TryGetValue("WorkOrigin",out var origin)||!origin.Required||
           !string.Equals(origin.Type,"integer",StringComparison.OrdinalIgnoreCase)||
           !IsZeroDefault(origin.Default)||
           !await HasDirectoryOnlyConstraint(conn,tx,postgres,ct)||
           (await Query(conn,tx,"""SELECT 1 FROM "x_media_items" WHERE "WorkOrigin" <> 0 OR "WorkOrigin" IS NULL LIMIT 1;""",ct)).Count!=0)
            throw Invalid();
        await transaction.CommitAsync(ct);
    }

    private static InvalidOperationException Invalid()=>
        new("Directory-only media work origin schema is not proven; migration/adoption requires manual review.");

    private sealed record Column(string Type,bool Required,string? Default);

    private static async Task<Dictionary<string,Column>> Columns(DbConnection conn,DbTransaction tx,bool postgres,CancellationToken ct)
    {
        var result=new Dictionary<string,Column>(StringComparer.Ordinal);
        var rows=await Query(conn,tx,postgres
            ? """SELECT column_name,data_type,is_nullable,column_default FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='x_media_items';"""
            : """PRAGMA table_info('x_media_items');""",ct);
        foreach(var row in rows)
        {
            if(postgres)result.Add(Text(row[0]),new(Text(row[1]),Text(row[2])=="NO",row[3] as string));
            else result.Add(Text(row[1]),new(Text(row[2]),Convert.ToInt32(row[3])==1,row[4] as string));
        }
        return result;
    }

    private static bool IsZeroDefault(string? value)
    {
        if(value==null)return false;
        var normalized=string.Concat(value.Where(c=>!char.IsWhiteSpace(c)));
        while(normalized.Length>2&&normalized[0]=='('&&normalized[^1]==')')
            normalized=normalized[1..^1];
        return normalized is "0" or "'0'::integer";
    }

    private static async Task<bool> HasUniqueDirectoryIndex(DbConnection conn,DbTransaction tx,bool postgres,CancellationToken ct)
    {
        if(postgres)
        {
            var indexes=await Query(conn,tx,
                """
                SELECT 1 FROM pg_index i JOIN pg_class t ON t.oid=i.indrelid
                  JOIN pg_namespace n ON n.oid=t.relnamespace
                WHERE n.nspname=current_schema() AND t.relname='x_media_items'
                  AND i.indisunique AND i.indisvalid AND i.indisready
                  AND i.indpred IS NULL AND i.indexprs IS NULL AND i.indnkeyatts=2
                  AND (SELECT array_agg(a.attname ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY AS k(attnum,ord)
                       JOIN pg_attribute a ON a.attrelid=t.oid AND a.attnum=k.attnum
                       WHERE k.ord<=i.indnkeyatts)=ARRAY['LibraryId','DirectoryPath']::name[]
                LIMIT 1;
                """,ct);
            return indexes.Count==1;
        }
        var all=await Query(conn,tx,"""PRAGMA index_list('x_media_items');""",ct);
        foreach(var index in all)
        {
            if(Convert.ToInt32(index[2])!=1||Convert.ToInt32(index[4])!=0)continue;
            var columns=await Query(conn,tx,"""SELECT name FROM pragma_index_info(@name) ORDER BY seqno;""",ct,Text(index[1]));
            if(columns.Select(r=>r[0] as string).SequenceEqual(new[]{"LibraryId","DirectoryPath"},StringComparer.Ordinal))
                return true;
        }
        return false;
    }

    private static async Task<bool> HasDirectoryOnlyConstraint(DbConnection conn,DbTransaction tx,bool postgres,CancellationToken ct)
    {
        if(postgres)
        {
            var rows=await Query(conn,tx,
                """
                SELECT pg_get_constraintdef(c.oid,true)
                FROM pg_constraint c JOIN pg_class t ON t.oid=c.conrelid
                JOIN pg_namespace n ON n.oid=t.relnamespace
                WHERE n.nspname=current_schema() AND t.relname='x_media_items'
                  AND c.contype='c' AND c.convalidated AND NOT c.connoinherit
                  AND c.conname='CK_media_items_work_origin_directory_only';
                """,ct);
            return rows.Count==1&&IsDirectoryOnlyCheck(Tokenize(Text(rows[0][0])),0,requireEnd:true);
        }
        var table=await Query(conn,tx,"""SELECT sql FROM sqlite_master WHERE type='table' AND name='x_media_items';""",ct);
        if(table.Count!=1||table[0][0] is not string definition)return false;
        var tokens=Tokenize(definition);
        var matches=0;
        for(var i=0;i+2<tokens.Count;i++)
        {
            if(!tokens[i].Word("CONSTRAINT")||!tokens[i+1].Identifier(Constraint))continue;
            matches++;
            if(!IsDirectoryOnlyCheck(tokens,i+2))return false;
        }
        return matches==1;
    }

    // SQLite exposes check constraints in CREATE TABLE SQL, not a structured
    // pragma. Tokenize the exact strict expression rather than trusting a raw
    // substring (which could appear in a comment, quoted default or identifier).
    private enum TokenKind { Word, QuotedIdentifier, Literal, Symbol }
    private readonly record struct Token(TokenKind Kind,string Value)
    {
        public bool Word(string value)=>Kind==TokenKind.Word&&Value.Equals(value,StringComparison.OrdinalIgnoreCase);
        public bool Identifier(string value)=>
            (Kind==TokenKind.Word||Kind==TokenKind.QuotedIdentifier)&&Value.Equals(value,StringComparison.Ordinal);
        public bool Symbol(string value)=>Kind==TokenKind.Symbol&&Value==value;
    }

    private static List<Token> Tokenize(string sql)
    {
        var result=new List<Token>();
        for(var i=0;i<sql.Length;)
        {
            var c=sql[i++];
            if(char.IsWhiteSpace(c))continue;
            if(c=='-'&&i<sql.Length&&sql[i]=='-')
            {
                while(i<sql.Length&&sql[i]!='\n')i++;
                continue;
            }
            if(c=='/'&&i<sql.Length&&sql[i]=='*')
            {
                var end=sql.IndexOf("*/",i+1,StringComparison.Ordinal);
                if(end<0)throw Invalid();
                i=end+2;continue;
            }
            if(c is '\'' or '"' or '`' or '[')
            {
                var close=c=='['?']':c;
                var value=new System.Text.StringBuilder();var terminated=false;
                while(i<sql.Length)
                {
                    var x=sql[i++];
                    if(x!=close){value.Append(x);continue;}
                    if(i<sql.Length&&sql[i]==close){value.Append(close);i++;continue;}
                    terminated=true;break;
                }
                if(!terminated)throw Invalid();
                result.Add(new(c=='\''?TokenKind.Literal:TokenKind.QuotedIdentifier,value.ToString()));
                continue;
            }
            if(char.IsLetterOrDigit(c)||c=='_')
            {
                var start=i-1;
                while(i<sql.Length&&(char.IsLetterOrDigit(sql[i])||sql[i]=='_'))i++;
                result.Add(new(TokenKind.Word,sql[start..i]));
                continue;
            }
            result.Add(new(TokenKind.Symbol,c.ToString()));
        }
        return result;
    }

    private static bool IsDirectoryOnlyCheck(IReadOnlyList<Token> tokens,int offset,bool requireEnd=false)
    {
        if(offset>=tokens.Count||!tokens[offset++].Word("CHECK"))return false;
        var parentheses=0;
        while(offset<tokens.Count&&tokens[offset].Symbol("(")){parentheses++;offset++;}
        if(parentheses==0||offset+3>tokens.Count||
            !tokens[offset++].Identifier("WorkOrigin")||
            !tokens[offset++].Symbol("=")||
            !tokens[offset++].Word("0"))return false;
        for(var j=0;j<parentheses;j++)
            if(offset>=tokens.Count||!tokens[offset++].Symbol(")"))return false;
        // A validated PostgreSQL CHECK definition ends at the expression. For
        // SQLite the expression is followed by another column/table token.
        return requireEnd?offset==tokens.Count:offset<tokens.Count&&(tokens[offset].Symbol(",")||tokens[offset].Symbol(")"));
    }

    private static string Text(object? value)=>value as string??throw Invalid();

    private static async Task<List<object?[]>> Query(DbConnection conn,DbTransaction tx,string sql,CancellationToken ct,string? parameter=null)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        if(parameter!=null)
        {
            var p=cmd.CreateParameter();p.ParameterName="@name";p.Value=parameter;cmd.Parameters.Add(p);
        }
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var result=new List<object?[]>();
        while(await reader.ReadAsync(ct))
        {
            var row=new object?[reader.FieldCount];
            for(var i=0;i<row.Length;i++)row[i]=reader.IsDBNull(i)?null:reader.GetValue(i);
            result.Add(row);
        }
        return result;
    }

    private static async Task Execute(DbConnection conn,DbTransaction tx,string sql,CancellationToken ct)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
