using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckoutTimeAndCancelAtPeriodEnd : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "cancels_at_period_end",
                schema: "heimdall",
                table: "customer_account",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "pending_checkout_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cancels_at_period_end",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "pending_checkout_at",
                schema: "heimdall",
                table: "customer_account");
        }
    }
}
