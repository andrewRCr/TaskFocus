using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TaskFocusAPI.Data.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261216140000_AddUniqueNormalizedEmail")]
public sealed class AddUniqueNormalizedEmail : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.CreateIndex(
        name: "UniqueNormalizedEmail", table: "AspNetUsers", column: "NormalizedEmail",
        unique: true, filter: "[NormalizedEmail] IS NOT NULL");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropIndex(name: "UniqueNormalizedEmail", table: "AspNetUsers");
}
