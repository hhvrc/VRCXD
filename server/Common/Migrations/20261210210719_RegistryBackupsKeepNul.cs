using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261210210719_RegistryBackupsKeepNul : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<JsonDocument>(
            name: "data",
            table: "vrchat_registry_backups",
            type: "json",
            nullable: false,
            oldClrType: typeof(JsonDocument),
            oldType: "jsonb");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<JsonDocument>(
            name: "data",
            table: "vrchat_registry_backups",
            type: "jsonb",
            nullable: false,
            oldClrType: typeof(JsonDocument),
            oldType: "json");
    }
}
