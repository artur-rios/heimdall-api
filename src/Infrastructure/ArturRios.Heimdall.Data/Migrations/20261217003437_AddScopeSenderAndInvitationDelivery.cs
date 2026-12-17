using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <summary>A scope's email sender (FR-SR-16) and how an invitation's code was delivered (FR-RI-27).</summary>
    /// <remarks>
    ///     Safe on a big table: the scope's two columns are added nullable, and the invitation's <c>delivery</c> is
    ///     <c>NOT NULL</c> with the constant default <c>0</c> (<c>Email</c>, what every existing invitation was), which
    ///     PostgreSQL adds without rewriting the table. Nothing is backfilled.
    /// </remarks>
    public partial class AddScopeSenderAndInvitationDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "email_sender_address",
                schema: "heimdall",
                table: "scope",
                type: "character varying(254)",
                maxLength: 254,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "email_sender_name",
                schema: "heimdall",
                table: "scope",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "delivery",
                schema: "heimdall",
                table: "registration_invitation",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "email_sender_address",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropColumn(
                name: "email_sender_name",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropColumn(
                name: "delivery",
                schema: "heimdall",
                table: "registration_invitation");
        }
    }
}
