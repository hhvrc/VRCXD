using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261226045823_ConcurrentGameLogs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_stored_instance_visits_user_id_source",
            table: "stored_instance_visits");

        migrationBuilder.AddColumn<string>(
            name: "open_logs",
            table: "game_log_clients",
            type: "jsonb",
            nullable: false,
            defaultValueSql: "'[]'::jsonb");

        migrationBuilder.CreateIndex(
            name: "IX_stored_instance_visits_user_id_source_instance_location",
            table: "stored_instance_visits",
            columns: new[] { "user_id", "source", "instance_location" },
            unique: true,
            filter: "left_at IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_stored_instance_visits_user_id_source_instance_location",
            table: "stored_instance_visits");

        migrationBuilder.DropColumn(
            name: "open_logs",
            table: "game_log_clients");

        migrationBuilder.CreateIndex(
            name: "IX_stored_instance_visits_user_id_source",
            table: "stored_instance_visits",
            columns: new[] { "user_id", "source" },
            unique: true,
            filter: "left_at IS NULL");
    }
}
