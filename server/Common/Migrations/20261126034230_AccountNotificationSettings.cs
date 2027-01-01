using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261126034230_AccountNotificationSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "notification_settings",
            table: "accounts",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "feed_notifications",
            table: "account_webhooks",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "session_alerts",
            table: "account_webhooks",
            type: "boolean",
            nullable: false,
            defaultValue: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "notification_settings",
            table: "accounts");

        migrationBuilder.DropColumn(
            name: "feed_notifications",
            table: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "session_alerts",
            table: "account_webhooks");
    }
}
