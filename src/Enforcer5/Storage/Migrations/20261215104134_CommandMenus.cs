using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class CommandMenus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "command_menu_enabled",
                table: "group_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "group_command_menus",
                columns: table => new
                {
                    group_id = table.Column<long>(type: "bigint", nullable: false),
                    edition = table.Column<string>(type: "text", nullable: false),
                    hidden_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_command_menus", x => new { x.group_id, x.edition });
                    table.CheckConstraint("group_command_menus_edition_check", "edition IN ('normal', 'premium')");
                    table.ForeignKey(
                        name: "FK_group_command_menus_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "groups",
                        principalColumn: "group_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "group_settings_command_menu_off_idx",
                table: "group_settings",
                column: "group_id",
                filter: "NOT command_menu_enabled");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "group_command_menus");

            migrationBuilder.DropIndex(
                name: "group_settings_command_menu_off_idx",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "command_menu_enabled",
                table: "group_settings");
        }
    }
}
