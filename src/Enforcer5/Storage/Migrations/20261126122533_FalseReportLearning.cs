using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class FalseReportLearning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "detection_adjustments_kind_check",
                table: "detection_adjustments");

            migrationBuilder.DropCheckConstraint(
                name: "detection_adjustments_reason_check",
                table: "detection_adjustments");

            migrationBuilder.AddColumn<string>(
                name: "from_policy",
                table: "detection_adjustments",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "sign",
                table: "detection_adjustments",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "allowed_content",
                columns: table => new
                {
                    allowed_id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    group_id = table.Column<long>(type: "bigint", nullable: false),
                    sign = table.Column<string>(type: "text", nullable: false),
                    text_hash = table.Column<string>(type: "text", nullable: true),
                    media_unique_id = table.Column<string>(type: "text", nullable: true),
                    decided_by_account_id = table.Column<long>(type: "bigint", nullable: true),
                    allowed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_allowed_content", x => x.allowed_id);
                    table.CheckConstraint("allowed_content_key_check", "text_hash IS NOT NULL OR media_unique_id IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_allowed_content_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "groups",
                        principalColumn: "group_id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_allowed_content_telegram_accounts_decided_by_account_id",
                        column: x => x.decided_by_account_id,
                        principalTable: "telegram_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.AddCheckConstraint(
                name: "detection_adjustments_kind_check",
                table: "detection_adjustments",
                sql: "kind IN ('established', 'report_at', 'sign')");

            migrationBuilder.AddCheckConstraint(
                name: "detection_adjustments_reason_check",
                table: "detection_adjustments",
                sql: "reason IN ('decision', 'untrust', 'takeover', 'decay', 'decisions', 'reset', 'false_reports')");

            migrationBuilder.AddCheckConstraint(
                name: "detection_adjustments_sign_check",
                table: "detection_adjustments",
                sql: "(kind = 'sign') = (sign IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "allowed_content_media_idx",
                table: "allowed_content",
                columns: new[] { "media_unique_id", "sign" },
                filter: "media_unique_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "allowed_content_unique_idx",
                table: "allowed_content",
                columns: new[] { "group_id", "sign", "text_hash", "media_unique_id" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_allowed_content_decided_by_account_id",
                table: "allowed_content",
                column: "decided_by_account_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "allowed_content");

            migrationBuilder.DropCheckConstraint(
                name: "detection_adjustments_kind_check",
                table: "detection_adjustments");

            migrationBuilder.DropCheckConstraint(
                name: "detection_adjustments_reason_check",
                table: "detection_adjustments");

            migrationBuilder.DropCheckConstraint(
                name: "detection_adjustments_sign_check",
                table: "detection_adjustments");

            migrationBuilder.DropColumn(
                name: "from_policy",
                table: "detection_adjustments");

            migrationBuilder.DropColumn(
                name: "sign",
                table: "detection_adjustments");

            migrationBuilder.AddCheckConstraint(
                name: "detection_adjustments_kind_check",
                table: "detection_adjustments",
                sql: "kind IN ('established', 'report_at')");

            migrationBuilder.AddCheckConstraint(
                name: "detection_adjustments_reason_check",
                table: "detection_adjustments",
                sql: "reason IN ('decision', 'untrust', 'takeover', 'decay', 'decisions', 'reset')");
        }
    }
}
