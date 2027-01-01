using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Infrastructure.Data;

namespace OpenList.Migrations.Postgres.Migrations;

public partial class StandaloneWorkNoFileGuard : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var statement in StandaloneWorkMigrationSql.PostgresUp) migrationBuilder.Sql(statement);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(StandaloneWorkMigrationSql.PgRefuseDowngrade);
        foreach (var statement in StandaloneWorkMigrationSql.PostgresDown) migrationBuilder.Sql(statement);
    }
}
