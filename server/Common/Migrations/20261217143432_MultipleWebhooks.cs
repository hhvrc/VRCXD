using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VRCX.Common.Migrations;

/// <inheritdoc />
public partial class _20261217143432_MultipleWebhooks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropPrimaryKey(
            name: "account_webhooks_pkey",
            table: "account_webhooks");

        migrationBuilder.AddColumn<Guid>(
            name: "id",
            table: "account_webhooks",
            type: "uuid",
            nullable: false,
            defaultValueSql: "gen_random_uuid()");

        migrationBuilder.AddColumn<string[]>(
            name: "event_kinds",
            table: "account_webhooks",
            type: "text[]",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "legacy",
            table: "account_webhooks",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "name",
            table: "account_webhooks",
            type: "text",
            nullable: false,
            defaultValue: "");

        // Preserve the single address, including its protected bytes and any recovery owed.
        migrationBuilder.Sql("UPDATE account_webhooks SET legacy = TRUE, name = 'Default'");

        migrationBuilder.AddPrimaryKey(
            name: "account_webhooks_pkey",
            table: "account_webhooks",
            column: "id");

        migrationBuilder.CreateIndex(
            name: "ix_account_webhooks_account",
            table: "account_webhooks",
            column: "account_id");

        migrationBuilder.CreateIndex(
            name: "ux_account_webhooks_legacy",
            table: "account_webhooks",
            columns: new[] { "account_id", "legacy" },
            unique: true,
            filter: "legacy");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropPrimaryKey(
            name: "account_webhooks_pkey",
            table: "account_webhooks");

        // Refuse a downgrade that would promote or discard a destination or widen its filters.
        migrationBuilder.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT FROM account_webhooks WHERE NOT legacy OR event_kinds IS NOT NULL) THEN
                    RAISE EXCEPTION 'Remove additional webhooks and their filters before downgrading';
                END IF;
            END $$;
            """);

        migrationBuilder.DropIndex(
            name: "ix_account_webhooks_account",
            table: "account_webhooks");

        migrationBuilder.DropIndex(
            name: "ux_account_webhooks_legacy",
            table: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "id",
            table: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "event_kinds",
            table: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "legacy",
            table: "account_webhooks");

        migrationBuilder.DropColumn(
            name: "name",
            table: "account_webhooks");

        migrationBuilder.AddPrimaryKey(
            name: "account_webhooks_pkey",
            table: "account_webhooks",
            column: "account_id");
    }
}
