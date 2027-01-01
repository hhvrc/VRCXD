using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261217102411_GameLogVisitIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_stored_instance_visits_instance_location_user_id",
            table: "stored_instance_visits",
            columns: new[] { "instance_location", "user_id" });

        migrationBuilder.CreateIndex(
            name: "IX_stored_instance_visits_joined_at",
            table: "stored_instance_visits",
            column: "joined_at");

        migrationBuilder.CreateIndex(
            name: "IX_stored_instance_visits_left_at",
            table: "stored_instance_visits",
            column: "left_at",
            filter: "left_at IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_stored_instance_visits_instance_location_user_id",
            table: "stored_instance_visits");

        migrationBuilder.DropIndex(
            name: "IX_stored_instance_visits_joined_at",
            table: "stored_instance_visits");

        migrationBuilder.DropIndex(
            name: "IX_stored_instance_visits_left_at",
            table: "stored_instance_visits");
    }
}
