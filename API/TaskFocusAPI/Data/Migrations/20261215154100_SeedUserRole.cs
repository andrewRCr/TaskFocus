using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TaskFocusAPI.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215154100_SeedUserRole")]
public sealed class SeedUserRole : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        IF NOT EXISTS (SELECT 1 FROM dbo.AspNetRoles WHERE NormalizedName = N'USER')
            INSERT dbo.AspNetRoles (Id, Name, NormalizedName, ConcurrencyStamp)
            VALUES (N'0051b5f0-aaf6-4a48-94d6-54a19228e8e4', N'User', N'USER', CONVERT(nvarchar(36), NEWID()));
        """);

    // the role may already have assignments
    protected override void Down(MigrationBuilder migrationBuilder) { }
}
