using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261125222440_AccountWebhooks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "auto_login_attempts",
            table: "accounts",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "next_auto_login_at",
            table: "accounts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "session_lost_alert_at",
            table: "accounts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "session_lost_reason",
            table: "accounts",
            type: "text",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "account_webhooks",
            columns: table => new
            {
                account_id = table.Column<string>(type: "text", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                format = table.Column<string>(type: "text", nullable: false),
                url_secret = table.Column<byte[]>(type: "bytea", nullable: true),
                url_hint = table.Column<string>(type: "text", nullable: true),
                recovery_owed = table.Column<bool>(type: "boolean", nullable: false),
                last_delivery_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_delivery_event = table.Column<string>(type: "text", nullable: true),
                last_delivery_ok = table.Column<bool>(type: "boolean", nullable: false),
                last_delivery_result = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("account_webhooks_pkey", x => x.account_id);
                table.CheckConstraint("ck_account_webhooks_format", "format IN ('discord', 'plain')");
                table.ForeignKey(
                    name: "fk_account_webhooks_account_id",
                    column: x => x.account_id,
                    principalTable: "accounts",
                    principalColumn: "user_id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "auto_login_attempts",
            table: "accounts");

        migrationBuilder.DropColumn(
            name: "next_auto_login_at",
            table: "accounts");

        migrationBuilder.DropColumn(
            name: "session_lost_alert_at",
            table: "accounts");

        migrationBuilder.DropColumn(
            name: "session_lost_reason",
            table: "accounts");
    }
}
