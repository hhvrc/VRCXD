using Microsoft.EntityFrameworkCore.Migrations;
using VRCX.Common.VrcxDb;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261226054506_FavoriteTags : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "favorite_tags",
            columns: table => new
            {
                owner_user_id = table.Column<string>(type: "text", nullable: false),
                type = table.Column<FavoriteType>(type: "favorite_type", nullable: false),
                target_id = table.Column<string>(type: "text", nullable: false),
                tags = table.Column<string[]>(type: "text[]", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("favorite_tags_pkey", x => new { x.owner_user_id, x.type, x.target_id });
                table.ForeignKey(
                    name: "fk_favorite_tags_owner_user_id",
                    column: x => x.owner_user_id,
                    principalTable: "accounts",
                    principalColumn: "user_id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "favorite_tags");
    }
}
