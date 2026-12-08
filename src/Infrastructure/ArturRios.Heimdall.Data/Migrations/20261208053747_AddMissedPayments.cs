using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMissedPayments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "deletion_due_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "lapse_cause",
                schema: "heimdall",
                table: "customer_account",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "suspended_at",
                schema: "heimdall",
                table: "customer_account",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "customer_notice",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    customer_account_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    cycle_key = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_customer_notice", x => x.id);
                    table.CheckConstraint("ck_customer_notice_kind_known", "kind BETWEEN 0 AND 7");
                    table.ForeignKey(
                        name: "fk_customer_notice_customer_account_customer_account_id",
                        column: x => x.customer_account_id,
                        principalSchema: "heimdall",
                        principalTable: "customer_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_customer_account_deletion_due_at",
                schema: "heimdall",
                table: "customer_account",
                column: "deletion_due_at",
                filter: "deletion_due_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_customer_account_grace_ends_at",
                schema: "heimdall",
                table: "customer_account",
                column: "grace_ends_at",
                filter: "grace_ends_at IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_customer_account_lapse_cause_known",
                schema: "heimdall",
                table: "customer_account",
                sql: "lapse_cause IS NULL OR lapse_cause BETWEEN 0 AND 2");

            migrationBuilder.CreateIndex(
                name: "ix_customer_notice_customer_account_id_kind_cycle_key",
                schema: "heimdall",
                table: "customer_notice",
                columns: new[] { "customer_account_id", "kind", "cycle_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "customer_notice",
                schema: "heimdall");

            migrationBuilder.DropIndex(
                name: "ix_customer_account_deletion_due_at",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropIndex(
                name: "ix_customer_account_grace_ends_at",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropCheckConstraint(
                name: "ck_customer_account_lapse_cause_known",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "deletion_due_at",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "lapse_cause",
                schema: "heimdall",
                table: "customer_account");

            migrationBuilder.DropColumn(
                name: "suspended_at",
                schema: "heimdall",
                table: "customer_account");
        }
    }
}
