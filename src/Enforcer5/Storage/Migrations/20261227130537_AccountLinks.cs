using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class AccountLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "report_copies_decision_check",
                table: "report_copies");

            migrationBuilder.DropCheckConstraint(
                name: "report_copies_kind_check",
                table: "report_copies");

            migrationBuilder.CreateTable(
                name: "group_account_links",
                columns: table => new
                {
                    link_id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    group_id = table.Column<long>(type: "bigint", nullable: false),
                    old_account_id = table.Column<long>(type: "bigint", nullable: false),
                    new_account_id = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_by_account_id = table.Column<long>(type: "bigint", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    carried_warns = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    carried_prewarns = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    carried_media = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_group_account_links", x => x.link_id);
                    table.CheckConstraint("group_account_links_accounts_check", "old_account_id <> new_account_id");
                    table.CheckConstraint("group_account_links_source_check", "source IN ('command', 'suggestion')");
                    table.CheckConstraint("group_account_links_status_check", "status IN ('suggested', 'joined', 'declined', 'undone')");
                    table.ForeignKey(
                        name: "FK_group_account_links_groups_group_id",
                        column: x => x.group_id,
                        principalTable: "groups",
                        principalColumn: "group_id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_group_account_links_telegram_accounts_decided_by_account_id",
                        column: x => x.decided_by_account_id,
                        principalTable: "telegram_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_group_account_links_telegram_accounts_new_account_id",
                        column: x => x.new_account_id,
                        principalTable: "telegram_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_group_account_links_telegram_accounts_old_account_id",
                        column: x => x.old_account_id,
                        principalTable: "telegram_accounts",
                        principalColumn: "account_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "report_copies_decision_check",
                table: "report_copies",
                sql: "decision IS NULL OR decision IN ('ban', 'mute', 'fine', 'live', 'extend', 'delete', 'undo', 'keep', 'restore', 'keepnew', 'warn', 'prewarn', 'handled', 'joined', 'declined')");

            migrationBuilder.AddCheckConstraint(
                name: "report_copies_kind_check",
                table: "report_copies",
                sql: "kind IN ('member', 'trial', 'learn', 'restore', 'join')");

            migrationBuilder.CreateIndex(
                name: "group_account_links_joined_new_idx",
                table: "group_account_links",
                columns: new[] { "group_id", "new_account_id" },
                unique: true,
                filter: "status = 'joined'");

            migrationBuilder.CreateIndex(
                name: "group_account_links_joined_old_idx",
                table: "group_account_links",
                columns: new[] { "group_id", "old_account_id" },
                unique: true,
                filter: "status = 'joined'");

            migrationBuilder.CreateIndex(
                name: "group_account_links_pair_idx",
                table: "group_account_links",
                columns: new[] { "group_id", "old_account_id", "new_account_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_group_account_links_decided_by_account_id",
                table: "group_account_links",
                column: "decided_by_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_group_account_links_new_account_id",
                table: "group_account_links",
                column: "new_account_id");

            migrationBuilder.CreateIndex(
                name: "IX_group_account_links_old_account_id",
                table: "group_account_links",
                column: "old_account_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "group_account_links");

            migrationBuilder.DropCheckConstraint(
                name: "report_copies_decision_check",
                table: "report_copies");

            migrationBuilder.DropCheckConstraint(
                name: "report_copies_kind_check",
                table: "report_copies");

            migrationBuilder.AddCheckConstraint(
                name: "report_copies_decision_check",
                table: "report_copies",
                sql: "decision IS NULL OR decision IN ('ban', 'mute', 'fine', 'live', 'extend', 'delete', 'undo', 'keep', 'restore', 'keepnew', 'warn', 'prewarn', 'handled')");

            migrationBuilder.AddCheckConstraint(
                name: "report_copies_kind_check",
                table: "report_copies",
                sql: "kind IN ('member', 'trial', 'learn', 'restore')");
        }
    }
}
