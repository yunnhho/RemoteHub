using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RemoteHub.Server.Data.Migrations
{
    /// <summary>A release goes to all PCs or to picked groups, not to a percentage of the PCs.</summary>
    public partial class ReleaseGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AllGroups",
                table: "AgentReleases",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "GroupIds",
                table: "AgentReleases",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "[]");

            // User decision 2026-12-22: only a full rollout carries over. A staged one stops until its groups are picked.
            migrationBuilder.Sql("UPDATE dbo.AgentReleases SET AllGroups = 1 WHERE RolloutPercent >= 100;");

            migrationBuilder.DropColumn(
                name: "RolloutPercent",
                table: "AgentReleases");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RolloutPercent",
                table: "AgentReleases",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("UPDATE dbo.AgentReleases SET RolloutPercent = 100 WHERE AllGroups = 1;");

            migrationBuilder.DropColumn(
                name: "AllGroups",
                table: "AgentReleases");

            migrationBuilder.DropColumn(
                name: "GroupIds",
                table: "AgentReleases");
        }
    }
}
