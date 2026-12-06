using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBillingSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "billing_customer_id",
                schema: "heimdall",
                table: "customer_account",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "billing_cycle",
                schema: "heimdall",
                table: "customer_account",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "billing_provider",
                schema: "heimdall",
                table: "customer_account",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "billing_subscription_id",
                schema: "heimdall",
                table: "customer_account",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "current_period_ends_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "grace_ends_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "last_billing_event_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "billing_event",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    provider_event_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    received_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    customer_account_id = table.Column<long>(type: "bigint", nullable: true),
                    applied = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_billing_event", x => x.id);
                    table.ForeignKey(
                        name: "fk_billing_event_customer_account_customer_account_id",
                        column: x => x.customer_account_id,
                        principalSchema: "heimdall",
                        principalTable: "customer_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ux_customer_account_billing_subscription_id",
                schema: "heimdall",
                table: "customer_account",
                column: "billing_subscription_id",
                unique: true,
                filter: "billing_subscription_id IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_customer_account_billing_cycle_known",
                schema: "heimdall",
                table: "customer_account",
                sql: "billing_cycle IS NULL OR billing_cycle BETWEEN 0 AND 1");

            migrationBuilder.CreateIndex(
                name: "ix_billing_event_customer_account_id",
                schema: "heimdall",
                table: "billing_event",
                column: "customer_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_billing_event_provider_provider_event_id",
                schema: "heimdall",
                table: "billing_event",
                columns: new[] { "provider", "provider_event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_billing_event_received_at",
                schema: "heimdall",
                table: "billing_event",
                column: "received_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "billing_event",
                schema: "heimdall");

            migrationBuilder.DropIndex(
                name: "ux_customer_account_billing_subscription_id",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_customer_account_billing_cycle_known",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "billing_customer_id",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "billing_cycle",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "billing_provider",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "billing_subscription_id",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "current_period_ends_at",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "grace_ends_at",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "last_billing_event_at",
                schema: "heimdall",
                table: "customer_account");
        }
    }
}
