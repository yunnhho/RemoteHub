using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <summary>Permissions are granted per customer only: drop the old per-site grants. No schema change.</summary>
    [DbContext(typeof(AppDb))]
    [Migration("20261217080000_CustomerOnlyPermissions")]
    public partial class CustomerOnlyPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DELETE FROM dbo.Permissions WHERE Scope = N'site';");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) { } // deleted grants are not restored
    }
}
