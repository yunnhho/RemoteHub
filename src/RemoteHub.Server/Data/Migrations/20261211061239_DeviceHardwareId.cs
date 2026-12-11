using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class DeviceHardwareId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HardwareId",
                table: "Devices",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HardwareId",
                table: "Devices");
        }
    }
}
