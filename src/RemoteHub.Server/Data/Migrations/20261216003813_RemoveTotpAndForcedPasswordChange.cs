using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTotpAndForcedPasswordChange : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                table: "AdminUsers");

            migrationBuilder.DropColumn(
                name: "TotpLastStep",
                table: "AdminUsers");

            migrationBuilder.DropColumn(
                name: "TotpSecretProtected",
                table: "AdminUsers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                table: "AdminUsers",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "TotpLastStep",
                table: "AdminUsers",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "TotpSecretProtected",
                table: "AdminUsers",
                type: "nvarchar(max)",
                nullable: true);
        }
    }
}
