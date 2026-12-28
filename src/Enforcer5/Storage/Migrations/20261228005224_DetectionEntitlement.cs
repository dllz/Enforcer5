using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Enforcer5.Storage.Migrations
{
    /// <inheritdoc />
    public partial class DetectionEntitlement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "group_entitlements_entitlement_check",
                table: "group_entitlements");

            migrationBuilder.AddCheckConstraint(
                name: "group_entitlements_entitlement_check",
                table: "group_entitlements",
                sql: "entitlement IN ('premium', 'detection')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "group_entitlements_entitlement_check",
                table: "group_entitlements");

            migrationBuilder.AddCheckConstraint(
                name: "group_entitlements_entitlement_check",
                table: "group_entitlements",
                sql: "entitlement IN ('premium')");
        }
    }
}
