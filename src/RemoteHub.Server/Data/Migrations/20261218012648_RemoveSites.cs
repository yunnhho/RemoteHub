using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <summary>
    /// 현장(Site) is gone: devices and enroll codes belong to a customer, and a device's name (given on its enroll code) is unique.
    /// Existing devices and enroll codes are wiped (user decision 2026-12-18): their PCs re-enroll with new codes.
    /// </summary>
    public partial class RemoveSites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM dbo.EnrollCodes; DELETE FROM dbo.Devices;");

            migrationBuilder.DropForeignKey(
                name: "FK_Devices_Sites_SiteId",
                table: "Devices");

            migrationBuilder.DropForeignKey(
                name: "FK_EnrollCodes_Sites_SiteId",
                table: "EnrollCodes");

            migrationBuilder.DropTable(
                name: "Sites");

            migrationBuilder.RenameColumn(
                name: "SiteId",
                table: "EnrollCodes",
                newName: "CustomerId");

            migrationBuilder.RenameIndex(
                name: "IX_EnrollCodes_SiteId",
                table: "EnrollCodes",
                newName: "IX_EnrollCodes_CustomerId");

            migrationBuilder.RenameColumn(
                name: "SiteId",
                table: "Devices",
                newName: "CustomerId");

            migrationBuilder.RenameIndex(
                name: "IX_Devices_SiteId",
                table: "Devices",
                newName: "IX_Devices_CustomerId");

            migrationBuilder.AddColumn<string>(
                name: "DeviceName",
                table: "EnrollCodes",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_Devices_Name",
                table: "Devices",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Devices_Customers_CustomerId",
                table: "Devices",
                column: "CustomerId",
                principalTable: "Customers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_EnrollCodes_Customers_CustomerId",
                table: "EnrollCodes",
                column: "CustomerId",
                principalTable: "Customers",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Devices_Customers_CustomerId",
                table: "Devices");

            migrationBuilder.DropForeignKey(
                name: "FK_EnrollCodes_Customers_CustomerId",
                table: "EnrollCodes");

            migrationBuilder.DropIndex(
                name: "IX_Devices_Name",
                table: "Devices");

            migrationBuilder.DropColumn(
                name: "DeviceName",
                table: "EnrollCodes");

            migrationBuilder.RenameColumn(
                name: "CustomerId",
                table: "EnrollCodes",
                newName: "SiteId");

            migrationBuilder.RenameIndex(
                name: "IX_EnrollCodes_CustomerId",
                table: "EnrollCodes",
                newName: "IX_EnrollCodes_SiteId");

            migrationBuilder.RenameColumn(
                name: "CustomerId",
                table: "Devices",
                newName: "SiteId");

            migrationBuilder.RenameIndex(
                name: "IX_Devices_CustomerId",
                table: "Devices",
                newName: "IX_Devices_SiteId");

            migrationBuilder.CreateTable(
                name: "Sites",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CustomerId = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sites", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Sites_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Sites_CustomerId_Name",
                table: "Sites",
                columns: new[] { "CustomerId", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Devices_Sites_SiteId",
                table: "Devices",
                column: "SiteId",
                principalTable: "Sites",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_EnrollCodes_Sites_SiteId",
                table: "EnrollCodes",
                column: "SiteId",
                principalTable: "Sites",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
