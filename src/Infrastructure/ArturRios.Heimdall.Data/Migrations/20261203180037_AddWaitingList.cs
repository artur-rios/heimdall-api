using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWaitingList : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "waiting_list_entry",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    public_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    confirmation_token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    confirmed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_email_sent_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    privacy_notice_version = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_waiting_list_entry", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_waiting_list_entry_confirmation_token_hash",
                schema: "heimdall",
                table: "waiting_list_entry",
                column: "confirmation_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_waiting_list_entry_public_id",
                schema: "heimdall",
                table: "waiting_list_entry",
                column: "public_id",
                unique: true);

            // One entry per address without regard to case (FR-WL-01). An expression index, which EF does not
            // model (WaitingListEntryDbMap).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ux_waiting_list_entry_email ON heimdall.waiting_list_entry (lower(email));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "waiting_list_entry",
                schema: "heimdall");
        }
    }
}
