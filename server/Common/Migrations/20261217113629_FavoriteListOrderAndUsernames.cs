using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261217113629_FavoriteListOrderAndUsernames : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "username",
            table: "users",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "sort_order",
            table: "favorites",
            type: "integer",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "username",
            table: "users");

        migrationBuilder.DropColumn(
            name: "sort_order",
            table: "favorites");
    }
}
