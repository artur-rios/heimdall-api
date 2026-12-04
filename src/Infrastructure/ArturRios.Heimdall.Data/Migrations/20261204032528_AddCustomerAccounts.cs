using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace ArturRios.Heimdall.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomerAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Scope names become unique without regard to case (FR-BI-04). Names that differ only in case would
            // fail the new index with no hint of which they are, so stop first and name each as written, side by side;
            // an operator renames them and runs the migration again.
            migrationBuilder.Sql(
                """
                DO $$
                DECLARE collisions text;
                BEGIN
                    SELECT string_agg(name, ', ' ORDER BY lower(name), name COLLATE "C") INTO collisions
                    FROM heimdall.scope
                    WHERE lower(name) IN (SELECT lower(name) FROM heimdall.scope GROUP BY lower(name) HAVING count(*) > 1);
                    IF collisions IS NOT NULL THEN
                        RAISE EXCEPTION 'Scope names collide without regard to case; rename them first: %', collisions;
                    END IF;
                END $$;
                """);

            migrationBuilder.DropIndex(
                name: "ix_scope_name",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.AddColumn<DateTime>(
                name: "invited_at",
                schema: "heimdall",
                table: "waiting_list_entry",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "customer_account_id",
                schema: "heimdall",
                table: "scope",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "complimentary_until",
                schema: "heimdall",
                table: "registration_invitation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "kind",
                schema: "heimdall",
                table: "registration_invitation",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Every invitation has a kind (FR-RI-25): a scope's registers its Users; Heimdall's so far registered
            // System Admins, which the column's default already says.
            migrationBuilder.Sql("UPDATE heimdall.registration_invitation SET kind = 2 WHERE scope_id IS NOT NULL;");

            migrationBuilder.CreateTable(
                name: "plan",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false),
                    code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    max_scopes = table.Column<int>(type: "integer", nullable: false),
                    max_users = table.Column<int>(type: "integer", nullable: false),
                    is_public = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_plan", x => x.id);
                    table.CheckConstraint("ck_plan_limits_positive", "max_scopes > 0 AND max_users > 0");
                });

            migrationBuilder.CreateTable(
                name: "customer_account",
                schema: "heimdall",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    public_id = table.Column<Guid>(type: "uuid", nullable: false),
                    person_id = table.Column<long>(type: "bigint", nullable: true),
                    plan_id = table.Column<long>(type: "bigint", nullable: true),
                    status = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    is_complimentary = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    complimentary_until = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_customer_account", x => x.id);
                    table.CheckConstraint("ck_customer_account_status_known", "status BETWEEN 0 AND 3");
                    table.ForeignKey(
                        name: "fk_customer_account_person_person_id",
                        column: x => x.person_id,
                        principalSchema: "heimdall",
                        principalTable: "person",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_customer_account_plan_plan_id",
                        column: x => x.plan_id,
                        principalSchema: "heimdall",
                        principalTable: "plan",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                schema: "heimdall",
                table: "plan",
                columns: new[] { "id", "code", "is_public", "max_scopes", "max_users", "name" },
                values: new object[,]
                {
                    { 1L, "starter", true, 1, 1000, "Starter" },
                    { 2L, "growth", true, 5, 10000, "Growth" },
                    { 3L, "scale", true, 20, 50000, "Scale" }
                });

            migrationBuilder.CreateIndex(
                name: "ix_scope_customer_account_id",
                schema: "heimdall",
                table: "scope",
                column: "customer_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_registration_invitation_complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "complimentary_plan_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_registration_invitation_complimentary_customer_only",
                schema: "heimdall",
                table: "registration_invitation",
                sql: "(complimentary_plan_id IS NULL AND complimentary_until IS NULL) OR (kind = 1 AND complimentary_plan_id IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_registration_invitation_kind_known",
                schema: "heimdall",
                table: "registration_invitation",
                sql: "kind BETWEEN 0 AND 2");

            migrationBuilder.AddCheckConstraint(
                name: "ck_registration_invitation_kind_matches_target",
                schema: "heimdall",
                table: "registration_invitation",
                sql: "(scope_id IS NOT NULL) = (kind = 2)");

            migrationBuilder.CreateIndex(
                name: "ix_customer_account_person_id",
                schema: "heimdall",
                table: "customer_account",
                column: "person_id",
                unique: true,
                filter: "person_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_customer_account_plan_id",
                schema: "heimdall",
                table: "customer_account",
                column: "plan_id");

            migrationBuilder.CreateIndex(
                name: "ix_customer_account_public_id",
                schema: "heimdall",
                table: "customer_account",
                column: "public_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_plan_code",
                schema: "heimdall",
                table: "plan",
                column: "code",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_registration_invitation_plans_complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation",
                column: "complimentary_plan_id",
                principalSchema: "heimdall",
                principalTable: "plan",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_scope_customer_accounts_customer_account_id",
                schema: "heimdall",
                table: "scope",
                column: "customer_account_id",
                principalSchema: "heimdall",
                principalTable: "customer_account",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // Names unique without regard to case within each paying account, and among unbilled scopes
            // (FR-BI-04). Expression indexes, which EF does not model (ScopeDbMap).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ux_scope_billed_name ON heimdall.scope (customer_account_id, lower(name)) " +
                "WHERE customer_account_id IS NOT NULL;");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ux_scope_unbilled_name ON heimdall.scope (lower(name)) " +
                "WHERE customer_account_id IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX heimdall.ux_scope_billed_name;");
            migrationBuilder.Sql("DROP INDEX heimdall.ux_scope_unbilled_name;");

            migrationBuilder.DropForeignKey(
                name: "fk_registration_invitation_plans_complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropForeignKey(
                name: "fk_scope_customer_accounts_customer_account_id",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropTable(
                name: "customer_account",
                schema: "heimdall");

            migrationBuilder.DropTable(
                name: "plan",
                schema: "heimdall");

            migrationBuilder.DropIndex(
                name: "ix_scope_customer_account_id",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropIndex(
                name: "ix_registration_invitation_complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropCheckConstraint(
                name: "ck_registration_invitation_complimentary_customer_only",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropCheckConstraint(
                name: "ck_registration_invitation_kind_known",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropCheckConstraint(
                name: "ck_registration_invitation_kind_matches_target",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropColumn(
                name: "invited_at",
                schema: "heimdall",
                table: "waiting_list_entry");

            migrationBuilder.DropColumn(
                name: "customer_account_id",
                schema: "heimdall",
                table: "scope");

            migrationBuilder.DropColumn(
                name: "complimentary_plan_id",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropColumn(
                name: "complimentary_until",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.DropColumn(
                name: "kind",
                schema: "heimdall",
                table: "registration_invitation");

            migrationBuilder.CreateIndex(
                name: "ix_scope_name",
                schema: "heimdall",
                table: "scope",
                column: "name",
                unique: true);
        }
    }
}
