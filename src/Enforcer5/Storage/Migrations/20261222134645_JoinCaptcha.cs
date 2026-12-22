using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class JoinCaptcha : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "join_captcha_enabled",
                table: "group_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "join_captcha_fail_declines",
                table: "group_settings",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "join_captcha_low_games",
                table: "group_settings",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "join_captcha_low_type",
                table: "group_settings",
                type: "text",
                nullable: false,
                defaultValue: "image");

            migrationBuilder.AddColumn<string>(
                name: "join_captcha_questions",
                table: "group_settings",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "join_captcha_show_rules",
                table: "group_settings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "join_captcha_skip_games",
                table: "group_settings",
                type: "integer",
                nullable: false,
                defaultValue: 50);

            migrationBuilder.AddColumn<string>(
                name: "join_captcha_type",
                table: "group_settings",
                type: "text",
                nullable: false,
                defaultValue: "sum");

            migrationBuilder.AddCheckConstraint(
                name: "group_settings_join_captcha_check",
                table: "group_settings",
                sql: "join_captcha_type IN ('button', 'sum', 'emoji', 'image', 'quiz', 'random') AND join_captcha_low_type IN ('button', 'sum', 'emoji', 'image', 'quiz', 'random') AND join_captcha_low_games >= 0 AND join_captcha_skip_games >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "group_settings_join_captcha_check",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_enabled",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_fail_declines",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_low_games",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_low_type",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_questions",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_show_rules",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_skip_games",
                table: "group_settings");

            migrationBuilder.DropColumn(
                name: "join_captcha_type",
                table: "group_settings");
        }
    }
}
