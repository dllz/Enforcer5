using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AskedBots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "group_bots_source_check",
                table: "group_bots");

            migrationBuilder.DropCheckConstraint(
                name: "bot_events_kind_check",
                table: "bot_events");

            migrationBuilder.AddCheckConstraint(
                name: "group_bots_source_check",
                table: "group_bots",
                sql: "source IN ('admin_added', 'command', 'present', 'member_added', 'summoned', 'global', 'report', 'asked')");

            migrationBuilder.AddCheckConstraint(
                name: "bot_events_kind_check",
                table: "bot_events",
                sql: "kind IN ('added', 'summoned', 'trusted', 'untrusted', 'asked')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "group_bots_source_check",
                table: "group_bots");

            migrationBuilder.DropCheckConstraint(
                name: "bot_events_kind_check",
                table: "bot_events");

            migrationBuilder.AddCheckConstraint(
                name: "group_bots_source_check",
                table: "group_bots",
                sql: "source IN ('admin_added', 'command', 'present', 'member_added', 'summoned', 'global', 'report')");

            migrationBuilder.AddCheckConstraint(
                name: "bot_events_kind_check",
                table: "bot_events",
                sql: "kind IN ('added', 'summoned', 'trusted', 'untrusted')");
        }
    }
}
