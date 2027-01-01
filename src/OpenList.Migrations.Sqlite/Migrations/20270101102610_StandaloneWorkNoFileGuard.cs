using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Infrastructure.Data;

namespace OpenList.Migrations.Sqlite.Migrations;

public partial class StandaloneWorkNoFileGuard : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var statement in StandaloneWorkMigrationSql.SqliteUp) migrationBuilder.Sql(statement);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var statement in StandaloneWorkMigrationSql.SqliteRefuseDowngrade) migrationBuilder.Sql(statement);
        foreach (var statement in StandaloneWorkMigrationSql.SqliteDown) migrationBuilder.Sql(statement);
    }
}
