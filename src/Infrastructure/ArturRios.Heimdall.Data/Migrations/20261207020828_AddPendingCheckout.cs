using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPendingCheckout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "pending_checkout_id",
                schema: "heimdall",
                table: "customer_account",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pending_checkout_provider",
                schema: "heimdall",
                table: "customer_account",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "pending_checkout_id",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "pending_checkout_provider",
                schema: "heimdall",
                table: "customer_account");
        }
    }
}
