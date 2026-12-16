using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TaskFocusAPI.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215154200_AddProfileEmailQueue")]
public sealed class AddProfileEmailQueue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE SEQUENCE dbo.ProfileEmailSequence AS bigint START WITH 1;
        CREATE TABLE dbo.ProfileEmailQueue (
            UserId nvarchar(450) NOT NULL PRIMARY KEY,
            Email nvarchar(256) NOT NULL,
            Revision bigint NOT NULL DEFAULT (NEXT VALUE FOR dbo.ProfileEmailSequence),
            DueAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
            RetrySeconds int NOT NULL DEFAULT 5
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE dbo.ProfileEmailQueue; DROP SEQUENCE dbo.ProfileEmailSequence;");
}
